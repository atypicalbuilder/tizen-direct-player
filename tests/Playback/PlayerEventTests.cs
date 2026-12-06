using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ru7100.Core;
using Ru7100.Core.Playback;
using Xunit;

namespace Ru7100.Tests.Playback
{
    /// The end of the media and a player error are acted on when the player reports them, without waiting for the
    /// next 5 s monitor pass (the manual clock never reaches it in these tests).
    public class PlayerEventTests
    {
        private static readonly CancellationToken None = CancellationToken.None;

        private static Harness ShowHarness(bool autoMonitor = true)
        {
            var h = new Harness();
            h.Options.AutoMonitor = autoMonitor;
            h.Catalog.Metas["tt100"] = FakeCatalog.Series("tt100", "Show", 1, 3);
            h.Resolver.Streams = videoId => new[] { Harness.Torrent("A-" + videoId), Harness.Torrent("B-" + videoId) };
            return h;
        }

        /// Watched (past 90 %) but short of the binge hand-over point, so only the end of the media moves on.
        private static async Task WatchedAsync(Harness h)
        {
            h.Player.State = PlayerState.Playing;
            h.Player.DurationMs = 2_400_000;
            h.Player.PositionMs = 2_200_000;
            await h.Session.PendingSubtitleWork;
            await h.PlayTicksAsync(3);
            Assert.True(h.Session.GetStatus().Session.MarkedWatched);
        }

        [Fact]
        public async Task TheEndOfTheMediaAdvancesTheBingeAtOnce()
        {
            using (var h = ShowHarness())
            {
                var session = await h.StartAsync();
                await session.PlayAsync(new PlayRequest { MetaId = "tt100", Season = 1, Episode = 1, Mode = PlaybackMode.Binge }, None);
                await WatchedAsync(h);
                Assert.Equal("tt100:1:1", session.CurrentVideo.Id);

                h.Player.RaiseState(PlayerState.Completed);
                await session.PendingStateTick;
                await Wait.Until(() => session.CurrentVideo?.Id == "tt100:1:2", "the next episode");
            }
        }

        [Fact]
        public async Task TheEndOfTheMediaEndsASingleEpisodeAtOnce()
        {
            using (var h = ShowHarness())
            {
                var session = await h.StartAsync();
                await session.PlayAsync(new PlayRequest { MetaId = "tt100", Season = 1, Episode = 1 }, None);
                await WatchedAsync(h);
                Assert.True(session.GetStatus().Active);

                h.Player.RaiseState(PlayerState.Completed);
                await session.PendingStateTick;
                var status = session.GetStatus();
                Assert.False(status.Active);
                Assert.Equal("ended", status.LastSession.EndReason);
            }
        }

        [Fact]
        public async Task APlayerErrorReplacesTheSourceAtOnce()
        {
            using (var h = ShowHarness())
            {
                var session = await h.StartAsync();
                await session.PlayAsync(new PlayRequest { MetaId = "tt100", Season = 1, Episode = 1 }, None);
                h.Player.State = PlayerState.Playing;
                h.Player.DurationMs = 2_400_000;
                h.Player.PositionMs = 600_000;
                await session.PendingSubtitleWork;   // holds the session briefly after a start; a pass then waits for the next
                var opens = h.Opener.CallCount;

                h.Player.RaiseState(PlayerState.Error);
                await session.PendingStateTick;
                Assert.True(h.Opener.CallCount > opens);   // a replacement source was opened
            }
        }

        [Fact]
        public async Task AnErrorWhileTheSessionIsBusyIsActedOnOnceItIsFree()
        {
            using (var h = ShowHarness())
            {
                var session = await h.StartAsync();
                await session.PlayAsync(new PlayRequest { MetaId = "tt100", Season = 1, Episode = 1 }, None);
                h.Player.State = PlayerState.Playing;
                h.Player.DurationMs = 2_400_000;
                h.Player.PositionMs = 600_000;
                await session.PendingSubtitleWork;
                var landed = new TaskCompletionSource<bool>();
                h.Player.SeekHook = (position, token) => { h.Player.PositionMs = position; return landed.Task; };
                var seek = session.SeekAsync(700_000, None);   // holds the session until the seek lands
                var opens = h.Opener.CallCount;

                h.Player.RaiseState(PlayerState.Error);
                await ManualClock.Settle();
                Assert.Equal(opens, h.Opener.CallCount);   // waiting, not dropped
                landed.SetResult(true);
                await seek;
                await h.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(250));
                await session.PendingStateTick;
                Assert.True(h.Opener.CallCount > opens);
            }
        }

        [Fact]
        public async Task OtherStatesAndManualMonitoringStartNoPass()
        {
            using (var h = ShowHarness())
            {
                var session = await h.StartAsync();
                await session.PlayAsync(new PlayRequest { MetaId = "tt100", Season = 1, Episode = 1 }, None);
                var before = session.PendingStateTick;
                h.Player.RaiseState(PlayerState.Buffering);
                h.Player.RaiseState(PlayerState.Playing);
                Assert.Same(before, session.PendingStateTick);
            }
            using (var h = ShowHarness(autoMonitor: false))
            {
                var session = await h.StartAsync();
                await session.PlayAsync(new PlayRequest { MetaId = "tt100", Season = 1, Episode = 1 }, None);
                await WatchedAsync(h);
                h.Player.RaiseState(PlayerState.Completed);
                Assert.Same(Task.CompletedTask, session.PendingStateTick);   // tests that step TickAsync keep control
                Assert.True(session.GetStatus().Active);
            }
        }
    }
}
