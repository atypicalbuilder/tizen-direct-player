using System;
using System.Linq;
using System.Threading.Tasks;
using Ru7100.Core;
using Ru7100.Core.Playback;
using Xunit;

namespace Ru7100.Tests.Playback
{
    public class ViewingHistoryTests
    {
        private static Harness Show(MemoryStore store = null)
        {
            var h = new Harness(store);
            h.Catalog.Metas["tt100"] = FakeCatalog.Series("tt100", "Show", 1, 4);
            h.Options.Race.InitialConcurrency = 1;
            return h;
        }

        private static PlayRequest Play(int episode = 1) => new PlayRequest { MetaId = "tt100", Season = 1, Episode = episode };

        [Fact]
        public async Task AudioRejectionSurvivesRestartAndStaysOutOfPreloadAndRace()
        {
            var bad = Harness.Torrent("dub");
            var good = Harness.Torrent("good");
            var store = new MemoryStore();
            using (var h = Show(store))
            {
                h.Resolver.Streams = _ => new[] { bad, good };
                h.Player.AudioFor = url => new[] { new TrackInfo { Index = 0, Language = url.EndsWith("dub") ? "rus" : "eng" } };
                var session = await h.StartAsync();
                Assert.Equal(PlayStatus.Playing, (await session.PlayAsync(Play(), default)).Status);
                Assert.Equal(2, h.Player.OpenCount);
                await session.Viewing.Flushed;
            }
            using (var h = Show(store))
            {
                h.Resolver.Streams = _ => new[] { bad, good };
                var session = await h.StartAsync();
                session.Preload(MediaType.Series, "tt100", "tt100:1:1");
                await session.PendingPreload;
                Assert.Equal("good", Assert.Single(h.Opener.Prefetches).Candidate.Name);
                await session.PlayAsync(Play(), default);
                Assert.Equal("good", Assert.Single(h.Opener.Calls).Candidate.Name);
                var manual = Play();
                manual.Source = bad;
                h.Player.AudioFor = _ => new[] { new TrackInfo { Index = 0, Language = "eng" } };
                Assert.Equal(PlayStatus.Playing, (await session.PlayAsync(manual, default)).Status);
                Assert.EndsWith("/dub", h.Player.LastUrl);
                Assert.Empty(session.Viewing.Mismatches("tt100:1:1", new[] { bad }, ViewingHistory.AudioKey(false, null)));
            }
        }

        [Fact]
        public async Task MismatchIsPerFileEpisodeAndLanguageAndExpiresAfterOneDay()
        {
            using var h = Show();
            var history = (await h.StartAsync()).Viewing;
            var file = Harness.Torrent("pack", fileIndex: 1);
            var files = new[] { file, Harness.Torrent("pack", fileIndex: 2) };
            history.AudioChecked("episode", file, "eng", true);
            Assert.Equal(file.Identity, Assert.Single(history.Mismatches("episode", files, "eng")));
            Assert.Empty(history.Mismatches("sibling", files, "eng"));
            Assert.Empty(history.Mismatches("episode", files, "jpn"));
            await h.Clock.AdvanceAsync(TimeSpan.FromHours(24));
            Assert.Empty(history.Mismatches("episode", files, "eng"));
        }

        [Fact]
        public async Task UnknownAudioDoesNotPenalizeAndLastResortStillOpens()
        {
            using var h = Show();
            var file = Harness.Torrent("pack");
            h.Resolver.Streams = _ => new[] { file };
            h.Player.AudioFor = _ => new[] { new TrackInfo { Language = "und" } };
            var session = await h.StartAsync();
            Assert.Equal(PlayStatus.Playing, (await session.PlayAsync(Play(), default)).Status);
            Assert.False(session.Viewing.HasMismatches);
            session.Viewing.AudioChecked("tt100:1:1", file, ViewingHistory.AudioKey(false, null), true);
            Assert.Equal(PlayStatus.Playing, (await session.PlayAsync(Play(), default)).Status);
            Assert.Equal(2, h.Player.OpenCount);
        }

        [Theory]
        [InlineData("1080p", 7, 2, "familiar")]
        [InlineData("720p", 7, 2, "top")]
        [InlineData("1080p", 5, 2, "top")]
        [InlineData("1080p", 7, 0, "top")]
        public async Task OnlyAHealthyTiePrefersTheReleaseThatPlayed(string quality, int language, int health, string expected)
        {
            using var h = Show();
            var previous = Harness.Torrent("previous");
            previous.Filename = "Show.S01E01.1080p.WEB-GROUP.mkv";
            var familiar = Harness.Torrent("familiar", language, health);
            familiar.Quality = quality;
            familiar.Filename = "Show.S01E02.WEB-Group.mkv";
            h.Resolver.Streams = id => id.EndsWith(":1") ? new[] { previous } : new[] { Harness.Torrent("top"), familiar };
            var session = await h.StartAsync();
            await session.PlayAsync(Play(), default);
            h.Player.DurationMs = 1800000;
            await h.PlayTicksAsync(5);
            Assert.Null(session.Viewing.OtherEpisodeGroup("tt100", "tt100:1:2"));
            await h.PlayTicksAsync(2);
            Assert.Equal("GROUP", session.Viewing.OtherEpisodeGroup("tt100", "tt100:1:2"));
            Assert.Null(session.Viewing.OtherEpisodeGroup("tt100", "tt100:1:1"));
            await session.StopAsync(default);
            session.Preload(MediaType.Series, "tt100", "tt100:1:2");
            await session.PendingPreload;
            Assert.Equal(expected, Assert.Single(h.Opener.Prefetches).Candidate.Name);
            await session.PlayAsync(Play(2), default);
            Assert.EndsWith("/" + expected, h.Player.LastUrl);
        }

        [Fact]
        public async Task FailedPlaybackKeepsHiddenTitleAndSuccessfulStartRestoresIt()
        {
            var store = new MemoryStore();
            using (var first = Show(store))
            {
                var history = (await first.StartAsync()).Viewing;
                history.Hide("tt100", true);
                await history.Flushed;
            }
            using var h = Show(store);
            h.Resolver.Streams = _ => Array.Empty<StreamCandidate>();
            var session = await h.StartAsync();
            await session.PlayAsync(Play(), default);
            Assert.True(session.Viewing.Hidden("tt100"));
            h.Resolver.Streams = _ => new[] { Harness.Torrent("ok") };
            await session.PlayAsync(Play(), default);
            Assert.False(session.Viewing.Hidden("tt100"));
            await session.Viewing.Flushed;
            var restored = new ViewingHistory(store, h.Clock);
            await restored.LoadAsync(default);
            Assert.False(restored.Hidden("tt100"));
        }
    }
}
