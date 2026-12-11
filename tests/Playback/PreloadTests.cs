using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ru7100.Core;
using Ru7100.Core.Playback;
using Xunit;

namespace Ru7100.Tests.Playback
{
    /// Preloading: the source a start would pick is prefetched before Play, and the start then opens it first, alone.
    public class PreloadTests
    {
        private static readonly CancellationToken None = CancellationToken.None;
        private const long Length = 1_000_000_000;        // FakeSource
        private const long Duration = 2_000_000;          // 500 KB of media per second

        private static async Task<Harness> ShowAsync(Action<Harness> arrange = null)
        {
            var h = new Harness();
            h.Catalog.Metas["tt100"] = FakeCatalog.Series("tt100", "Show", 1, 4);
            h.Catalog.Metas["tt9"] = FakeCatalog.Movie("tt9", "Film");
            h.Resolver.Streams = videoId => new[] { Harness.Torrent("A-" + videoId), Harness.Torrent("B-" + videoId), Harness.Torrent("C-" + videoId) };
            arrange?.Invoke(h);
            await h.StartAsync();
            return h;
        }

        private static async Task PreloadAsync(Harness h, string videoId, bool afterFinished = false)
        {
            h.Session.Preload(MediaType.Series, "tt100", videoId, afterFinished);
            await h.Session.PendingPreload;
        }

        private static Task<PlayResult> PlayAsync(Harness h, int episode) =>
            h.Session.PlayAsync(new PlayRequest { MetaId = "tt100", Season = 1, Episode = episode }, None);

        [Theory]
        [InlineData("Show (2006 - 2013) S02E08.mkv", true)]
        [InlineData("Show.Revival.S02E09.mkv", true)]
        [InlineData("Show.Revival.1x08.mkv", true)]
        [InlineData("Show.Revival.S02E07-E08.mkv", false)]
        [InlineData("Show.Revival.S02.Complete.mkv", false)]
        [InlineData("Alternate.Name.S02E08.mkv", false)]
        [InlineData(null, false)]
        public void OnlyClearFileConflictsBlockAutomaticSelection(string file, bool conflict)
        {
            var meta = FakeCatalog.Series("tt100", "Show: Revival", 2, 8);
            Assert.Equal(conflict, EpisodeSource.Conflicts(meta, meta.Videos.Last(), new StreamCandidate { Filename = file }));
        }

        [Fact]
        public async Task WrongSeriesAndEpisodeAreExcludedBeforePreloadingAndRacing()
        {
            using (var h = await ShowAsync())
            {
                h.Catalog.Metas["tt100"].Summary.Name = "Show: Revival";
                var original = Harness.Torrent("original");
                original.Filename = "Show (2006 - 2013) S01E02.mkv";
                var wrong = Harness.Torrent("other");
                wrong.Filename = "Show.Revival.S01E03.mkv";
                var right = Harness.Torrent("right");
                right.Filename = "Show.Revival.S01E02.mkv";
                h.Resolver.Streams = id => new[] { original, wrong, right };
                await PreloadAsync(h, "tt100:1:2");
                Assert.Equal(right, Assert.Single(h.Opener.Prefetches).Candidate);
                Assert.Equal(PlayStatus.Playing, (await PlayAsync(h, 2)).Status);
                Assert.Equal(right, Assert.Single(h.Opener.Calls).Candidate);
            }
        }

        [Fact]
        public async Task PrefetchesTheSourceAStartWouldPickAndTheStartOpensItAlone()
        {
            using (var h = await ShowAsync())
            {
                await PreloadAsync(h, "tt100:1:2");
                Assert.Equal("A-tt100:1:2", Assert.Single(h.Opener.Prefetches).Candidate.Name);
                Assert.Equal(0, h.Opener.CallCount);

                h.Opener.Blocked.Add("A-tt100:1:2");   // still opening: nothing else may start beside a ready source yet
                var play = PlayAsync(h, 2);
                await h.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(1200));
                Assert.Equal("A-tt100:1:2", Assert.Single(h.Opener.Calls).Candidate.Name);
                h.Opener.Complete(h.Opener.Call("A-tt100:1:2"));
                Assert.Equal(PlayStatus.Playing, (await play).Status);
                Assert.Equal(1, h.Opener.CallCount);
            }
        }

        [Fact]
        public async Task AReadySourceThatDoesNotOpenIsRacedAfterTheHedgeDelay()
        {
            using (var h = await ShowAsync())
            {
                await PreloadAsync(h, "tt100:1:2");
                h.Opener.Blocked.Add("A-tt100:1:2");
                var play = PlayAsync(h, 2);
                await h.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(1600));
                Assert.Equal(PlayStatus.Playing, (await play).Status);
                Assert.Equal("B-tt100:1:2", h.Session.CurrentCandidate.Name);
            }
        }

        [Fact]
        public async Task WithoutAPreloadAStartRacesAsBefore()
        {
            using (var h = await ShowAsync())
            {
                foreach (var name in new[] { "A-", "B-", "C-" })
                    h.Opener.Blocked.Add(name + "tt100:1:2");
                var play = PlayAsync(h, 2);
                await h.Clock.AdvanceAsync(TimeSpan.Zero);
                for (var i = 0; i < 100 && h.Opener.CallCount < 3; i++)
                    await Task.Delay(10);
                Assert.Equal(3, h.Opener.CallCount);
                h.Opener.Complete(h.Opener.Call("B-tt100:1:2"));
                Assert.Equal(PlayStatus.Playing, (await play).Status);
            }
        }

        /// Rankings move between the preload and the start: the preloaded source still goes first among its equals, and is
        /// ignored when something clearly better turned up.
        [Theory]
        [InlineData(7, "A-tt100:1:2")]
        [InlineData(6, "B-tt100:1:2")]
        public async Task ThePreloadedSourceLeadsOnlyWithinTheBestGroup(int preloadedTierLater, string expected)
        {
            using (var h = await ShowAsync())
            {
                await PreloadAsync(h, "tt100:1:2");
                h.Resolver.Streams = videoId => new[] { Harness.Torrent("B-" + videoId), Harness.Torrent("A-" + videoId, preloadedTierLater) };
                Assert.Equal(PlayStatus.Playing, (await PlayAsync(h, 2)).Status);
                Assert.Equal(expected, h.Session.CurrentCandidate.Name);
            }
        }

        [Fact]
        public async Task AStartOfSomethingElseLetsGoOfThePreload()
        {
            using (var h = await ShowAsync(x => x.Opener.PrefetchGate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)))
            {
                h.Session.Preload(MediaType.Series, "tt100", "tt100:1:2");
                await WaitFor(() => h.Opener.Prefetches.Count == 1);
                Assert.Equal(PlayStatus.Playing, (await PlayAsync(h, 3)).Status);
                Assert.True(h.Opener.Prefetches[0].Token.IsCancellationRequested);
                Assert.Equal(1, h.Opener.Releases);
                await h.Session.PendingPreload;
            }
        }

        [Fact]
        public async Task AStartTakesOverAPreloadThatIsStillRunning()
        {
            using (var h = await ShowAsync(x => x.Opener.PrefetchGate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)))
            {
                h.Session.Preload(MediaType.Series, "tt100", "tt100:1:2");
                await WaitFor(() => h.Opener.Prefetches.Count == 1);
                Assert.Equal(PlayStatus.Playing, (await PlayAsync(h, 2)).Status);
                Assert.Equal("A-tt100:1:2", h.Session.CurrentCandidate.Name);
                Assert.False(h.Opener.Prefetches[0].Token.IsCancellationRequested);   // the open takes the torrent over as it is
                Assert.Equal(0, h.Opener.Releases);
                h.Opener.PrefetchGate.TrySetResult("taken over");
                await h.Session.PendingPreload;
            }
        }

        [Fact]
        public async Task ASourcePickedByHandIsNotHeldUpByThePreload()
        {
            using (var h = await ShowAsync())
            {
                await PreloadAsync(h, "tt100:1:2");
                var result = await h.Session.PlayAsync(new PlayRequest { MetaId = "tt100", Season = 1, Episode = 2, Source = Harness.Torrent("C-tt100:1:2") }, None);
                Assert.Equal(PlayStatus.Playing, result.Status);
                Assert.Equal("C-tt100:1:2", h.Session.CurrentCandidate.Name);
                Assert.Equal(1, h.Opener.Releases);
            }
        }

        [Fact]
        public async Task MovingOnGivesUpAnUnfinishedPreloadAndKeepsAFinishedOne()
        {
            using (var h = await ShowAsync(x => x.Opener.PrefetchGate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)))
            {
                h.Session.Preload(MediaType.Series, "tt100", "tt100:1:2");
                await WaitFor(() => h.Opener.Prefetches.Count == 1);
                h.Session.CancelPreload();
                await h.Session.PendingPreload;
                Assert.True(h.Opener.Prefetches[0].Token.IsCancellationRequested);

                h.Opener.PrefetchGate = null;
                await PreloadAsync(h, "tt100:1:3");
                h.Session.CancelPreload();
                Assert.False(h.Opener.Prefetches[1].Token.IsCancellationRequested);
                Assert.True(h.Opener.IsPrefetched(h.Opener.Prefetches[1].Candidate));
            }
        }

        [Fact]
        public async Task TheSameTitleIsPreloadedOnceWhileItIsHeld()
        {
            using (var h = await ShowAsync())
            {
                await PreloadAsync(h, "tt100:1:2");
                await PreloadAsync(h, "tt100:1:2");
                Assert.Single(h.Opener.Prefetches);
                h.Opener.ReleasePrefetches();   // its hold ended, or the TV ran low on memory
                await PreloadAsync(h, "tt100:1:2");
                Assert.Equal(2, h.Opener.Prefetches.Count);
            }
        }

        [Fact]
        public async Task AFinishedEpisodePreloadsTheNextOne()
        {
            using (var h = await ShowAsync())
            {
                await PreloadAsync(h, "tt100:1:2", afterFinished: true);
                Assert.Equal("A-tt100:1:3", Assert.Single(h.Opener.Prefetches).Candidate.Name);
                Assert.Equal(PlayStatus.Playing, (await PlayAsync(h, 3)).Status);
                Assert.Equal(0, h.Opener.Releases);
            }
        }

        [Fact]
        public async Task MoviesPreloadByTheirOwnId()
        {
            using (var h = await ShowAsync())
            {
                h.Session.Preload(MediaType.Movie, "tt9", null);
                await h.Session.PendingPreload;
                Assert.Equal("A-tt9", Assert.Single(h.Opener.Prefetches).Candidate.Name);
            }
        }

        [Fact]
        public async Task BrowsingNeverPreloadsWhileSomethingPlays()
        {
            using (var h = await ShowAsync())
            {
                await PlayAsync(h, 1);
                await PreloadAsync(h, "tt100:1:4");
                Assert.Empty(h.Opener.Prefetches);
            }
        }

        // ---- next episode ----

        private static FakeSource Playing(Harness h, double ratio, long ahead, double rate = 0)
        {
            h.Player.State = PlayerState.Playing;
            h.Player.DurationMs = Duration;
            h.Player.PositionMs = (long)(Duration * ratio);
            var source = h.Opener.Opened.Single(o => o.PlayerUrl == h.Player.LastUrl && !o.Disposed);   // the race's winner
            source.ContiguousBytesAhead = ahead;
            source.ReadyThroughBytes = (long)(Length * ratio) + ahead;
            source.DownloadBytesPerSecond = rate;
            return source;
        }

        private static async Task TickAsync(Harness h)
        {
            await h.Clock.AdvanceAsync(TimeSpan.FromSeconds(5));
            h.Player.PositionMs += 5000;
            await h.Session.TickAsync();
            await h.Session.PendingPreload;
        }

        [Fact]
        public async Task TheNextEpisodeIsPreloadedPastTheMiddleWhileTheDownloadIsIdle()
        {
            using (var h = await ShowAsync())
            {
                await PlayAsync(h, 1);
                Playing(h, 0.4, 40_000_000);
                await TickAsync(h);
                Assert.Empty(h.Opener.Prefetches);                 // too early
                Playing(h, 0.55, 40_000_000, rate: 900_000);
                await TickAsync(h);
                Assert.Empty(h.Opener.Prefetches);                 // still downloading
                Playing(h, 0.55, 10_000_000);
                await TickAsync(h);
                Assert.Empty(h.Opener.Prefetches);                 // 20 s ahead: a thin buffer
                Playing(h, 0.55, 40_000_000);
                await TickAsync(h);
                Assert.Equal("A-tt100:1:2", Assert.Single(h.Opener.Prefetches).Candidate.Name);
                await TickAsync(h);
                Assert.Single(h.Opener.Prefetches);                // once per episode
            }
        }

        [Fact]
        public async Task ACompleteFileIsIdleHoweverLittleIsLeft()
        {
            using (var h = await ShowAsync())
            {
                await PlayAsync(h, 1);
                var source = Playing(h, 0.97, 30_000_000, rate: 0);
                source.ReadyThroughBytes = Length;
                await TickAsync(h);
                Assert.Single(h.Opener.Prefetches);
            }
        }

        /// The playing season pack holds the next episode too: its peers are connected already.
        [Fact]
        public async Task TheNextEpisodePrefersTheTorrentThatIsPlaying()
        {
            using (var h = await ShowAsync(x => x.Resolver.Streams = videoId => videoId.EndsWith(":1")
                ? new[] { Harness.Torrent("Pack", fileIndex: 0) }
                : new[] { Harness.Torrent("Single-" + videoId), Harness.Torrent("Pack", fileIndex: 1) }))
            {
                await PlayAsync(h, 1);
                Playing(h, 0.6, 40_000_000);
                await TickAsync(h);
                var picked = Assert.Single(h.Opener.Prefetches).Candidate;
                Assert.Equal("Pack", picked.Name);
                Assert.Equal(1, picked.FileIndex);
                Assert.Equal(PlayStatus.Playing, (await PlayAsync(h, 2)).Status);
                Assert.Equal("Pack", h.Session.CurrentCandidate.Name);
            }
        }

        [Fact]
        public async Task NothingIsPreloadedWhilePausedOrWhenPlaybackStopsAfterThisEpisode()
        {
            using (var h = await ShowAsync())
            {
                await PlayAsync(h, 1);
                await h.Session.StopAfterCurrentAsync(true, None);
                Playing(h, 0.6, 40_000_000);
                await TickAsync(h);
                Assert.Empty(h.Opener.Prefetches);
                await h.Session.StopAfterCurrentAsync(false, None);
                await h.Session.PauseAsync(None);
                h.Player.State = PlayerState.Paused;
                await TickAsync(h);
                Assert.Empty(h.Opener.Prefetches);
            }
        }

        [Fact]
        public async Task TheLastEpisodeHasNothingToPreload()
        {
            using (var h = await ShowAsync())
            {
                await PlayAsync(h, 4);
                Playing(h, 0.6, 40_000_000);
                await TickAsync(h);
                Assert.Empty(h.Opener.Prefetches);
            }
        }

        private static async Task WaitFor(Func<bool> done)
        {
            for (var i = 0; i < 200 && !done(); i++)
                await Task.Delay(10);
            Assert.True(done());
        }
    }
}
