using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ru7100.Core;
using Ru7100.Core.Addons;
using Ru7100.Core.Ui;
using Xunit;

namespace Ru7100.Tests.Ui
{
    /// Continue watching keeps the shows the viewer is watching (Invincible kept disappearing from it), and Home shows
    /// each title once across Continue watching, New episodes and the discovery rows.
    public class ContinueWatchingTests
    {
        private const string Invincible = "tt6741278";
        private const string BreakingBad = "tt0903747";

        private sealed class RowsFeed : IRecommendationRowsFeed
        {
            public IReadOnlyList<RecommendationRowView> Rows = Array.Empty<RecommendationRowView>();
            public Task<IReadOnlyList<RecommendationRowView>> GetRowsAsync(CancellationToken token) => Task.FromResult(Rows);
            public Task<IReadOnlyList<RecommendationItem>> GetAsync(CancellationToken token) =>
                Task.FromResult<IReadOnlyList<RecommendationItem>>(Rows.SelectMany(r => r.Items).ToList());
        }

        private sealed class ListFeed : IRecommendationsFeed
        {
            public IReadOnlyList<RecommendationItem> Items = Array.Empty<RecommendationItem>();
            public Task<IReadOnlyList<RecommendationItem>> GetAsync(CancellationToken token) => Task.FromResult(Items);
        }

        /// Every service has one title, so the Services row shows.
        private sealed class OneTitleServices : IServiceCatalog
        {
            private static ServiceTitle T() => new ServiceTitle { Meta = new MetaSummary { Id = "tt0000101", Name = "Glass Harbor", Type = MediaType.Series, ReleaseInfo = "2024" }, Rating = "7.0" };

            public Task<ServicePage> GetTitlesAsync(StreamingService service, MediaType? type, string genre, int skip, int count, CancellationToken token) =>
                Task.FromResult(new ServicePage { Titles = new[] { T() }, Total = 1 });

            public Task<IReadOnlyList<ServiceTitle>> GetNewAsync(StreamingService service, DateTime today, int maxDays, int count, CancellationToken token) =>
                Task.FromResult<IReadOnlyList<ServiceTitle>>(new[] { T() });
        }

        /// Episodes 1-3 came out over a year ago; episode 4 came out `newestDaysAgo` days ago (negative: still to come).
        private static MetaDetail Show(string id, string name, DateTimeOffset now, int newestDaysAgo) => new MetaDetail
        {
            Summary = new MetaSummary { Id = id, Type = MediaType.Series, Name = name },
            Videos = Enumerable.Range(1, 4).Select(n => new VideoInfo
            {
                Id = id + ":1:" + n, Season = 1, Episode = n, Released = n < 4 ? now.AddDays(-400 + n) : now.AddDays(-newestDaysAgo)
            }).ToArray()
        };

        private static RecommendationItem Item(string id, string name, MediaType type = MediaType.Series) =>
            new RecommendationItem { Meta = new MetaSummary { Id = id, Type = type, Name = name }, Reason = "For you" };

        /// Breaking Bad stopped part-way three days ago.
        private static UiHarness Harness()
        {
            var h = new UiHarness();
            var now = h.Clock.UtcNow;
            h.Library.Entries[BreakingBad] = new LibraryEntry
            {
                Id = BreakingBad, Name = "Breaking Bad", Type = MediaType.Series, Modified = now.AddDays(-3),
                State = new LibraryState { VideoId = BreakingBad + ":1:2", TimeOffsetMs = 600_000, DurationMs = 2_800_000, LastWatched = now.AddDays(-3) }
            };
            return h;
        }

        /// Invincible's first three episodes watched; its library item says it was last touched `activeDaysAgo` days
        /// ago, and its lastWatched is the release date of episode 3 (Stremio's rule), over a year back.
        private static LibraryEntry CaughtUp(UiHarness h, string id, string name, double activeDaysAgo, int newestDaysAgo)
        {
            var now = h.Clock.UtcNow;
            h.Catalog.Metas[id] = Show(id, name, now, newestDaysAgo);
            foreach (var n in new[] { 1, 2, 3 }) h.Library.WatchedIds.Add(id + ":1:" + n);
            var entry = new LibraryEntry
            {
                Id = id, Name = name, Type = MediaType.Series, Modified = now.AddDays(-activeDaysAgo), Created = now.AddDays(-500),
                State = new LibraryState { VideoId = id + ":1:3", TimeOffsetMs = 0, TimesWatched = 3, LastWatched = now.AddDays(-397) }
            };
            h.Library.Entries[id] = entry;
            return entry;
        }

        private static string[] Ids(HomeViewModel home, string key) =>
            home.Rows.SingleOrDefault(r => r.Key == key)?.Items.Select(t => t.Id).ToArray() ?? Array.Empty<string>();

        private static List<string> Keys(HomeViewModel home) => home.Rows.Where(r => !r.IsMenu).Select(r => r.Key).ToList();

        // ---- order ----

        [Fact]
        public void TheShowPlayedLastLeadsContinueWatchingWhateverItsEpisodesReleaseDate()
        {
            var h = Harness();
            var now = h.Clock.UtcNow;
            // Played an hour ago, up next S1:E7; its lastWatched is the release date of S1:E6 (April 2021).
            h.Library.Entries[Invincible] = new LibraryEntry
            {
                Id = Invincible, Name = "Invincible", Type = MediaType.Series, Modified = now.AddHours(-1),
                State = new LibraryState { VideoId = Invincible + ":1:7", TimeOffsetMs = 1, LastWatched = new DateTimeOffset(2021, 4, 23, 0, 0, 0, TimeSpan.Zero) }
            };
            var home = new HomeViewModel();
            h.Shell.Start(home);
            Assert.Equal(new[] { Invincible, BreakingBad }, Ids(home, "continue"));
        }

        [Fact]
        public void LastActiveIsTheModifiedTimeUnlessLastWatchedIsLater()
        {
            var now = new DateTimeOffset(2026, 11, 18, 20, 0, 0, TimeSpan.Zero);
            var series = new LibraryEntry { Modified = now, State = new LibraryState { LastWatched = now.AddYears(-5) } };
            var movie = new LibraryEntry { Modified = now.AddDays(-1), State = new LibraryState { LastWatched = now } };
            Assert.Equal(now, HomeViewModel.LastActive(series));
            Assert.Equal(now, HomeViewModel.LastActive(movie));
            Assert.Equal(now.AddDays(-2), HomeViewModel.LastActive(new LibraryEntry { Modified = now.AddDays(-2) }));
        }

        [Fact]
        public void ADroppedShowWithANewEpisodeKeepsItsPlaceButCarriesTheLabel()
        {
            var h = Harness();
            var now = h.Clock.UtcNow;
            h.Catalog.Metas["tt1"] = Show("tt1", "Show", now, 1);   // E4 came out yesterday
            foreach (var n in new[] { 1, 2, 3 }) h.Library.WatchedIds.Add("tt1:1:" + n);
            h.Library.Entries["tt1"] = new LibraryEntry
            {
                Id = "tt1", Name = "Show", Type = MediaType.Series, Modified = now.AddDays(-200),
                State = new LibraryState { VideoId = "tt1:1:4", TimeOffsetMs = 1, LastWatched = now.AddDays(-397) }
            };
            var home = new HomeViewModel();
            h.Shell.Start(home);
            var row = home.Rows.Single(r => r.Key == "continue").Items;
            Assert.Equal(new[] { BreakingBad, "tt1" }, row.Select(t => t.Id).ToArray());
            Assert.Equal("New Episode", row[1].Badge);
        }

        [Fact]
        public void FollowingMeansTheFirstNewEpisodeCameOutWithinThirtyDaysAfterTheViewerWasLastThere()
        {
            var now = new DateTimeOffset(2026, 11, 18, 20, 0, 0, TimeSpan.Zero);
            var fresh = new HomeViewModel.FreshEpisodes
            {
                First = new VideoInfo { Id = "tt1:1:4", Season = 1, Episode = 4, Released = now.AddDays(-35) },
                Latest = new VideoInfo { Id = "tt1:1:8", Season = 1, Episode = 8, Released = now.AddDays(-7) },
                Count = 5
            };
            // Last watched 40 days ago, five days before the first of the new weekly episodes: still following.
            Assert.True(HomeViewModel.Following(new LibraryEntry { Modified = now.AddDays(-40) }, fresh));
            // Last there 70 days ago: E4 came out 35 days later.
            Assert.False(HomeViewModel.Following(new LibraryEntry { Modified = now.AddDays(-70) }, fresh));
            // Opened 5 days ago while E4 had been out for a month: left unwatched, not a new episode for this viewer.
            Assert.False(HomeViewModel.Following(new LibraryEntry { Modified = now.AddDays(-5) }, fresh));
            Assert.Equal(TimeSpan.FromDays(30), HomeViewModel.FollowingWindow);
        }

        // ---- what stays in Continue watching ----

        [Fact]
        public void AShowWatchedOnAnotherStremioAppWithoutAddingItIsInContinueWatchingButNotInTheLibrary()
        {
            var h = Harness();
            var now = h.Clock.UtcNow;
            // Stremio keeps it as removed + temp: watched, never added to the library.
            h.Library.Entries[Invincible] = new LibraryEntry
            {
                Id = Invincible, Name = "Invincible", Type = MediaType.Series, Modified = now.AddHours(-2), Removed = true, Temp = true,
                State = new LibraryState { VideoId = Invincible + ":2:3", TimeOffsetMs = 1_200_000, DurationMs = 2_700_000, LastWatched = now.AddYears(-2) }
            };
            // Removed from the library (not temp): gone from Continue watching too.
            h.Library.Entries["tt2"] = new LibraryEntry
            {
                Id = "tt2", Name = "Gone", Type = MediaType.Series, Modified = now, Removed = true,
                State = new LibraryState { VideoId = "tt2:1:1", TimeOffsetMs = 900_000, DurationMs = 2_700_000 }
            };
            var home = new HomeViewModel();
            h.Shell.Start(home);
            Assert.Equal(new[] { Invincible, BreakingBad }, Ids(home, "continue"));
            Assert.DoesNotContain(Invincible, Ids(home, "library"));
            Assert.False(home.InLibrary(Invincible));
            Assert.True(home.InLibrary(BreakingBad));
        }

        [Fact]
        public void ACaughtUpShowComesBackToContinueWatchingWhenItsNextEpisodeAirs()
        {
            var h = Harness();
            CaughtUp(h, Invincible, "Invincible", activeDaysAgo: 6, newestDaysAgo: 1);   // watched E3 last week; E4 out yesterday
            var home = new HomeViewModel();
            h.Shell.Start(home);
            var row = home.Rows.Single(r => r.Key == "continue").Items;
            Assert.Equal(new[] { Invincible, BreakingBad }, row.Select(t => t.Id).ToArray());   // up to E4's release
            var card = row[0];
            Assert.Equal("S1:E4  ·  Up next", card.Subtitle);
            Assert.Equal("New Episode", card.Badge);
            Assert.Equal(Invincible + ":1:4", card.VideoId);
            Assert.Equal(TileAction.Resume, card.Action);
            Assert.DoesNotContain(Invincible, Ids(home, "new"));   // shown once
            h.Press(RemoteKey.PlayPause);
            Assert.Equal(Invincible + ":1:4", h.Player.LastRequest.Video.Id);
            Assert.Equal(0, h.Player.LastRequest.ResumeMs);
        }

        [Fact]
        public void ACaughtUpShowDroppedLongAgoIsListedInNewEpisodesNotContinueWatching()
        {
            var h = Harness();
            CaughtUp(h, Invincible, "Invincible", activeDaysAgo: 200, newestDaysAgo: 1);
            var home = new HomeViewModel();
            h.Shell.Start(home);
            Assert.Equal(new[] { BreakingBad }, Ids(home, "continue"));
            Assert.Contains(Invincible, Ids(home, "new"));
        }

        [Fact]
        public void AnOldUnwatchedEpisodeDoesNotBringADroppedShowBack()
        {
            var h = Harness();
            // Touched five days ago; its unwatched E4 came out 300 days ago.
            CaughtUp(h, Invincible, "Invincible", activeDaysAgo: 5, newestDaysAgo: 300);
            var home = new HomeViewModel();
            h.Shell.Start(home);
            Assert.Equal(new[] { BreakingBad }, Ids(home, "continue"));
        }

        [Fact]
        public void ABacklogEpisodeIsUpNextWithoutANewBadge()
        {
            var h = Harness();
            var entry = CaughtUp(h, Invincible, "Invincible", activeDaysAgo: 1, newestDaysAgo: 300);
            entry.State.VideoId = Invincible + ":1:4";
            entry.State.TimeOffsetMs = 1;
            var home = new HomeViewModel();
            h.Shell.Start(home);
            var tile = home.Rows.Single(r => r.Key == "continue").Items.Single(t => t.Id == Invincible);
            Assert.Null(tile.Badge);
            Assert.Equal(entry.State.VideoId, tile.VideoId);
            Assert.DoesNotContain(Invincible, Ids(home, "new"));
        }

        [Theory]
        [InlineData(-10, -5)]
        [InlineData(-5, 2)]
        [InlineData(2, 9)]
        public void CachedBatchMustStartAfterActivityAndEndByNow(int firstDays, int lastDays)
        {
            var h = Harness();
            var now = h.Clock.UtcNow;
            var entry = CaughtUp(h, Invincible, "Invincible", activeDaysAgo: 6, newestDaysAgo: 1);
            var cached = new Dictionary<string, HomeViewModel.FreshEpisodes>
            {
                [Invincible] = new HomeViewModel.FreshEpisodes
                {
                    First = new VideoInfo { Season = 1, Episode = 4, Released = now.AddDays(firstDays) },
                    Latest = new VideoInfo { Season = 1, Episode = 5, Released = now.AddDays(lastDays) },
                    Count = 2
                }
            };
            Assert.Empty(HomeViewModel.FilterCachedFreshShows(cached, new[] { entry }, now));
        }

        [Fact]
        public void AFailedNewEpisodeCheckKeepsTheShowInContinueWatching()
        {
            var h = Harness();
            CaughtUp(h, Invincible, "Invincible", activeDaysAgo: 6, newestDaysAgo: 1);
            var home = new HomeViewModel();
            h.Shell.Start(home);
            Assert.Contains(Invincible, Ids(home, "continue"));
            h.Catalog.Metas.Remove(Invincible);   // Cinemeta fails on the next check
            home.Reload();
            var card = home.Rows.Single(r => r.Key == "continue").Items.Single(t => t.Id == Invincible);
            Assert.Equal("New Episode", card.Badge);
        }

        [Fact]
        public void AShowStartedAtTheBeginningOfAnEpisodeIsInContinueWatching()
        {
            var h = Harness();
            var now = h.Clock.UtcNow;
            // The library after a start at 0 and no save yet: Stremio's 1 ms "up next" offset on the new episode.
            h.Library.Entries[Invincible] = new LibraryEntry
            {
                Id = Invincible, Name = "Invincible", Type = MediaType.Series, Modified = now,
                State = new LibraryState { VideoId = Invincible + ":3:1", TimeOffsetMs = 1, LastWatched = now.AddYears(-2) }
            };
            var home = new HomeViewModel();
            h.Shell.Start(home);
            Assert.Equal(Invincible, Ids(home, "continue")[0]);
        }

        // ---- the new-episodes check ----

        [Fact]
        public void TheNewEpisodesCheckAsksAboutTheShowsWatchedMostRecentlyNotTheOnesReleasedMostRecently()
        {
            var h = new UiHarness();
            var now = h.Clock.UtcNow;
            var entries = new List<LibraryEntry>();
            // 30 shows whose last watched episodes came out recently, but which the viewer last opened two months ago.
            for (var i = 0; i < 30; i++)
                entries.Add(new LibraryEntry
                {
                    Id = "tt90000" + i.ToString("00"), Name = "Other " + i, Type = MediaType.Series, Modified = now.AddDays(-60),
                    State = new LibraryState { LastWatched = now.AddDays(-1).AddHours(-i) }
                });
            entries.Add(CaughtUp(h, Invincible, "Invincible", activeDaysAgo: 0.05, newestDaysAgo: 0));
            var checks = HomeViewModel.CheckShowsAsync(h.Catalog, h.Library, entries, now, CancellationToken.None).Result;
            Assert.True(checks.Count <= HomeViewModel.NewEpisodeSeriesLimit);
            var invincible = checks.Single(c => c.Entry.Id == Invincible);
            Assert.Equal(Invincible + ":1:4", invincible.Fresh.First.Id);
            Assert.All(checks.Where(c => c.Entry.Id != Invincible), c => Assert.True(c.Failed));   // no metadata for the others
        }

        [Fact]
        public void TheNewEpisodesCheckIncludesShowsWatchedWithoutBeingAddedButNotRemovedOnes()
        {
            var h = new UiHarness();
            var now = h.Clock.UtcNow;
            var temp = CaughtUp(h, Invincible, "Invincible", activeDaysAgo: 3, newestDaysAgo: 2);
            temp.Removed = true;
            temp.Temp = true;
            var removed = CaughtUp(h, "tt2", "Gone", activeDaysAgo: 3, newestDaysAgo: 2);
            removed.Removed = true;
            var checks = HomeViewModel.CheckShowsAsync(h.Catalog, h.Library, new[] { temp, removed }, now, CancellationToken.None).Result;
            Assert.Equal(new[] { Invincible }, checks.Select(c => c.Entry.Id).ToArray());
        }

        // ---- Home rows ----

        [Fact]
        public void LeadingDiscoveryRowsComeBeforeServicesAndTheRestAfterItInAStableOrder()
        {
            var h = Harness();
            h.Shell.Services.ServiceCatalog = new OneTitleServices();
            h.Shell.Services.Recommendations = new RowsFeed
            {
                Rows = new[]
                {
                    new RecommendationRowView { Id = "new-for-you", Title = "New for you", Items = new[] { Item("tt0001101", "Fresh One") } },
                    new RecommendationRowView { Id = "top-picks", Title = "Top picks for you", Items = new[] { Item("tt0001102", "Pick One") } },
                    new RecommendationRowView { Id = "anime", Title = "Anime for you", Items = new[] { Item("tt0001103", "Anime One") } },
                    new RecommendationRowView { Id = "because-tt0000701", Title = "Because you watched X", Items = new[] { Item("tt0001104", "Linked One") } },
                    new RecommendationRowView { Id = "genre-drama", Title = "Drama for you", Items = new[] { Item("tt0001105", "Drama One") } },
                }
            };
            var home = new HomeViewModel();
            h.Shell.Start(home);
            var keys = Keys(home);
            var expected = new[] { "continue", "foryou", "feed:top-picks", "services", "feed:anime", "feed:because-tt0000701", "feed:genre-drama" };
            Assert.Equal(expected, keys.Where(expected.Contains).ToArray());
            Assert.Equal("New for you", home.Rows.Single(r => r.Key == "foryou").Title);
            // Reloads (every return to Home, every new feed) keep the same order.
            home.Reload();
            home.Reload();
            Assert.Equal(keys, Keys(home));
        }

        [Fact]
        public void DiscoveryRowsLeaveOutShowsAlreadyInContinueWatchingOrNewEpisodes()
        {
            var h = Harness();                                                             // Breaking Bad in Continue watching
            CaughtUp(h, Invincible, "Invincible", activeDaysAgo: 200, newestDaysAgo: 1);  // in New episodes
            h.Shell.Services.Recommendations = new RowsFeed
            {
                Rows = new[]
                {
                    new RecommendationRowView { Id = "your-shows", Title = "Your shows: new and coming up", Items = new[]
                    {
                        Item(Invincible, "Invincible"), Item(BreakingBad, "Breaking Bad"), Item("tt0001105", "Returning")
                    } },
                    new RecommendationRowView { Id = "new-for-you", Title = "New for you", Items = new[] { Item(BreakingBad, "Breaking Bad"), Item("tt0001101", "Fresh One") } },
                }
            };
            var home = new HomeViewModel();
            h.Shell.Start(home);
            Assert.Contains(Invincible, Ids(home, "new"));
            Assert.Equal(new[] { "tt0001105" }, Ids(home, "foryou"));             // Your shows leads, without the doubles
            Assert.Equal(new[] { "tt0001101" }, Ids(home, "feed:new-for-you"));
        }

        [Fact]
        public void StartSomethingNewPrefersSeriesNotAlreadyAtTheFrontOfTheRowsAbove()
        {
            var h = Harness();
            var now = h.Clock.UtcNow;
            // Started on another Stremio app (temp): not "something new".
            h.Library.Entries["tt0001102"] = new LibraryEntry
            {
                Id = "tt0001102", Name = "Started", Type = MediaType.Series, Modified = now.AddDays(-90), Removed = true, Temp = true,
                State = new LibraryState { VideoId = "tt0001102:1:1", TimesWatched = 1 }
            };
            h.Shell.Services.Recommendations = new RowsFeed
            {
                Rows = new[]
                {
                    new RecommendationRowView { Id = "new-for-you", Title = "New for you", Items = new[] { Item("tt0001101", "Front One"), Item("tt0001102", "Started") } },
                    new RecommendationRowView { Id = "because-tt0000701", Title = "Because you watched X", Items = new[] { Item("tt0001103", "Later One") } },
                }
            };
            var home = new HomeViewModel();
            h.Shell.Start(home);
            Assert.Equal(new[] { "tt0001103", "tt0001101" }, Ids(home, "firsteps"));
        }

        [Fact]
        public void ShortEpisodesLeavesOutShowsInContinueWatching()
        {
            var h = Harness();
            var extras = new FakeExtras();
            extras.Items[BreakingBad] = new MetaExtras { Runtime = "25 min" };
            extras.Items["tt5753856"] = new MetaExtras { Runtime = "25 min" };
            h.Shell.Services.Extras = extras;
            h.Shell.Services.Recommendations = new ListFeed { Items = new[] { Item("tt5753856", "Dark") } };
            var home = new HomeViewModel();
            h.Shell.Start(home);
            Assert.Equal(new[] { "tt5753856" }, Ids(home, "short"));
        }

        [Fact]
        public void FinishedEpisodeMissingFromCatalogDoesNotReplaySeasonOneEpisodeTwo()
        {
            var h = Harness();
            var now = h.Clock.UtcNow;
            h.Library.Entries.Clear();
            // Cinemeta only lists S1E1 and S1E2; viewer finished S1E3 (kept at >= 90 %).
            h.Catalog.Metas[Invincible] = new MetaDetail
            {
                Summary = new MetaSummary { Id = Invincible, Type = MediaType.Series, Name = "Invincible" },
                Videos = new[]
                {
                    new VideoInfo { Id = Invincible + ":1:1", Season = 1, Episode = 1, Released = now.AddDays(-21) },
                    new VideoInfo { Id = Invincible + ":1:2", Season = 1, Episode = 2, Released = now.AddDays(-14) },
                }
            };
            h.Library.Entries[Invincible] = new LibraryEntry
            {
                Id = Invincible, Name = "Invincible", Type = MediaType.Series, Modified = now.AddHours(-1),
                State = new LibraryState { VideoId = Invincible + ":1:3", TimeOffsetMs = 2000000, DurationMs = 2200000 }
            };
            var home = new HomeViewModel();
            h.Shell.Start(home);
            h.Press(RemoteKey.Select);
            // No episode after S1E3 is known: open Details instead of falling back to S1E1 -> S1E2.
            Assert.Equal(ScreenKind.Details, h.Shell.Current.Kind);
        }
    }
}
