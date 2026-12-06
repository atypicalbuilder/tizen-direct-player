using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ru7100.Core;
using Ru7100.Core.Playback;
using Xunit;

namespace Ru7100.Tests.Playback
{
    /// A start does not repeat lookups whose answer it already has: the screen's metadata, a library entry that cannot
    /// change a confirmed episode and start, the episode list in memory at a binge hand-over.
    public class PlayStartLookupTests
    {
        private static readonly CancellationToken None = CancellationToken.None;

        private static Harness ShowHarness(out MetaDetail show, int episodes = 4)
        {
            var h = new Harness();
            show = FakeCatalog.Series("tt100", "Show", 1, episodes);
            h.Catalog.Metas[show.Summary.Id] = show;
            h.Resolver.Streams = videoId => new[] { Harness.Torrent("A-" + videoId), Harness.Torrent("B-" + videoId) };
            h.Library.Entries["tt100"] = new LibraryEntry
            {
                Id = "tt100", State = new LibraryState { VideoId = "tt100:1:2", TimeOffsetMs = 300_000, DurationMs = 2_400_000 },
            };
            return h;
        }

        [Fact]
        public async Task AConfirmedEpisodeWithItsStartAndMetadataSkipsTheCatalogAndTheLibrary()
        {
            using (var h = ShowHarness(out var show))
            {
                var session = await h.StartAsync();
                var result = await session.PlayAsync(new PlayRequest
                {
                    MetaId = "tt100", Type = MediaType.Series, Season = 1, Episode = 3, Confirmed = true, StartMs = 0, Meta = show,
                }, None);
                Assert.Equal(PlayStatus.Playing, result.Status);
                Assert.Equal("tt100:1:3", result.Video.Id);
                Assert.Equal(0, h.Player.Opens.Single().StartMs);
                Assert.Equal(0, h.Catalog.MetaCalls);
                Assert.Equal(0, h.Library.Gets);
            }
        }

        [Fact]
        public async Task AConfirmedMovieWithItsStartSkipsTheLibrary()
        {
            using (var h = ShowHarness(out _))
            {
                var movie = FakeCatalog.Movie("tt9", "Film");
                h.Catalog.Metas["tt9"] = movie;
                h.Resolver.Streams = videoId => new[] { Harness.Torrent("M-" + videoId) };
                var session = await h.StartAsync();
                var result = await session.PlayAsync(new PlayRequest
                {
                    MetaId = "tt9", Type = MediaType.Movie, Confirmed = true, StartMs = 42_000, Meta = movie,
                }, None);
                Assert.Equal(PlayStatus.Playing, result.Status);
                Assert.Equal(42_000, h.Player.Opens.Single().StartMs);
                Assert.Equal(0, h.Library.Gets);
            }
        }

        [Fact]
        public async Task MetadataForAnotherTitleOrTypeIsNotTrusted()
        {
            using (var h = ShowHarness(out var show))
            {
                var other = FakeCatalog.Series("tt200", "Other", 1, 4);
                var session = await h.StartAsync();
                var result = await session.PlayAsync(new PlayRequest
                {
                    MetaId = "tt100", Type = MediaType.Series, Season = 1, Episode = 3, Confirmed = true, StartMs = 0, Meta = other,
                }, None);
                Assert.Equal("tt100:1:3", result.Video.Id);
                Assert.Equal(1, h.Catalog.MetaCalls);

                await session.PlayAsync(new PlayRequest { MetaId = "tt100", Season = 1, Episode = 3, Confirmed = true, StartMs = 0, Meta = show }, None);
                Assert.Equal(2, h.Catalog.MetaCalls);   // no type given: looked up as before
            }
        }

        [Fact]
        public async Task ABareSeriesTitleStillReadsTheLibraryForItsResumePoint()
        {
            using (var h = ShowHarness(out var show))
            {
                var session = await h.StartAsync();
                var result = await session.PlayAsync(new PlayRequest { MetaId = "tt100", Type = MediaType.Series, Confirmed = true, Meta = show }, None);
                Assert.Equal("tt100:1:2", result.Video.Id);
                Assert.Equal(300_000, h.Player.Opens.Single().StartMs);
                Assert.Equal(1, h.Library.Gets);
                Assert.Equal(0, h.Catalog.MetaCalls);
            }
        }

        [Fact]
        public async Task AnEpisodeWithoutAStartStillResumesFromTheLibrary()
        {
            using (var h = ShowHarness(out var show))
            {
                var session = await h.StartAsync();
                await session.PlayAsync(new PlayRequest { MetaId = "tt100", Type = MediaType.Series, Season = 1, Episode = 2, Confirmed = true, Meta = show }, None);
                Assert.Equal(300_000, h.Player.Opens.Single().StartMs);
                Assert.Equal(1, h.Library.Gets);
            }
        }

        [Fact]
        public async Task TheBingeHandOverUsesTheEpisodeListInMemory()
        {
            using (var h = ShowHarness(out var show))
            {
                var session = await h.StartAsync();
                await session.PlayAsync(new PlayRequest { MetaId = "tt100", Season = 1, Episode = 1, Mode = PlaybackMode.Binge }, None);
                var calls = h.Catalog.MetaCalls;
                h.Player.State = PlayerState.Playing;
                h.Player.PositionMs = 2_370_000;
                h.Player.DurationMs = 2_400_000;
                await h.PlayTicksAsync(3);
                await Wait.Until(() => h.Player.LastUrl?.Contains("1:2") == true, "second episode");
                Assert.Equal("tt100:1:2", session.GetStatus().Session.VideoId);
                Assert.Equal(calls, h.Catalog.MetaCalls);
            }
        }

        [Fact]
        public async Task TheBingeHandOverAsksAgainWhenTheListInMemoryHasNoNextEpisode()
        {
            using (var h = ShowHarness(out _, episodes: 2))
            {
                var session = await h.StartAsync();
                await session.PlayAsync(new PlayRequest { MetaId = "tt100", Season = 1, Episode = 2, Mode = PlaybackMode.Binge }, None);
                // S1:E3 came out while S1:E2 played.
                h.Catalog.Metas["tt100"] = FakeCatalog.Series("tt100", "Show", 1, 3);
                h.Player.State = PlayerState.Playing;
                h.Player.PositionMs = 2_370_000;
                h.Player.DurationMs = 2_400_000;
                await h.PlayTicksAsync(3);
                await Wait.Until(() => h.Player.LastUrl?.Contains("1:3") == true, "the new episode");
                Assert.Equal("tt100:1:3", session.GetStatus().Session.VideoId);
            }
        }
    }
}
