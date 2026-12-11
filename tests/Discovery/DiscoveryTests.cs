using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Ru7100.Core;
using Ru7100.Core.Api;
using Ru7100.Core.Discovery;
using Ru7100.Core.Ui;
using Ru7100.Tests.Ui;
using Xunit;
using UiRecommendationItem = Ru7100.Core.Ui.RecommendationItem;

namespace Ru7100.Tests.Discovery
{
    public class DiscoveryTests
    {
        private static readonly DateTimeOffset Now = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);

        private static FeedbackEvent Ev(long seq, string id, string kind, int daysAgo, string video = null, long? pos = null, long? dur = null) =>
            new FeedbackEvent { Sequence = seq, ImdbId = id, Kind = kind, VideoId = video, At = Now.AddDays(-daysAgo), PositionMs = pos, DurationMs = dur };

        private static TitleFacts Facts(string id, string name, string type, int year, double? rating, string[] genres,
            string[] directors = null, string[] cast = null, string country = "United States", double watchers = 5000, DateTime? released = null, double? tmdb = 20) => new TitleFacts
        {
            Id = id, Name = name, Type = type, Year = year, Rating = rating, Genres = genres,
            Directors = directors ?? Array.Empty<string>(), Cast = cast ?? Array.Empty<string>(),
            Countries = new[] { country }, TraktWatchers = watchers, TmdbPopularity = tmdb, Released = released ?? new DateTime(year, 3, 1),
        };

        // ---- profile ----

        [Fact]
        public void ProfileWeighsCompletionsThumbsAndAbandons()
        {
            var events = new[]
            {
                Ev(1, "tt0000101", FeedbackKinds.PlayStarted, 10),
                Ev(2, "tt0000101", FeedbackKinds.Completed, 9),
                Ev(3, "tt0000102", FeedbackKinds.PlayStarted, 5),
                Ev(4, "tt0000102", FeedbackKinds.Abandoned, 5, pos: 300_000, dur: 6_000_000),
                Ev(5, "tt0000103", FeedbackKinds.ThumbsDown, 2),
                Ev(6, "tt0000104", FeedbackKinds.NotInterested, 3),
                Ev(7, "tt0000104", FeedbackKinds.ThumbsUp, 1),
            };
            var profile = new ProfileBuilder(new DiscoverySettings(), Now).AddFeedback(events).Finish();
            Assert.True(profile.Get("tt0000101").Weight > 2.0 * 0.9);          // completed movie, decayed a little
            Assert.True(profile.Get("tt0000101").Watched);
            Assert.True(profile.Get("tt0000102").Weight < 0);                   // abandoned early
            Assert.Equal("watched", profile.Exclusion("tt0000102"));            // abandoned movies are never offered again
            Assert.Equal("disliked", profile.Exclusion("tt0000103"));
            Assert.Null(profile.Exclusion("tt0000104"));                         // a later thumbs up clears "not interested"
        }

        [Fact]
        public void NetflixSeedFadesAsInAppActivityGrows()
        {
            var seed = new[]
            {
                new NetflixSeedTitle { Id = "tt0000201", Type = "series", Name = "Seed Show", Watched = true, LastAt = Now.AddDays(-1),
                    Signals = { new TasteSignal { Kind = "netflix_series_watched", Weight = 4, At = Now.AddDays(-1), Family = "netflix" } } },
            };
            var alone = new ProfileBuilder(new DiscoverySettings(), Now).AddNetflixSeed(seed).Finish();
            var events = Enumerable.Range(0, 30).Select(i => Ev(i + 1, "tt00003" + i.ToString("00"), FeedbackKinds.Completed, 1)).ToList();
            var withApp = new ProfileBuilder(new DiscoverySettings(), Now).AddNetflixSeed(seed).AddFeedback(events).Finish();
            Assert.Equal(1.0, alone.NetflixFactor, 3);
            Assert.Equal(0.5, withApp.NetflixFactor, 3);                        // 30 of 60 in-app titles
            Assert.True(withApp.Get("tt0000201").Weight < alone.Get("tt0000201").Weight);
        }

        [Theory]
        [InlineData("The Iron Tide 2", "iron tide")]
        [InlineData("Iron Tide: Rising", "iron tide")]
        [InlineData("Night Harbor Part II", "night harbor")]
        public void FranchiseKeysDropSequelsAndSubtitles(string name, string key) =>
            Assert.Equal(key, TitleKeys.FranchiseKey(name));

        [Fact]
        public void AffinityFollowsGenresAndPeopleTheViewerLikes()
        {
            var profile = new ProfileBuilder(new DiscoverySettings(), Now)
                .AddFeedback(new[] { Ev(1, "tt0000401", FeedbackKinds.ThumbsUp, 1), Ev(2, "tt0000402", FeedbackKinds.ThumbsDown, 1) })
                .Finish();
            var meta = new Dictionary<string, TitleFacts>
            {
                ["tt0000401"] = Facts("tt0000401", "Liked", "movie", 2024, 7.5, new[] { "Crime", "Thriller" }, new[] { "Dir A" }),
                ["tt0000402"] = Facts("tt0000402", "Disliked", "movie", 2024, 6.5, new[] { "Romance" }),
            };
            profile.ComputeAffinities(id => meta.TryGetValue(id, out var f) ? f : null);
            var crime = profile.Affinity(Facts("tt0000403", "Crime Pick", "movie", 2025, 7, new[] { "Crime" }, new[] { "Dir A" }));
            var romance = profile.Affinity(Facts("tt0000404", "Romance Pick", "movie", 2025, 7, new[] { "Romance" }));
            Assert.True(crime.Score > 0);
            Assert.True(romance.Score < 0);
            Assert.True(crime.Score - romance.Score > 0.5);
            Assert.Contains(crime.Notes, n => n.Role == "director" && n.Feature == "Dir A");
        }

        // ---- filters ----

        [Fact]
        public void FiltersDropWatchedLowRatedBlockedAndUnreleased()
        {
            var profile = new ProfileBuilder(new DiscoverySettings(), Now)
                .AddFeedback(new[] { Ev(1, "tt0000501", FeedbackKinds.Completed, 3) }).Finish();
            profile.ComputeAffinities(_ => null);
            var ranker = new Ranker(profile, new DiscoverySettings(), Now);
            string Why(TitleFacts f) => ranker.Filter(new Candidate(f));
            Assert.Equal("watched", Why(Facts("tt0000501", "Seen", "movie", 2025, 8, new[] { "Drama" })));
            Assert.Equal("low_rating", Why(Facts("tt0000502", "Weak", "movie", 2024, 5.1, new[] { "Drama" })));
            Assert.Equal("blocked_genre", Why(Facts("tt0000503", "Talk", "series", 2026, 7, new[] { "Talk-Show" })));
            Assert.Equal("unreleased", Why(Facts("tt0000504", "Soon", "movie", 2026, 7, new[] { "Drama" }, released: new DateTime(2026, 12, 20))));
            Assert.Equal("release_window", Why(Facts("tt0000505", "Old", "movie", 1995, 8.5, new[] { "Drama" })));   // older than the acclaimed window
            Assert.Equal("release_window", Why(Facts("tt0000510", "Old And Fine", "movie", 2008, 7.0, new[] { "Drama" })));
            Assert.Null(Why(Facts("tt0000511", "Acclaimed", "movie", 2008, 8.3, new[] { "Drama" })));          // acclaimed titles may be older
            Assert.Equal("few_viewers", Why(Facts("tt0000506", "Obscure", "movie", 2024, 7.2, new[] { "Drama" }, watchers: 3, tmdb: null)));
            Assert.Null(Why(Facts("tt0000507", "Good", "movie", 2025, 7.4, new[] { "Drama" })));
            // A show with a few seasons and a new one counts as recent; a long-running one does not.
            var fresh = Facts("tt0000508", "Third Season", "series", 2016, 8.2, new[] { "Drama" });
            fresh.LatestSeasonStart = new DateTime(2026, 10, 1); fresh.LatestSeason = 3;
            Assert.Null(Why(fresh));
            var procedural = Facts("tt0000509", "Season Thirty", "series", 1999, 7.9, new[] { "Crime" });
            procedural.LatestSeasonStart = new DateTime(2026, 9, 20); procedural.LatestSeason = 30;
            Assert.Equal("release_window", Why(procedural));
        }

        // ---- Cinemeta parsing ----

        [Fact]
        public void ParsesCinemetaEntriesIncludingPeopleAndPopularity()
        {
            var json = JObject.Parse(@"{""id"":""tt0000601"",""type"":""series"",""name"":""Glass Valley"",""imdbRating"":""8.1"",
                ""year"":""2024–"",""released"":""2024-02-01T00:00:00.000Z"",""country"":""United Kingdom, Ireland"",
                ""genres"":[""Drama"",""Mystery""],""director"":[],""writer"":[""W One""],""cast"":[""C One"",""C Two""],
                ""runtime"":""52 min"",""status"":""Continuing"",""popularities"":{""moviedb"":31.5,""trakt"":812},
                ""videos"":[{""season"":1,""episode"":1,""released"":""2024-02-01T00:00:00.000Z""},
                            {""season"":2,""episode"":1,""released"":""2026-10-05T00:00:00.000Z""},
                            {""season"":3,""episode"":1,""released"":""2027-10-05T00:00:00.000Z""}]}");
            var f = CinemetaFacts.Parse(json);
            Assert.Equal("Glass Valley", f.Name);
            Assert.Equal(8.1, f.Rating);
            Assert.Equal(2024, f.Year);
            Assert.Equal(new[] { "United Kingdom", "Ireland" }, f.Countries);
            Assert.Equal(new[] { "W One" }, f.Writers);
            Assert.Equal(52, f.RuntimeMinutes);
            Assert.Equal(812, f.TraktWatchers);
            Assert.Equal(new DateTime(2026, 10, 5), f.LatestSeasonStart);       // season 3 has not started
            Assert.Equal(2, f.LatestSeason);
            Assert.Null(CinemetaFacts.Parse(JObject.Parse(@"{""id"":""kitsu:1"",""type"":""series"",""name"":""X""}")));
        }

        // ---- engine ----

        private sealed class FakeDiscoveryCatalog : IDiscoveryCatalog
        {
            public readonly Dictionary<string, List<TitleFacts>> Catalogs = new Dictionary<string, List<TitleFacts>>();
            public readonly Dictionary<string, TitleFacts> Meta = new Dictionary<string, TitleFacts>();
            public int MetaCalls;
            public Task<IReadOnlyList<TitleFacts>> GetCatalogAsync(string type, string catalogId, string genre, int skip, CancellationToken token)
            {
                var key = type + "/" + catalogId + (genre != null ? "/" + genre : "");
                IReadOnlyList<TitleFacts> list = skip == 0 && Catalogs.TryGetValue(key, out var l) ? l : new List<TitleFacts>();
                return Task.FromResult(list);
            }
            public Action<string> OnFacts;
            public Task<TitleFacts> GetFactsAsync(string type, string id, CancellationToken token)
            {
                MetaCalls++;
                OnFacts?.Invoke(id);
                return Task.FromResult(Meta.TryGetValue(id, out var f) && f.Type == type ? f : null);
            }
        }

        private static (DiscoveryEngine Engine, MemoryStore Store, KeyValueRecommendationsStore Recs, FakeDiscoveryCatalog Catalog) Engine(
            IReadOnlyList<FeedbackEvent> events, Func<TitleFacts, bool?> playable)
        {
            var store = new MemoryStore();
            var recs = new KeyValueRecommendationsStore(store, () => Now);
            var catalog = new FakeDiscoveryCatalog();
            catalog.Meta["tt0000701"] = Facts("tt0000701", "Liked Crime Show", "series", 2023, 8.4, new[] { "Crime", "Drama" }, cast: new[] { "Star One" });
            catalog.Meta["tt0000702"] = Facts("tt0000702", "Liked Sci-Fi Film", "movie", 2022, 7.9, new[] { "Sci-Fi", "Thriller" }, new[] { "Dir Two" });
            var crime = Enumerable.Range(0, 12).Select(i => Facts("tt00008" + i.ToString("00"), "Crime" + (char)('A' + i), "series", 2025, 7.0 + i * 0.1, new[] { "Crime", "Drama" },
                cast: i == 0 ? new[] { "Star One" } : null, released: new DateTime(2025, 1, 1).AddDays(i * 10))).ToList();
            var scifi = Enumerable.Range(0, 12).Select(i => Facts("tt00009" + i.ToString("00"), "SciFi" + (char)('A' + i), "movie", 2024, 7.0 + i * 0.1, new[] { "Sci-Fi", "Thriller" },
                i < 2 ? new[] { "Dir Two" } : null)).ToList();
            var other = Enumerable.Range(0, 10).Select(i => Facts("tt00010" + i.ToString("00"), "Romcom" + (char)('A' + i), "movie", 2025, 6.8, new[] { "Romance", "Comedy" })).ToList();
            catalog.Catalogs["series/top"] = crime;
            catalog.Catalogs["movie/top"] = scifi.Concat(other).ToList();
            var inputs = new DiscoveryInputs
            {
                Feedback = _ => Task.FromResult(events),
                Playable = (f, video, token) => Task.FromResult(playable(f)),
            };
            return (new DiscoveryEngine(catalog, store, recs, inputs, () => Now), store, recs, catalog);
        }

        [Fact]
        public async Task EngineBuildsRowsFromTasteAndOnlyShowsPlayableTitles()
        {
            var events = new[]
            {
                Ev(1, "tt0000701", FeedbackKinds.Completed, 20, "tt0000701:1:1"),
                Ev(2, "tt0000701", FeedbackKinds.Completed, 19, "tt0000701:1:2"),
                Ev(3, "tt0000701", FeedbackKinds.ThumbsUp, 18),
                Ev(4, "tt0000702", FeedbackKinds.Completed, 30),
                Ev(5, "tt0000702", FeedbackKinds.ThumbsUp, 30),
            };
            var rig = Engine(events, f => f.Id != "tt0000811");   // one crime show has no acceptable stream
            var (rows, report) = await rig.Engine.RefreshAsync(CancellationToken.None);

            Assert.NotEmpty(rows);
            var all = rows.SelectMany(r => r.Items).ToList();
            Assert.DoesNotContain(all, i => i.Id == "tt0000811");
            Assert.DoesNotContain(all, i => i.Id == "tt0000701" || i.Id == "tt0000702");   // watched
            Assert.Equal(all.Count, all.Select(i => i.Id).Distinct().Count());               // one row per title
            Assert.All(all, i => Assert.False(string.IsNullOrEmpty(i.Reason)));
            Assert.True(rows.Any(r => r.Id == "because-tt0000701" && r.Title == "Because you watched Liked Crime Show"),
                string.Join(" | ", rows.Select(r => r.Id + ": " + string.Join(",", r.Items.Select(i => i.Name)))) + " seeds=" + string.Join(",", report.Seeds)
                + " filtered=" + string.Join(",", report.Filtered.Select(p => p.Key + "=" + p.Value)));
            Assert.Contains("Crime", report.TopGenres);
            Assert.True(report.Playability["unplayable"] >= 1);

            var snapshot = await rig.Recs.GetAsync(CancellationToken.None);
            Assert.Equal(DiscoveryEngine.SnapshotSource, snapshot.Source);
            Assert.Equal(rows.Select(r => r.Id), snapshot.Rows.Select(r => r.Id));
            Assert.Contains(DiscoveryKeys.Report, rig.Store.Values.Keys);

            // Facts and verdicts are cached: a second run makes no new meta lookups.
            var calls = rig.Catalog.MetaCalls;
            await rig.Engine.RefreshAsync(CancellationToken.None);
            Assert.Equal(calls, rig.Catalog.MetaCalls);
        }

        [Fact]
        public async Task EngineRemembersWhatItShowedAndASameDayRerunChangesNothing()
        {
            var events = new[]
            {
                Ev(1, "tt0000701", FeedbackKinds.Completed, 20, "tt0000701:1:1"),
                Ev(2, "tt0000701", FeedbackKinds.ThumbsUp, 18),
                Ev(3, "tt0000702", FeedbackKinds.Completed, 30),
                Ev(4, "tt0000702", FeedbackKinds.ThumbsUp, 30),
            };
            var rig = Engine(events, _ => true);
            var (rows, report) = await rig.Engine.RefreshAsync(CancellationToken.None);
            var history = await ImpressionHistory.LoadAsync(rig.Store, new DiscoverySettings(), CancellationToken.None);
            var shown = rows.SelectMany(r => r.Items.Take(new DiscoverySettings().ImpressionVisibleItems)).Select(i => i.Id).ToList();
            Assert.NotEmpty(shown);
            Assert.All(shown, id => Assert.Equal(1, history.Get(id).ShowCount));
            Assert.Contains("tt0000701", report.RowSeeds);
            Assert.Equal(Now, history.SeedLastUsed("tt0000701"));
            Assert.Equal(0, report.Fatigued);

            // A second refresh the same day neither tires titles nor rotates rows.
            var (again, _) = await rig.Engine.RefreshAsync(CancellationToken.None);
            Assert.Equal(rows.Select(r => r.Id + ":" + string.Join(",", r.Items.Select(i => i.Id))), again.Select(r => r.Id + ":" + string.Join(",", r.Items.Select(i => i.Id))));
            history = await ImpressionHistory.LoadAsync(rig.Store, new DiscoverySettings(), CancellationToken.None);
            Assert.All(shown, id => Assert.Equal(1, history.Get(id).ShowCount));
        }

        /// Starts a playback (busy) just before asking for facts, the way a viewer pressing Play mid-refresh would.
        private sealed class PlayPressedSource : IDiscoverySource
        {
            public volatile bool Busy;
            public string Name => "probe";
            public async Task CollectAsync(DiscoveryContext ctx, CancellationToken token)
            {
                Busy = true;
                _ = Task.Run(async () => { await Task.Delay(200); Busy = false; });
                await ctx.FactsAsync(TitleTypes.Series, "tt0000999", token);
            }
        }

        [Fact]
        public async Task SourcesWaitWhilePlaybackStarts()
        {
            var rig = Engine(new[] { Ev(1, "tt0000701", FeedbackKinds.ThumbsUp, 1) }, _ => true);
            var probe = new PlayPressedSource();
            rig.Engine.Sources.Add(probe);
            rig.Engine.Busy = () => probe.Busy;
            rig.Engine.BusyPoll = TimeSpan.FromMilliseconds(10);
            bool? busyAtLookup = null;
            rig.Catalog.OnFacts = id => { if (id == "tt0000999") busyAtLookup = probe.Busy; };
            await rig.Engine.RefreshAsync(CancellationToken.None);
            Assert.False(busyAtLookup);   // asked only once the start was over
        }

        [Fact]
        public async Task UnknownPlayabilityStillShowsTheTitle()
        {
            var events = new[] { Ev(1, "tt0000701", FeedbackKinds.ThumbsUp, 1) };
            var rig = Engine(events, _ => null);
            var (rows, report) = await rig.Engine.RefreshAsync(CancellationToken.None);
            Assert.NotEmpty(rows.SelectMany(r => r.Items));
            Assert.False(rig.Store.Values.ContainsKey(DiscoveryKeys.Playability) && rig.Store.Values[DiscoveryKeys.Playability].Contains("tt00008"));
            Assert.True(report.Playability["unknown"] > 0);
        }

        // ---- refresher ----

        [Fact]
        public void WatchingAnOldEpisodeRecentlyStillCountsAsRecentInterest()
        {
            var old = Now.AddYears(-5);
            var profile = new ProfileBuilder(new DiscoverySettings(), Now).AddLibrary(new[]
            {
                new LibraryFact { Id = "tt0000701", Type = "series", LastWatched = old, Modified = Now, TimesWatched = 1 },
                new LibraryFact { Id = "tt0000702", Type = "series", LastWatched = old, Modified = old, TimesWatched = 1 }
            }).Finish();
            Assert.Equal(Now, profile.Get("tt0000701").LastAt);
            Assert.True(profile.Get("tt0000701").Weight > profile.Get("tt0000702").Weight);
        }

        [Fact]
        public async Task FirstRatingAfterASavedFeedIsNotSwallowedAtStartup()
        {
            var rig = Engine(new[] { Ev(1, "tt0000701", FeedbackKinds.ThumbsUp, 1) }, _ => true);
            var saved = await rig.Engine.RefreshAsync(CancellationToken.None);
            Assert.NotEmpty(saved.Rows);
            var rating = Ev(0, "tt0000702", FeedbackKinds.ThumbsDown, 0);
            rating.At = Now.AddMinutes(2);
            await rig.Recs.RecordFeedbackAsync(rating, CancellationToken.None);
            var refreshed = new TaskCompletionSource<DiscoveryReport>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var refresher = new DiscoveryRefresher(rig.Engine, rig.Recs, () => Now.AddHours(1),
                delay: (d, t) => d == TimeSpan.Zero ? Task.CompletedTask : Task.Delay(Timeout.Infinite, t)) { StartDelay = TimeSpan.Zero };
            refresher.Refreshed += r => refreshed.TrySetResult(r);
            refresher.Start();
            Assert.Same(refreshed.Task, await Task.WhenAny(refreshed.Task, Task.Delay(3000)));
        }

        [Fact]
        public async Task EmptyRefreshRetriesAfterHalfAnHourWithoutHammeringTheCatalog()
        {
            var store = new MemoryStore();
            var recs = new KeyValueRecommendationsStore(store, () => Now);
            var engine = new DiscoveryEngine(new FlakyCatalog(), store, recs, new DiscoveryInputs(), () => Now);
            var now = Now;
            using var refresher = new DiscoveryRefresher(engine, recs, () => now);
            await refresher.RefreshNowAsync(CancellationToken.None);
            now = Now.AddMinutes(29);
            Assert.False(await refresher.DueAsync(CancellationToken.None));
            now = Now.AddMinutes(30);
            Assert.True(await refresher.DueAsync(CancellationToken.None));
        }

        private sealed class FlakyCatalog : IDiscoveryCatalog
        {
            public int Calls;
            public bool Fail = true;
            public Task<IReadOnlyList<TitleFacts>> GetCatalogAsync(string type, string catalogId, string genre, int skip, CancellationToken token)
            {
                Interlocked.Increment(ref Calls);
                return Task.FromResult<IReadOnlyList<TitleFacts>>(new List<TitleFacts>());
            }
            public Task<TitleFacts> GetFactsAsync(string type, string id, CancellationToken token) => Task.FromResult<TitleFacts>(null);
        }

        private sealed class ThrowingFeedbackStore : IRecommendationsStore
        {
            public Task<RecommendationSnapshot> GetAsync(CancellationToken token) => throw new InvalidOperationException("store broken");
            public Task<RecommendationSnapshot> ReplaceAsync(RecommendationSnapshot snapshot, long? expectedVersion, CancellationToken token) => Task.FromResult(snapshot);
            public Task<FeedbackEvent> RecordFeedbackAsync(FeedbackEvent feedback, CancellationToken token) => Task.FromResult(feedback);
            public Task<FeedbackPage> ListFeedbackAsync(long? afterSequence, int limit, CancellationToken token) => throw new InvalidOperationException("store broken");
            public Task<long> AckFeedbackAsync(long sequence, CancellationToken token) => Task.FromResult(0L);
        }

        [Fact]
        public async Task RefresherSurvivesAStoreErrorAndStillRefreshes()
        {
            var store = new MemoryStore();
            var broken = new ThrowingFeedbackStore();
            var engine = new DiscoveryEngine(new FlakyCatalog(), store, broken, new DiscoveryInputs(), () => Now);
            var refreshed = new TaskCompletionSource<DiscoveryReport>();
            using (var refresher = new DiscoveryRefresher(engine, broken, () => Now, delay: (d, t) => Task.Delay(1, t)))
            {
                refresher.Refreshed += r => refreshed.TrySetResult(r);
                refresher.Start();
                var done = await Task.WhenAny(refreshed.Task, Task.Delay(5000));
                Assert.Same(refreshed.Task, done);
            }
        }

        [Fact]
        public async Task RefresherWaitsWhilePlaybackIsActive()
        {
            var store = new MemoryStore();
            var recs = new KeyValueRecommendationsStore(store, () => Now);
            var catalog = new FlakyCatalog();
            var engine = new DiscoveryEngine(catalog, store, recs, new DiscoveryInputs(), () => Now);
            var playing = true;
            using (var refresher = new DiscoveryRefresher(engine, recs, () => Now, () => playing, (d, t) => Task.Delay(1, t)))
            {
                refresher.Start();
                await Task.Delay(200);
                Assert.Equal(0, catalog.Calls);
                playing = false;
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (refresher.LastReport == null && DateTime.UtcNow < deadline) await Task.Delay(10);
                Assert.NotNull(refresher.LastReport);
            }
        }

        // ---- Home ----

        private sealed class RowsFeed : IRecommendationRowsFeed
        {
            public IReadOnlyList<RecommendationRowView> Rows = Array.Empty<RecommendationRowView>();
            public Task<IReadOnlyList<RecommendationRowView>> GetRowsAsync(CancellationToken token) => Task.FromResult(Rows);
            public Task<IReadOnlyList<UiRecommendationItem>> GetAsync(CancellationToken token) =>
                Task.FromResult<IReadOnlyList<UiRecommendationItem>>(Rows.SelectMany(r => r.Items).ToList());
        }

        private static UiRecommendationItem Item(string id, string name, string reason) =>
            new UiRecommendationItem { Meta = new MetaSummary { Id = id, Type = MediaType.Movie, Name = name }, Reason = reason };

        [Fact]
        public void HomeShowsEachDiscoveryRowAndReloadsWhenANewFeedArrives()
        {
            var h = new UiHarness();
            var feed = new RowsFeed
            {
                Rows = new[]
                {
                    new RecommendationRowView { Id = "new-for-you", Title = "New for you", Items = new[] { Item("tt0001101", "Fresh One", "New · Crime") } },
                    new RecommendationRowView { Id = "top-picks", Title = "Top picks for you", Items = new[] { Item("tt0001102", "Pick One", "With Star") } },
                    new RecommendationRowView { Id = "because-tt0000701", Title = "Because you watched Liked Crime Show", Items = new[] { Item("tt0001103", "Linked One", "Because you watched Liked Crime Show") } },
                }
            };
            h.Shell.Services.Recommendations = feed;
            var home = new HomeViewModel();
            h.Shell.Start(home);
            var keys = home.Rows.Where(r => !r.IsMenu).Select(r => r.Key).ToList();
            Assert.Equal("foryou", keys[keys.IndexOf("foryou")]);
            Assert.Equal("New for you", home.Rows.Single(r => r.Key == "foryou").Title);
            Assert.True(keys.IndexOf("feed:top-picks") > keys.IndexOf("foryou"));
            Assert.Equal(keys.IndexOf("feed:top-picks") + 1, keys.IndexOf("feed:because-tt0000701"));
            Assert.Equal("Top picks for you", home.Rows.Single(r => r.Key == "feed:top-picks").Title);

            feed.Rows = new[]
            {
                new RecommendationRowView { Id = "your-shows", Title = "Your shows: new and coming up", Items = new[] { Item("tt0001105", "Returning", "Season 3 · Jan 14") } },
                new RecommendationRowView { Id = "new-for-you", Title = "New for you", Items = new[] { Item("tt0001104", "Fresher", "New") } },
            };
            h.Shell.Services.NotifyRecommendationsChanged();
            keys = home.Rows.Where(r => !r.IsMenu).Select(r => r.Key).ToList();
            Assert.DoesNotContain("feed:top-picks", keys);
            Assert.Equal("Season 3 · Jan 14", home.Rows.Single(r => r.Key == "foryou").Items.Single().Badge);   // status as the corner badge
            Assert.Equal("Fresher", home.Rows.Single(r => r.Key == "feed:new-for-you").Items.Single().Title);
            Assert.Null(home.Rows.Single(r => r.Key == "feed:new-for-you").Items.Single().Badge);
        }
    }
}
