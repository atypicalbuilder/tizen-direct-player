using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ru7100.Core;
using Ru7100.Core.Account;
using Ru7100.Core.Api;
using Ru7100.Core.Playback;
using Ru7100.Core.Ui;
using Xunit;

namespace Ru7100.Tests.Playback
{
    /// An episode the catalog dates in the future counts as out once the source add-ons have it (Cinemeta dated
    /// Overgeared S1E10 a week late while 31 sources had it). EarlyReleases is process-wide, so these run on their own.
    [Collection(EarlyReleasesCollection.Name)]
    public class EarlyReleasesTests
    {
        private static readonly DateTimeOffset Now = new DateTimeOffset(2026, 11, 29, 20, 0, 0, TimeSpan.Zero);

        private static MetaDetail Show() => new MetaDetail
        {
            Summary = new MetaSummary { Id = "tt9900001", Type = MediaType.Series, Name = "Weekly Show" },
            Videos = Enumerable.Range(1, 12).Select(e => new VideoInfo
            {
                Id = "tt9900001:1:" + e, Season = 1, Episode = e, Title = "Episode " + e,
                Released = new DateTimeOffset(2026, 10, 2, 14, 30, 0, TimeSpan.Zero).AddDays(7 * (e - 1)),
            }).ToList(),
        };

        /// Answers with one source for the episodes in `have`, none for the rest; counts the questions.
        private sealed class Sources : ISourceResolver
        {
            private readonly HashSet<string> have;
            public readonly List<string> Asked = new List<string>();
            public Sources(params string[] have) { this.have = new HashSet<string>(have); }

            public Task<IReadOnlyList<StreamCandidate>> GetRankedAsync(MediaType type, string videoId, SourceOptions options, CancellationToken token)
            {
                lock (Asked) Asked.Add(videoId);
                IReadOnlyList<StreamCandidate> list = have.Contains(videoId)
                    ? new[] { new StreamCandidate { InfoHash = "abc", FileIndex = 0 } }
                    : Array.Empty<StreamCandidate>();
                return Task.FromResult(list);
            }

            public Task<IReadOnlyList<SubtitleCandidate>> GetSubtitlesAsync(MediaType type, string videoId, StreamCandidate source, CancellationToken token) =>
                Task.FromResult<IReadOnlyList<SubtitleCandidate>>(Array.Empty<SubtitleCandidate>());
        }

        [Fact]
        public async Task An_episode_dated_next_week_that_the_addons_have_counts_as_out()
        {
            try
            {
                var show = Show();
                var e10 = show.Videos.Single(v => v.Episode == 10);   // dated 4 Dec, five days after Now
                Assert.False(UiFormat.IsReleased(e10, Now));
                var sources = new Sources("tt9900001:1:10");
                Assert.True(await EarlyReleases.CheckAsync(sources, show, Now, CancellationToken.None));
                Assert.True(UiFormat.IsReleased(e10, Now));
                Assert.Equal("tt9900001:1:10", PlayResolver.NextReleasedVideoAfter(show, show.Videos.Single(v => v.Episode == 9), Now).Id);
                Assert.Equal(new[] { "tt9900001:1:10", "tt9900001:1:11" }, sources.Asked);   // E11 has none: stop there
                Assert.False(UiFormat.IsReleased(show.Videos.Single(v => v.Episode == 11), Now));
            }
            finally { EarlyReleases.Clear(); }
        }

        [Fact]
        public async Task Only_the_next_two_weeks_are_asked_about_and_not_again_for_half_an_hour()
        {
            try
            {
                var show = Show();
                Assert.Equal(new[] { 10, 11 }, EarlyReleases.Candidates(show, Now).Select(v => v.Episode));   // E12 is 19 days away
                var sources = new Sources();
                Assert.False(await EarlyReleases.CheckAsync(sources, show, Now, CancellationToken.None));
                Assert.Single(sources.Asked);   // E10 has nothing, so E11 can't be out either
                Assert.DoesNotContain(EarlyReleases.Candidates(show, Now.AddMinutes(10)), v => v.Episode == 10);
                Assert.Contains(EarlyReleases.Candidates(show, Now.AddMinutes(31)), v => v.Episode == 10);
            }
            finally { EarlyReleases.Clear(); }
        }

        [Fact]
        public async Task A_picked_episode_is_asked_about_on_its_own()
        {
            try
            {
                var show = Show();
                var e11 = show.Videos.Single(v => v.Episode == 11);
                Assert.False(await EarlyReleases.CheckOneAsync(new Sources(), show, e11, Now, CancellationToken.None));
                Assert.True(await EarlyReleases.CheckOneAsync(new Sources("tt9900001:1:11"), show, e11, Now, CancellationToken.None));
                Assert.True(EarlyReleases.IsOut(e11.Id));
                // Already out by date: no question at all.
                var asked = new Sources();
                Assert.True(await EarlyReleases.CheckOneAsync(asked, show, show.Videos[0], Now, CancellationToken.None));
                Assert.Empty(asked.Asked);
            }
            finally { EarlyReleases.Clear(); }
        }

        [Fact]
        public async Task Movies_and_add_on_errors_change_nothing()
        {
            try
            {
                var movie = new MetaDetail { Summary = new MetaSummary { Id = "tt9900002", Type = MediaType.Movie }, Videos = new List<VideoInfo>() };
                Assert.Empty(EarlyReleases.Candidates(movie, Now));
                Assert.False(await EarlyReleases.CheckAsync(new Throwing(), Show(), Now, CancellationToken.None));
                Assert.False(EarlyReleases.CheckAsync(null, Show(), Now, CancellationToken.None).Result);
            }
            finally { EarlyReleases.Clear(); }
        }

        private sealed class Throwing : ISourceResolver
        {
            public Task<IReadOnlyList<StreamCandidate>> GetRankedAsync(MediaType type, string videoId, SourceOptions options, CancellationToken token) =>
                throw new InvalidOperationException("add-on down");
            public Task<IReadOnlyList<SubtitleCandidate>> GetSubtitlesAsync(MediaType type, string videoId, StreamCandidate source, CancellationToken token) =>
                throw new InvalidOperationException("add-on down");
        }

        private sealed class SingleCatalog : ICatalog
        {
            private readonly MetaDetail meta;
            public SingleCatalog(MetaDetail meta) { this.meta = meta; }
            public Task<IReadOnlyList<MetaSummary>> SearchAsync(string query, MediaType? type, int limit, CancellationToken token) =>
                Task.FromResult<IReadOnlyList<MetaSummary>>(Array.Empty<MetaSummary>());
            public Task<IReadOnlyList<MetaSummary>> GetCatalogAsync(string addonId, string catalogId, MediaType type, int skip, CancellationToken token) =>
                Task.FromResult<IReadOnlyList<MetaSummary>>(Array.Empty<MetaSummary>());
            public Task<MetaDetail> GetMetaAsync(MediaType type, string id, CancellationToken token) =>
                Task.FromResult(meta);
        }

        private sealed class SingleLibrary : ILibrary
        {
            private readonly LibraryEntry entry;
            private readonly HashSet<string> watched;
            public SingleLibrary(LibraryEntry entry, params string[] watchedIds)
            {
                this.entry = entry;
                watched = new HashSet<string>(watchedIds, StringComparer.Ordinal);
            }
            public Task<IReadOnlyList<LibraryEntry>> GetAllAsync(CancellationToken token) =>
                Task.FromResult<IReadOnlyList<LibraryEntry>>(new[] { entry });
            public Task<LibraryEntry> GetAsync(string id, CancellationToken token) => Task.FromResult(entry);
            public Task AddAsync(MetaDetail meta, CancellationToken token) => Task.CompletedTask;
            public Task RemoveAsync(string id, CancellationToken token) => Task.CompletedTask;
            public Task SetNotificationsAsync(string id, bool enabled, CancellationToken token) => Task.CompletedTask;
            public Task MarkWatchedAsync(MetaDetail meta, string videoId, bool watchedFlag, CancellationToken token) => Task.CompletedTask;
            public bool IsWatched(LibraryEntry e, MetaDetail meta, string videoId) => watched.Contains(videoId);
            public VideoInfo NextVideo(LibraryEntry e, MetaDetail meta) => null;
        }

        [Fact]
        public async Task Home_and_library_new_episodes_pick_up_early_releases_and_update_library_rules()
        {
            try
            {
                var show = Show();
                var e9Date = show.Videos.Single(v => v.Episode == 9).Released.Value;
                var entry = new LibraryEntry
                {
                    Id = show.Summary.Id, Type = MediaType.Series, Name = show.Summary.Name,
                    Created = e9Date.AddDays(-30), Modified = Now.AddDays(-1),
                    State = new LibraryState { LastWatched = e9Date, VideoId = "tt9900001:1:9" },
                };
                var catalog = new SingleCatalog(show);
                var library = new SingleLibrary(entry, Enumerable.Range(1, 9).Select(i => "tt9900001:1:" + i).ToArray());

                // Without sources having E10 yet, Home reports E10 as Upcoming (dated 5 days ahead).
                var emptySources = new Sources();
                var upcomingOnly = await HomeViewModel.CheckShowsAsync(catalog, library, new[] { entry }, Now, CancellationToken.None, emptySources);
                var row0 = Assert.Single(upcomingOnly);
                Assert.Null(row0.Fresh);
                Assert.Equal("tt9900001:1:10", row0.Upcoming.Id);

                // Reset throttle window as if 30+ minutes elapsed and E10 now has streams on source add-ons.
                EarlyReleases.Clear();
                var liveSources = new Sources("tt9900001:1:10");
                var checks = await HomeViewModel.CheckShowsAsync(catalog, library, new[] { entry }, Now, CancellationToken.None, liveSources);
                var row1 = Assert.Single(checks);
                Assert.NotNull(row1.Fresh);
                Assert.Equal("tt9900001:1:10", row1.Fresh.First.Id);
                Assert.Equal(1, row1.Fresh.Count);
                Assert.Null(row1.Upcoming);

                // LibraryRules.ReleasedVideos now includes E10 too.
                Assert.Contains(LibraryRules.ReleasedVideos(show, Now), v => v.Id == "tt9900001:1:10");

                // LibraryCommands.NewEpisodesAsync also finds E10 even starting from a clean EarlyReleases cache.
                EarlyReleases.Clear();
                var apiSources = new Sources("tt9900001:1:10");
                var commands = new LibraryCommands(catalog, library, apiSources, null, () => Now);
                var apiResult = await commands.NewEpisodesAsync(null, sinceLastCheck: false, acknowledge: false, CancellationToken.None);
                var ep = Assert.Single(apiResult.Episodes);
                Assert.Equal("tt9900001:1:10", ep.Video.Id);
                Assert.True(EarlyReleases.IsOut("tt9900001:1:10"));
                Assert.DoesNotContain("tt9900001:1:12", apiSources.Asked);
            }
            finally { EarlyReleases.Clear(); }
        }
    }

    [CollectionDefinition(Name, DisableParallelization = true)]
    public sealed class EarlyReleasesCollection
    {
        public const string Name = "Early releases (process-wide)";
    }
}
