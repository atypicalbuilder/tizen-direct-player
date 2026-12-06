// The phone companion's TV client (phone/Client) against the contract in docs/phone-api.md and the real core types.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Direct.Phone.Client;
using Newtonsoft.Json.Linq;
using Ru7100.Core;
using Ru7100.Core.Api;
using Xunit;

namespace Ru7100.Tests.Phone
{
    public sealed class PhoneSigningTests
    {
        private static readonly byte[] Secret = Enumerable.Range(7, 32).Select(i => (byte)i).ToArray();
        private static readonly DateTimeOffset Now = new DateTimeOffset(2026, 11, 28, 19, 0, 0, TimeSpan.Zero);

        [Fact]
        public void A_signed_request_passes_the_TVs_own_check()
        {
            var key = new PhoneKey("phone-owner", Secret);
            var body = Encoding.UTF8.GetBytes("{\"command\":\"playback.pause\"}");
            var signed = RequestSigner.Sign(key, "POST", "/api", body, Now);
            var tv = new ApiAuthenticator(new[] { new ApiKey("phone-owner", Secret, new[] { ApiScopes.Playback, ApiScopes.Library }) }, () => Now);

            var result = tv.Authenticate("POST", "/api", signed.Key, signed.Time, signed.Nonce, signed.Signature, body);

            Assert.True(result.Succeeded, result.Failure);
            Assert.Equal("phone-owner", signed.Key);
            Assert.Equal(Now.ToUnixTimeSeconds().ToString(), signed.Time);
        }

        [Fact]
        public void The_signature_covers_method_path_and_body()
        {
            var key = new PhoneKey("phone-owner", Secret);
            var body = Encoding.UTF8.GetBytes("{\"command\":\"playback.pause\"}");
            var signed = RequestSigner.Sign(key, "POST", "/api", body, Now);
            var tv = new ApiAuthenticator(new[] { new ApiKey("phone-owner", Secret, new[] { ApiScopes.Playback }) }, () => Now);

            Assert.Equal("bad_signature", tv.Authenticate("POST", "/api", signed.Key, signed.Time, signed.Nonce, signed.Signature, Encoding.UTF8.GetBytes("{}")).Failure);
            Assert.Equal("bad_signature", tv.Authenticate("GET", "/api/status", signed.Key, signed.Time, signed.Nonce, signed.Signature, body).Failure);
            Assert.Equal("ok", tv.Authenticate("POST", "/api", signed.Key, signed.Time, signed.Nonce, signed.Signature, body).Failure ?? "ok");
            // The same nonce is never accepted twice, so every attempt signs again.
            Assert.Equal("replay", tv.Authenticate("POST", "/api", signed.Key, signed.Time, signed.Nonce, signed.Signature, body).Failure);
        }

        [Fact]
        public void A_status_GET_signs_an_empty_body()
        {
            var key = new PhoneKey("phone-owner", Secret);
            var signed = RequestSigner.Sign(key, "GET", "/api/status", null, Now, nonce: "abcdefghijklmnop1234");
            Assert.Equal(ApiAuthenticator.Sign(Secret, "GET", "/api/status", signed.Time, "abcdefghijklmnop1234", new byte[0]), signed.Signature);
        }

        [Fact]
        public void Nonces_are_fresh_and_in_the_TVs_alphabet()
        {
            var nonces = Enumerable.Range(0, 200).Select(_ => RequestSigner.NewNonce()).ToList();
            Assert.Equal(200, nonces.Distinct().Count());
            Assert.All(nonces, n => Assert.Matches("^[A-Za-z0-9]{24}$", n));
        }

        [Fact]
        public void The_embedded_key_is_read_and_a_build_without_one_has_none()
        {
            var json = "{\"id\":\"phone-owner\",\"secret\":\"" + Convert.ToBase64String(Secret) + "\"}";
            var key = PhoneKey.Parse(json);
            Assert.Equal("phone-owner", key.Id);
            Assert.Equal(Secret, key.Secret);
            Assert.Null(PhoneKey.Parse("{\"id\":\"x\",\"secret\":\"" + Convert.ToBase64String(new byte[8]) + "\"}"));
            Assert.Null(PhoneKey.Parse("not json"));
            Assert.Null(PhoneKey.FromAssembly(typeof(PhoneSigningTests).Assembly));
        }
    }

    public sealed class TvHelloTests
    {
        [Fact]
        public void The_contract_answer_is_a_Direct_TV()
        {
            var hello = TvHello.Parse("{\"app\": \"direct\", \"apiVersion\": 1, \"version\": \"0.2.0\", \"platform\": \"tizen\", \"name\": \"Living room TV\", \"mac\": \"02-00-00-00-00-01\"}");
            Assert.True(hello.IsDirect);
            Assert.Equal("tizen", hello.Platform);
            Assert.Equal("0.2.0", hello.AppVersion);
            Assert.Equal("Living room TV", hello.DisplayName);
            Assert.Equal("02:00:00:00:00:01", hello.Mac);
        }

        [Fact]
        public void Other_apps_versions_and_junk_are_not()
        {
            Assert.False(TvHello.Parse("{\"app\": \"other\", \"apiVersion\": 1}").IsDirect);
            Assert.False(TvHello.Parse("{\"app\": \"direct\", \"apiVersion\": 2}").IsDirect);
            Assert.False(TvHello.Parse("{\"app\": \"direct\"}").IsDirect);
            Assert.Null(TvHello.Parse("<html>"));
            Assert.Null(TvHello.Parse("[1,2]"));
        }

        [Fact]
        public void A_missing_name_or_mac_falls_back()
        {
            var hello = TvHello.Parse("{\"app\": \"direct\", \"apiVersion\": 1, \"platform\": \"android\", \"name\": null, \"mac\": null}");
            Assert.True(hello.IsDirect);
            Assert.Equal("TV", hello.DisplayName);
            Assert.Null(hello.Mac);
        }

        [Fact]
        public void Tizens_hello_has_no_name_of_its_own()
        {
            var hello = TvHello.Parse("{\"app\": \"direct\", \"apiVersion\": 1, \"version\": null, \"platform\": \"tizen\", \"name\": \"TV\", \"mac\": null}");
            Assert.True(hello.IsDirect);
            Assert.Null(hello.AppVersion);
            Assert.False(hello.HasOwnName);
            Assert.True(TvHello.Parse("{\"app\": \"direct\", \"apiVersion\": 1, \"name\": \"Den\"}").HasOwnName);
        }

        [Fact]
        public void An_enveloped_answer_is_read_too()
        {
            Assert.True(TvHello.Parse("{\"ok\": true, \"result\": {\"app\": \"direct\", \"apiVersion\": 1}}").IsDirect);
        }

        [Theory]
        [InlineData("192.0.2.10", "192.0.2.10", 45552)]
        [InlineData("192.0.2.10:45560", "192.0.2.10", 45560)]
        [InlineData(" http://10.0.2.2:45552/ ", "10.0.2.2", 45552)]
        [InlineData("tv.local", "tv.local", 45552)]
        public void Addresses_parse(string text, string host, int port)
        {
            var address = TvAddress.Parse(text);
            Assert.Equal(host, address.Host);
            Assert.Equal(port, address.Port);
        }

        [Theory]
        [InlineData("")]
        [InlineData("192.0.2.10:0")]
        [InlineData("192.0.2.10:99999")]
        [InlineData("a b")]
        public void Bad_addresses_do_not(string text) => Assert.Null(TvAddress.Parse(text));
    }

    public sealed class SnapshotParsingTests
    {
        private const string Contract = @"{
          ""version"": ""v1"", ""unchanged"": false, ""generatedAt"": ""2026-11-28T19:00:00Z"",
          ""hero"": { ""tile"": { ""id"": ""tt11280740"", ""type"": ""series"", ""name"": ""Severance"", ""background"": ""https://img/sev-bg"",
                                 ""logo"": ""https://img/sev-logo"", ""videoId"": ""tt11280740:2:4"", ""season"": 2, ""episode"": 4,
                                 ""episodeTitle"": ""Woe's Hollow"", ""badge"": ""New Episode"", ""released"": ""2026-11-28"", ""action"": ""play"" },
                      ""reason"": ""new-episode"" },
          ""rows"": [
            { ""key"": ""continue"", ""title"": ""Continue watching"", ""items"": [
                { ""id"": ""tt14688458"", ""type"": ""series"", ""name"": ""Silo"", ""background"": ""https://img/silo"", ""season"": 2, ""episode"": 3,
                  ""progress"": 0.36, ""remainingMs"": 1870000, ""action"": ""resume"" } ] },
            { ""key"": ""new"", ""title"": ""New episodes of your shows"", ""items"": [] },
            { ""key"": ""foryou"", ""title"": ""For you"", ""items"": [ { ""id"": ""tt15677150"", ""type"": ""series"", ""name"": ""Shrinking"", ""poster"": ""https://img/shr"" } ] }
          ],
          ""nowPlaying"": null,
          ""settings"": { ""uiLanguage"": ""en"" },
          ""somethingNew"": { ""the phone"": ""ignores it"" }
        }";

        [Fact]
        public void The_contract_snapshot_parses()
        {
            var s = PhoneSnapshot.Parse(ApiJson.Parse(Contract));
            Assert.Equal("v1", s.Version);
            Assert.False(s.Unchanged);
            Assert.Equal("en", s.UiLanguage);
            Assert.Null(s.NowPlaying);
            Assert.Equal("new-episode", s.Hero.Reason);
            Assert.Equal("Severance", s.Hero.Tile.Name);
            Assert.Equal(2, s.Hero.Tile.Season);
            Assert.Equal(4, s.Hero.Tile.Episode);
            Assert.Equal("play", s.Hero.Tile.Action);
            Assert.Equal("Woe's Hollow", s.Hero.Tile.EpisodeTitle);
            // The empty row is dropped; the order is the TV's.
            Assert.Equal(new[] { "continue", "foryou" }, s.Rows.Select(r => r.Key));
            var silo = s.Rows[0].Items[0];
            Assert.Equal(0.36, silo.Progress);
            Assert.Equal(1870000L, silo.RemainingMs);
            Assert.Equal("resume", silo.Action);
            // Absent fields stay empty, and a tile without an action opens.
            var shrinking = s.Rows[1].Items[0];
            Assert.Null(shrinking.Season);
            Assert.Null(shrinking.Progress);
            Assert.Equal("open", shrinking.Action);
        }

        [Fact]
        public void An_unchanged_answer_is_just_the_version()
        {
            var s = PhoneSnapshot.Parse(ApiJson.Parse("{\"version\": \"v1\", \"unchanged\": true}"));
            Assert.True(s.Unchanged);
            Assert.Equal("v1", s.Version);
            Assert.Empty(s.Rows);
            Assert.Null(s.Hero);
        }

        [Fact]
        public void Now_playing_reads_the_TVs_real_playback_object()
        {
            var real = new PlaybackSnapshot
            {
                Active = true,
                Session = new PlaybackSession
                {
                    Id = "tt14688458", Name = "Silo", VideoId = "tt14688458:2:3", Season = 2, Episode = 3, Mode = "binge",
                    State = PlayerState.Playing, StartedAt = new DateTimeOffset(2026, 11, 28, 18, 30, 0, TimeSpan.Zero),
                    PositionMs = 1_070_000, DurationMs = 2_940_000, StopAfterCurrent = true,
                    AudioTracks = new[] { new TrackInfo { Index = 0, Language = "en", Label = "English 5.1" } },
                    SubtitleTracks = new[] { new TrackInfo { Index = 0, Language = "en" }, new TrackInfo { Index = 1, Language = "fr" } },
                    SelectedSubtitle = 1,
                },
            };
            var json = "{\"version\":\"v2\",\"unchanged\":false,\"rows\":[],\"nowPlaying\":" + ApiJson.Serialize(real) + "}";

            var now = PhoneSnapshot.ParseJson(json).NowPlaying;

            Assert.True(now.Active);
            var session = now.Current;
            Assert.Equal("tt14688458", session.Id);
            Assert.Equal("PLAYING", session.State);
            Assert.True(session.IsPlaying);
            Assert.Equal(1_070_000, session.PositionMs);
            Assert.Equal(2_940_000, session.DurationMs);
            Assert.True(session.StopAfterCurrent);
            Assert.Equal("binge", session.Mode);
            Assert.Equal("English 5.1", session.AudioTracks.Single().Label);
            Assert.Equal(2, session.SubtitleTracks.Count);
            Assert.Equal(1, session.SelectedSubtitle);
        }

        [Fact]
        public void A_status_wait_answer_carries_seq_and_playback()
        {
            var real = new PlaybackSnapshot { Active = false, LastSession = new PlaybackSession { Id = "tt1", State = PlayerState.Completed, EndedAt = DateTimeOffset.UtcNow } };
            var at = DateTimeOffset.UtcNow;
            var update = StatusUpdate.Parse(ApiJson.Parse("{\"seq\": 7, \"playback\": " + ApiJson.Serialize(real) + "}"), at);
            Assert.Equal(7, update.Seq);
            Assert.Equal(at, update.ReceivedAt);
            Assert.Null(update.Playback.Current);
            Assert.Equal("COMPLETED", update.Playback.LastSession.State);
        }

        [Fact]
        public void A_state_the_phone_does_not_know_does_not_break_the_parse()
        {
            var playback = TvPlayback.Parse(ApiJson.Parse("{\"active\": true, \"session\": {\"id\": \"tt1\", \"state\": \"warming_up\", \"positionMs\": 12.6}}"));
            Assert.Equal("WARMING_UP", playback.Session.State);
            Assert.Equal(13, playback.Session.PositionMs);
            Assert.False(playback.Session.IsPlaying);
        }

        [Fact]
        public void The_tile_for_a_session_prefers_the_same_episode()
        {
            var s = PhoneSnapshot.Parse(ApiJson.Parse(Contract));
            Assert.Equal("https://img/silo", s.TileFor("tt14688458", 2, 3).Background);
            Assert.Equal("https://img/silo", s.TileFor("tt14688458", 2, 4).Background);
            Assert.Null(s.TileFor("tt0000001", 1, 1));
        }
    }

    public sealed class PlaybackClockTests
    {
        private static readonly DateTimeOffset At = new DateTimeOffset(2026, 11, 28, 19, 0, 0, TimeSpan.Zero);

        private static TvSession Session(string state, long position = 60_000, long duration = 120_000) =>
            new TvSession { State = state, PositionMs = position, DurationMs = duration };

        [Fact]
        public void Playing_moves_on_with_the_clock() =>
            Assert.Equal(72_500, PlaybackClock.PositionMs(Session("PLAYING"), At, At.AddMilliseconds(12_500)));

        [Theory]
        [InlineData("PAUSED")]
        [InlineData("BUFFERING")]
        [InlineData("PREPARING")]
        public void Anything_else_stands_still(string state) =>
            Assert.Equal(60_000, PlaybackClock.PositionMs(Session(state), At, At.AddSeconds(30)));

        [Fact]
        public void It_stops_at_the_duration() =>
            Assert.Equal(120_000, PlaybackClock.PositionMs(Session("PLAYING"), At, At.AddMinutes(10)));

        [Fact]
        public void An_unknown_duration_does_not_cap() =>
            Assert.Equal(660_000, PlaybackClock.PositionMs(Session("PLAYING", duration: 0), At, At.AddMinutes(10)));

        [Fact]
        public void A_clock_that_went_backwards_does_not_rewind() =>
            Assert.Equal(60_000, PlaybackClock.PositionMs(Session("PLAYING"), At, At.AddSeconds(-5)));

        [Fact]
        public void Fractions_clamp()
        {
            Assert.Equal(0.5, PlaybackClock.Fraction(60_000, 120_000));
            Assert.Equal(1, PlaybackClock.Fraction(200_000, 120_000));
            Assert.Equal(0, PlaybackClock.Fraction(10, 0));
        }
    }

    public sealed class WakeAndDiscoveryTests
    {
        [Fact]
        public void The_magic_packet_is_six_FF_then_the_MAC_sixteen_times()
        {
            var packet = WakeOnLan.MagicPacket("02:00:00:00:00:01");
            Assert.Equal(102, packet.Length);
            Assert.All(packet.Take(6), b => Assert.Equal(0xFF, b));
            for (var i = 0; i < 16; i++)
                Assert.Equal(new byte[] { 2, 0, 0, 0, 0, 1 }, packet.Skip(6 + i * 6).Take(6).ToArray());
            Assert.Null(WakeOnLan.MagicPacket("not a mac"));
        }

        [Fact]
        public void It_goes_to_the_broadcast_and_the_TVs_last_address_on_ports_9_and_7()
        {
            var targets = WakeOnLan.Targets("192.0.2.40").Select(t => t.ToString()).ToList();
            Assert.Equal(new[] { "255.255.255.255:9", "192.0.2.40:9", "255.255.255.255:7", "192.0.2.40:7" }, targets);
            Assert.Equal(2, WakeOnLan.Targets("tv.local").Count);
        }

        [Fact]
        public void The_subnet_probe_covers_the_24_without_the_phone()
        {
            var hosts = TvDiscovery.SubnetHosts(IPAddress.Parse("192.0.2.17"));
            Assert.Equal(253, hosts.Count);
            Assert.Equal("192.0.2.1", hosts.First().ToString());
            Assert.Equal("192.0.2.254", hosts.Last().ToString());
            Assert.DoesNotContain(hosts, h => h.ToString() == "192.0.2.17");
            Assert.Empty(TvDiscovery.SubnetHosts(IPAddress.Loopback));
            Assert.Empty(TvDiscovery.SubnetHosts(IPAddress.IPv6Loopback));
        }

        [Fact]
        public async Task The_MAC_sweep_finds_a_sleeping_Samsung_among_other_Samsungs()
        {
            Func<string, TimeSpan, CancellationToken, Task<SamsungInfo>> info = (host, timeout, token) => Task.FromResult(
                host == "192.0.2.4" ? new SamsungInfo { Mac = "02:00:00:00:00:04", PowerState = "standby" }
                : host == "192.0.2.9" ? new SamsungInfo { Mac = "02:00:00:00:00:09", PowerState = "on" }
                : null);
            var found = await TvDiscovery.FindSamsungByMacAsync(IPAddress.Parse("192.0.2.2"), "02-00-00-00-00-04", info, CancellationToken.None);
            Assert.Equal(new TvAddress("192.0.2.4"), found);
            Assert.Null(await TvDiscovery.FindSamsungByMacAsync(IPAddress.Parse("192.0.2.2"), "02:00:00:00:00:42", info, CancellationToken.None));
        }

        [Fact]
        public async Task Discovery_tries_the_cached_address_then_the_subnet_then_the_manual_one()
        {
            var asked = new List<string>();
            var tv = "192.0.2.40";
            Func<TvAddress, TimeSpan, CancellationToken, Task<TvHello>> hello = (a, t, c) =>
            {
                lock (asked) asked.Add(a.ToString());
                return Task.FromResult(a.Host == tv ? new TvHello { App = "direct", Version = 1, Name = "TV" } : null);
            };
            var discovery = new TvDiscovery(hello);

            var found = await discovery.FindAsync(new TvAddress("192.0.2.9"), IPAddress.Parse("192.0.2.17"), new TvAddress("10.0.2.2"), CancellationToken.None);
            Assert.Equal(tv, found.Address.Host);
            Assert.Equal("subnet", found.Source);
            Assert.Equal("192.0.2.9", asked[0]);
            Assert.DoesNotContain("10.0.2.2", asked);

            tv = "10.0.2.2";
            asked.Clear();
            found = await discovery.FindAsync(null, IPAddress.Parse("192.0.2.17"), new TvAddress("10.0.2.2"), CancellationToken.None);
            Assert.Equal("manual", found.Source);
            Assert.Equal("10.0.2.2", asked.Last());

            found = await discovery.FindAsync(new TvAddress("10.0.2.2"), null, null, CancellationToken.None);
            Assert.Equal("cached", found.Source);
        }

        [Fact]
        public void Samsungs_device_answer_gives_the_MAC_and_power_state()
        {
            var info = SamsungInfo.Parse("{\"device\": {\"wifiMac\": \"02:00:00:00:00:01\", \"PowerState\": \"standby\", \"modelName\": \"TEST\"}, \"name\": \"[TV] Test\"}");
            Assert.Equal("02:00:00:00:00:01", info.Mac);
            Assert.False(info.IsOn);
            Assert.Equal("Test", info.Name);
            Assert.True(SamsungInfo.Parse("{\"device\": {\"wifiMac\": \"02:00:00:00:00:01\"}}").IsOn);
            Assert.Null(SamsungInfo.Parse("{}"));
        }
    }

    public sealed class FormatsTests
    {
        private static readonly DateTime Today = new DateTime(2026, 11, 28);

        [Fact]
        public void Times_and_labels()
        {
            Assert.Equal("17:50", Formats.Clock(1_070_000));
            Assert.Equal("1:02:03", Formats.Clock(3_723_000));
            Assert.Equal("−31:10", Formats.Remaining(1_070_000, 2_940_000));
            Assert.Equal("S2:E3", Formats.Episode(2, 3));
            Assert.Null(Formats.Episode(null, 3));
            Assert.Equal("31m left", Formats.Left(1_870_000));
            Assert.Equal("1h 5m", Formats.Duration(3_900_000));
        }

        [Fact]
        public void Release_days_read_like_the_mocks()
        {
            Assert.Equal("out today", Formats.Released("2026-11-28", Today));
            Assert.Equal("yesterday", Formats.Released("2026-11-27", Today));
            Assert.Equal("Monday", Formats.Released("2026-11-23", Today));
            Assert.Equal("Tue", Formats.Released("2026-12-01", Today));
            Assert.Equal("tomorrow", Formats.Released("2026-11-29", Today));
            Assert.Equal("12 Dec", Formats.Released("2026-12-12", Today));
            Assert.Null(Formats.Released("soon", Today));
        }

        [Fact]
        public void Card_captions()
        {
            Assert.Equal("S2:E3 · 31m left", Formats.Caption(new Tile { Season = 2, Episode = 3, RemainingMs = 1_870_000, Progress = 0.36, Action = "resume" }, Today));
            Assert.Equal("S5:E3 · yesterday", Formats.Caption(new Tile { Season = 5, Episode = 3, Released = "2026-11-27", Action = "play" }, Today));
            Assert.Equal("Next episode · Tue", Formats.Caption(new Tile { Released = "2026-12-01", Action = "open" }, Today));
            Assert.Equal("Resume on TV", Formats.PlayLabel(new Tile { Action = "resume" }));
            Assert.Equal("Play on TV", Formats.PlayLabel(new Tile { Action = "open" }));
        }

        [Fact]
        public void Play_arguments_follow_the_tiles_action()
        {
            var play = PlayArgs.FromTile(new Tile { Id = "tt11280740", Type = "series", Season = 2, Episode = 4, Action = "play" }).ToArgs();
            Assert.Equal("tt11280740", (string)play["query"]);
            Assert.True((bool)play["confirmed"]);
            Assert.Equal(2, (int)play["season"]);
            Assert.Equal(0.0, (double)play["positionSeconds"]);
            var resume = PlayArgs.FromTile(new Tile { Id = "tt14688458", Season = 2, Episode = 3, Action = "resume" }).ToArgs();
            Assert.Null(resume["positionSeconds"]);
            var upcoming = PlayArgs.FromTile(new Tile { Id = "tt0804484", Season = 3, Episode = 8, Action = "open" }).ToArgs();
            Assert.Null(upcoming["season"]);
            Assert.Null(upcoming["episode"]);
            var next = PlayArgs.NextEpisode(new TvSession { Id = "tt14688458", Season = 2, Episode = 3 });
            Assert.Equal(4, next.Episode);
            Assert.Null(PlayArgs.NextEpisode(new TvSession { Id = "tt0000001" }));
        }
    }

    public sealed class ArtworkTests
    {
        [Fact]
        public void A_wide_card_falls_back_from_the_episode_still_to_the_show_backdrop_then_the_poster()
        {
            // Cinemeta has no still for many episodes (episodes.metahub.space answers 404), so a card must not rely on it.
            var tile = new Tile { Id = "tt15791630", Background = "https://episodes.metahub.space/tt15791630/8/8/w780.jpg", Poster = "p" };
            Assert.Equal(new[] { tile.Background, "https://images.metahub.space/background/medium/tt15791630/img", "p" }, Artwork.Wide(tile));
            Assert.Equal(new[] { "p", "https://images.metahub.space/background/medium/tt15791630/img", tile.Background }, Artwork.Tall(tile));
            Assert.Equal(new string[] { null, null, "p" }, Artwork.Wide(new Tile { Id = "kitsu:1", Poster = "p" }));
        }
    }

    public sealed class TrackNameTests
    {
        [Fact]
        public void A_label_that_is_only_a_language_code_shows_the_language_name()
        {
            Assert.Equal("Japanese", Formats.Track(new TvTrack { Index = 0, Language = "jp", Label = "jp" }));
            Assert.Equal("Japanese", Formats.Track(new TvTrack { Index = 0, Language = "jpn" }));
            Assert.Equal("English", Formats.Track(new TvTrack { Index = 0, Language = "en", Label = "English" }));
            Assert.Equal("English (external)", Formats.Track(new TvTrack { Index = 3, Language = "eng", Label = "English (external)" }));
            Assert.Equal("Track 2", Formats.Track(new TvTrack { Index = 1 }));
        }
    }
}
