// The phone's client against the TV's real API server (core/Api/ApiHttpServer) on loopback, and the Play on TV
// sequence against a fake TV.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Direct.Phone.Client;
using Newtonsoft.Json.Linq;
using Ru7100.Core.Api;
using Ru7100.Tests.Api;
using Xunit;

namespace Ru7100.Tests.Phone
{
    public sealed class PhoneAgainstTvServerTests : IDisposable
    {
        private static readonly byte[] Secret = Enumerable.Range(90, 32).Select(i => (byte)i).ToArray();
        private readonly ApiFixture fixture = new ApiFixture();
        private readonly ApiHttpServer server;
        private readonly TvAddress address;

        public PhoneAgainstTvServerTests()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            address = new TvAddress("127.0.0.1", port);
            var auth = new ApiAuthenticator(new[] { new ApiKey("phone-owner", Secret, new[] { ApiScopes.Playback, ApiScopes.Library }) });
            server = new ApiHttpServer(fixture.Router, auth, new[] { "http://127.0.0.1:" + port + "/" });
            server.Start();
        }

        public void Dispose() => server.Dispose();

        private TvClient Client(byte[] secret = null) => new TvClient(new PhoneKey("phone-owner", secret ?? Secret)) { Address = address };

        [Fact]
        public async Task Status_and_playback_commands_reach_the_TV()
        {
            using (var client = Client())
            {
                var status = await client.StatusAsync(CancellationToken.None);
                Assert.True(status.Ok, status.Message);
                Assert.NotNull(status.Result["api"]);

                var play = await client.PlayAsync(new PlayArgs { Query = "tt0903747", Season = 1, Episode = 2, PositionSeconds = 0 }, CancellationToken.None);
                Assert.True(play.Ok, play.Message);
                Assert.Equal("playing", (string)play.Result["status"]);

                Assert.True((await client.PauseAsync(CancellationToken.None)).Ok);
                Assert.True((await client.SeekAsync(90, CancellationToken.None)).Ok);
                Assert.True((await client.StopAfterCurrentAsync(true, CancellationToken.None)).Ok);
                Assert.True((await client.ResumeAsync(CancellationToken.None)).Ok);

                var again = await client.StatusAsync(CancellationToken.None);
                var playback = TvPlayback.Parse(again.Result["playback"]);
                Assert.Equal("tt0903747", playback.Current.Id);
                Assert.Equal(2, playback.Current.Episode);
                Assert.Equal("PLAYING", playback.Current.State);
                Assert.True(playback.Current.StopAfterCurrent);
                Assert.Contains(fixture.Playback.Calls, c => c.StartsWith("Play tt0903747 1 2 True", StringComparison.Ordinal));
                Assert.Contains("seek 90", fixture.Playback.Calls);
            }
        }

        [Fact]
        public async Task A_wrong_key_is_turned_away_calmly()
        {
            using (var client = Client(Enumerable.Repeat((byte)1, 32).ToArray()))
            {
                var status = await client.StatusAsync(CancellationToken.None);
                Assert.False(status.Ok);
                Assert.Equal("unauthorized", status.Code);
                Assert.Equal(401, status.HttpStatus);
                Assert.False(status.Unreachable);
            }
        }

        [Fact]
        public async Task Commands_the_TV_does_not_have_yet_come_back_as_errors()
        {
            using (var client = Client())
            {
                var wait = await client.StatusWaitAsync(null, 1000, CancellationToken.None);
                Assert.False(wait.Ok);
                Assert.Equal("unknown_command", wait.Code);
            }
        }

        [Fact]
        public async Task Nothing_listening_is_unreachable_and_no_key_is_not_paired()
        {
            var closed = new TcpListener(IPAddress.Loopback, 0);
            closed.Start();
            var port = ((IPEndPoint)closed.LocalEndpoint).Port;
            closed.Stop();
            using (var client = new TvClient(new PhoneKey("phone-owner", Secret)) { Address = new TvAddress("127.0.0.1", port) })
            {
                var status = await client.StatusAsync(CancellationToken.None);
                Assert.True(status.Unreachable);
                Assert.Null(await client.HelloAsync(client.Address, TimeSpan.FromSeconds(1), CancellationToken.None));
            }
            using (var client = new TvClient(null) { Address = address })
                Assert.Equal("not_paired", (await client.StatusAsync(CancellationToken.None)).Code);
        }
    }

    public sealed class PlayOnTvTests
    {
        private sealed class FakeTv : IPlayOnTvHost
        {
            public bool Powered;
            public bool AppOpen;
            public bool Standby;
            public int Seq = 1;
            public string PlayingState;
            public PlayArgs Played;
            public readonly List<string> Log = new List<string>();
            public DateTimeOffset Clock = new DateTimeOffset(2026, 11, 28, 19, 0, 0, TimeSpan.Zero);

            public TvAddress Address { get; set; } = new TvAddress("192.0.2.40");
            /// Where the TV really is; it answers nothing anywhere else.
            public string RealHost = "192.0.2.40";
            public string Mac { get; set; } = "02:00:00:00:00:01";
            public DateTimeOffset Now => Clock;

            public Task<TvHello> HelloAsync(TvAddress address, TimeSpan timeout, CancellationToken token)
            {
                if (askedAt != null && OpensByHandAfter != null && Clock - askedAt >= OpensByHandAfter) AppOpen = true;
                return Task.FromResult(Powered && AppOpen && address.Host == RealHost ? new TvHello { App = "direct", Version = 1 } : null);
            }

            public Task<SamsungInfo> SamsungInfoAsync(string host, TimeSpan timeout, CancellationToken token) =>
                Task.FromResult((Powered || Standby) && host == RealHost ? new SamsungInfo { Mac = "02:00:00:00:00:01", PowerState = Powered ? "on" : "standby" } : null);

            /// What each launch attempt returns, in order; once used up, launches go through.
            public readonly Queue<LaunchResult> Launches = new Queue<LaunchResult>();
            /// Launches the TV takes without Direct coming up (a launch sent too early after waking).
            public int LostLaunches;
            /// The viewer opens Direct with the remote this long after the phone asks them to.
            public TimeSpan? OpensByHandAfter;
            public bool Paired { get; set; } = true;
            public bool SamsungPaired => Paired;
            public TimeSpan LastAllowWait;
            private DateTimeOffset? askedAt;

            public Task<LaunchResult> SamsungLaunchAsync(string host, TimeSpan allowWait, CancellationToken token)
            {
                LastAllowWait = allowWait;
                var result = !Powered || host != RealHost ? LaunchResult.Unreachable : Launches.Count > 0 ? Launches.Dequeue() : LaunchResult.Sent;
                Log.Add("launch " + result);
                if (result == LaunchResult.Sent)
                {
                    if (LostLaunches > 0) LostLaunches--; else AppOpen = true;
                }
                else if (result == LaunchResult.NotAllowed) Clock += allowWait;
                return Task.FromResult(result);
            }

            public void AskedForRemote() => askedAt = Clock;

            public int SendWakeOnLan(string mac, string host)
            {
                Log.Add("wol " + mac + " " + host);
                Powered = true;
                return 4;
            }

            public Task<TvAddress> FindByMacAsync(string mac, CancellationToken token)
            {
                Log.Add("find " + mac);
                return Task.FromResult(Powered || Standby ? new TvAddress(RealHost) : null);
            }

            public void Moved(TvAddress address)
            {
                Log.Add("moved " + address);
                Address = address;
            }

            public Task<TvResult> PlayAsync(PlayArgs play, CancellationToken token)
            {
                Played = play;
                Log.Add("play");
                PlayingState = "BUFFERING";
                Seq++;
                return Task.FromResult(TvResult.Success(JObject.Parse("{\"status\":\"playing\"}")));
            }

            public Task<TvResult> StatusWaitAsync(int? sinceSeq, int timeoutMs, CancellationToken token)
            {
                if (sinceSeq == Seq && PlayingState == "BUFFERING") { PlayingState = "PLAYING"; Seq++; }
                var session = Played == null ? "null" : "{\"id\":\"" + Played.Query + "\",\"season\":" + Played.Season + ",\"episode\":" + Played.Episode + ",\"state\":\"" + PlayingState + "\"}";
                return Task.FromResult(TvResult.Success(JObject.Parse("{\"seq\":" + Seq + ",\"playback\":{\"active\":true,\"session\":" + session + "}}")));
            }

            public void Learned(SamsungInfo info) => Log.Add("learned " + info.Mac);

            public Task DelayAsync(TimeSpan delay, CancellationToken token)
            {
                Clock += delay;
                return Task.CompletedTask;
            }
        }

        private static readonly PlayArgs Severance = new PlayArgs { Query = "tt11280740", Name = "Severance", Season = 2, Episode = 4, PositionSeconds = 0 };

        private static async Task<(PlayProgress last, List<PlayProgress> steps)> Run(FakeTv tv)
        {
            var steps = new List<PlayProgress>();
            var last = await new PlayOnTv(tv).RunAsync(Severance, new SyncProgress(p =>
            {
                if (p.Text != null && p.Text.StartsWith("The TV is on", StringComparison.Ordinal)) tv.AskedForRemote();
                steps.Add(p);
            }), CancellationToken.None);
            return (last, steps);
        }

        private sealed class SyncProgress : IProgress<PlayProgress>
        {
            private readonly Action<PlayProgress> report;
            public SyncProgress(Action<PlayProgress> report) { this.report = report; }
            public void Report(PlayProgress value) => report(value);
        }

        [Fact]
        public async Task A_TV_that_is_off_is_woken_opened_and_played()
        {
            var tv = new FakeTv();
            var (last, steps) = await Run(tv);
            Assert.Equal(PlayStep.Playing, last.Step);
            Assert.Equal(new[] { "Waking the TV…", "Opening Direct…", "Starting Severance…", "Playing" }, steps.Select(s => s.Text));
            Assert.Equal(new[] { "wol 02:00:00:00:00:01 192.0.2.40", "learned 02:00:00:00:00:01", "launch Sent", "play" }, tv.Log);
            Assert.Equal(4, tv.Played.Episode);
        }

        [Fact]
        public async Task A_TV_in_standby_is_woken_too()
        {
            var tv = new FakeTv { Standby = true };
            var (last, _) = await Run(tv);
            Assert.Equal(PlayStep.Playing, last.Step);
            Assert.StartsWith("learned", tv.Log[0]);
            Assert.StartsWith("wol", tv.Log[1]);
        }

        [Fact]
        public async Task With_Direct_already_open_it_just_plays()
        {
            var tv = new FakeTv { Powered = true, AppOpen = true };
            var (last, steps) = await Run(tv);
            Assert.Equal(PlayStep.Playing, last.Step);
            Assert.Equal(new[] { "Starting Severance…", "Playing" }, steps.Select(s => s.Text));
            Assert.True(steps[0].TvOn && steps[0].AppOpen);
            Assert.Equal(new[] { "play" }, tv.Log);
        }

        [Fact]
        public async Task A_TV_that_is_on_with_Direct_closed_is_only_opened()
        {
            var tv = new FakeTv { Powered = true };
            var (last, steps) = await Run(tv);
            Assert.Equal(PlayStep.Playing, last.Step);
            Assert.DoesNotContain(tv.Log, l => l.StartsWith("wol", StringComparison.Ordinal));
            Assert.Contains("launch Sent", tv.Log);
        }

        [Fact]
        public async Task A_launch_sent_while_the_TV_is_still_starting_is_retried()
        {
            // Just after waking, the remote socket isn't up, then the first launch goes nowhere.
            var tv = new FakeTv { LostLaunches = 1 };
            tv.Launches.Enqueue(LaunchResult.Unreachable);
            tv.Launches.Enqueue(LaunchResult.Unreachable);
            var (last, _) = await Run(tv);
            Assert.Equal(PlayStep.Playing, last.Step);
            Assert.Equal(new[] { "launch Unreachable", "launch Unreachable", "launch Sent", "launch Sent", "play" }, tv.Log.Where(l => l.StartsWith("launch") || l == "play"));
        }

        [Fact]
        public async Task When_the_phone_cannot_open_Direct_it_asks_for_the_remote_and_carries_on()
        {
            var tv = new FakeTv { Powered = true, OpensByHandAfter = TimeSpan.FromSeconds(20) };
            for (var i = 0; i < 100; i++) tv.Launches.Enqueue(LaunchResult.Unreachable);
            var (last, steps) = await Run(tv);
            Assert.Equal(PlayStep.Playing, last.Step);
            var ask = steps.Single(s => s.Text.StartsWith("The TV is on", StringComparison.Ordinal));
            Assert.Equal(PlayStep.Opening, ask.Step);
            Assert.True(ask.TvOn);
            Assert.Equal("The TV is on. Open Direct with the remote.", ask.Text);
            Assert.Contains("play", tv.Log);
        }

        [Fact]
        public async Task If_Direct_is_never_opened_it_fails_pointing_at_the_remote()
        {
            var tv = new FakeTv { Powered = true };
            for (var i = 0; i < 100; i++) tv.Launches.Enqueue(LaunchResult.Unreachable);
            var start = tv.Clock;
            var (last, _) = await Run(tv);
            Assert.Equal(PlayStep.Failed, last.Step);
            Assert.Contains("remote", last.Text);
            Assert.DoesNotContain("play", tv.Log);
            Assert.True(tv.Clock - start <= PlayOnTv.OpenWait + PlayOnTv.ManualWait + TimeSpan.FromSeconds(30));
        }

        [Fact]
        public async Task The_first_time_it_waits_for_Allow_and_says_so()
        {
            var tv = new FakeTv { Powered = true, Paired = false };
            var (last, steps) = await Run(tv);
            Assert.Equal(PlayStep.Playing, last.Step);
            Assert.Equal(PlayOnTv.AllowWaitFirst, tv.LastAllowWait);
            Assert.Contains(steps, s => s.Step == PlayStep.Opening && s.Text.Contains("choose Allow"));
        }

        [Fact]
        public async Task Nobody_choosing_Allow_moves_straight_to_the_remote_with_the_setting_named()
        {
            var tv = new FakeTv { Powered = true, Paired = false, OpensByHandAfter = TimeSpan.FromSeconds(5) };
            tv.Launches.Enqueue(LaunchResult.NotAllowed);
            var (last, steps) = await Run(tv);
            Assert.Equal(PlayStep.Playing, last.Step);
            Assert.Single(tv.Log, l => l.StartsWith("launch"));
            Assert.Contains(steps, s => s.Text.StartsWith("The TV is on", StringComparison.Ordinal) && s.Text.Contains("Device Connection Manager"));
        }

        [Fact]
        public async Task Without_a_MAC_it_says_so_instead_of_waiting()
        {
            var tv = new FakeTv { Mac = null };
            var (last, _) = await Run(tv);
            Assert.Equal(PlayStep.Failed, last.Step);
            Assert.Contains("remote", last.Text);
            Assert.Empty(tv.Log);
        }

        [Fact]
        public async Task With_only_the_MAC_known_it_wakes_the_TV_and_finds_it_by_the_MAC()
        {
            // "Search again" used to wipe the address; a sleeping TV answers no search, so the phone could never wake it.
            var tv = new FakeTv { Address = null };
            var (last, steps) = await Run(tv);
            Assert.Equal(PlayStep.Playing, last.Step);
            Assert.Equal("Waking the TV…", steps[0].Text);
            Assert.Equal(new[] { "wol 02:00:00:00:00:01 ", "wol 02:00:00:00:00:01 ", "find 02:00:00:00:00:01", "moved 192.0.2.40", "learned 02:00:00:00:00:01", "launch Sent", "play" }, tv.Log);
        }

        [Fact]
        public async Task A_TV_that_moved_to_a_new_address_while_asleep_is_found_there()
        {
            var tv = new FakeTv { RealHost = "192.0.2.77" };
            var (last, _) = await Run(tv);
            Assert.Equal(PlayStep.Playing, last.Step);
            Assert.Contains("moved 192.0.2.77", tv.Log);
            Assert.Equal("192.0.2.77", tv.Address.Host);
        }

        [Fact]
        public async Task A_TV_found_nowhere_fails_after_the_wake_wait()
        {
            var tv = new FakeTv { Address = null, RealHost = "192.0.2.77" };
            var dead = new DeadTv(tv);
            var start = tv.Clock;
            var last = await new PlayOnTv(dead).RunAsync(Severance, null, CancellationToken.None);
            Assert.Equal(PlayStep.Failed, last.Step);
            Assert.Contains("didn't wake", last.Text);
            Assert.True(tv.Clock - start <= PlayOnTv.WakeWait + TimeSpan.FromSeconds(2));
        }

        [Fact]
        public async Task Without_an_address_or_a_MAC_it_asks_for_the_remote()
        {
            var tv = new FakeTv { Address = null, Mac = null };
            var (last, _) = await Run(tv);
            Assert.Equal(PlayStep.Failed, last.Step);
            Assert.Contains("remote", last.Text);
            Assert.Empty(tv.Log);
        }

        /// A TV that is unplugged: the wake packet does nothing.
        private sealed class DeadTv : IPlayOnTvHost
        {
            private readonly FakeTv tv;
            public DeadTv(FakeTv tv) { this.tv = tv; }
            public TvAddress Address => tv.Address;
            public string Mac => tv.Mac;
            public DateTimeOffset Now => tv.Now;
            public bool SamsungPaired => true;
            public Task<TvHello> HelloAsync(TvAddress address, TimeSpan timeout, CancellationToken token) => Task.FromResult<TvHello>(null);
            public Task<SamsungInfo> SamsungInfoAsync(string host, TimeSpan timeout, CancellationToken token) => Task.FromResult<SamsungInfo>(null);
            public Task<LaunchResult> SamsungLaunchAsync(string host, TimeSpan allowWait, CancellationToken token) => Task.FromResult(LaunchResult.Unreachable);
            public int SendWakeOnLan(string mac, string host) => 4;
            public Task<TvAddress> FindByMacAsync(string mac, CancellationToken token) => Task.FromResult<TvAddress>(null);
            public void Moved(TvAddress address) => throw new InvalidOperationException();
            public Task<TvResult> PlayAsync(PlayArgs play, CancellationToken token) => throw new InvalidOperationException();
            public Task<TvResult> StatusWaitAsync(int? sinceSeq, int timeoutMs, CancellationToken token) => throw new InvalidOperationException();
            public void Learned(SamsungInfo info) { }
            public Task DelayAsync(TimeSpan delay, CancellationToken token) => tv.DelayAsync(delay, token);
        }
    }
}
