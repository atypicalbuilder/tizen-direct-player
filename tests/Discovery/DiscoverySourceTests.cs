using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Ru7100.Core;
using Ru7100.Core.Addons;
using Ru7100.Core.Api;
using Ru7100.Core.Discovery;
using Ru7100.Tests.Ui;
using Xunit;

namespace Ru7100.Tests.Discovery
{
    public class DiscoverySourceTests
    {
        private static readonly DateTimeOffset Now = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);

        /// Answers by the first route whose key the URL contains; 404 otherwise. Records every URL.
        private sealed class Routes : HttpMessageHandler
        {
            public readonly List<(string Key, string Json)> Map = new List<(string, string)>();
            public readonly List<string> Seen = new List<string>();
            public readonly List<string> Auth = new List<string>();
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                var url = request.RequestUri.ToString();
                lock (Seen) { Seen.Add(url); Auth.Add(request.Headers.Authorization?.ToString()); }
                var hit = Map.FirstOrDefault(r => url.Contains(r.Key));
                return Task.FromResult(hit.Json == null
                    ? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") }
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(hit.Json, Encoding.UTF8, "application/json") });
            }
        }

        private static TitleFacts Facts(string id, string name, string type, string[] genres, string country = "United States") => new TitleFacts
        {
            Id = id, Name = name, Type = type, Year = 2024, Rating = 7.8, Genres = genres, Countries = new[] { country },
            TraktWatchers = 4000, Released = new DateTime(2024, 1, 10),
        };

        private static (DiscoveryContext Ctx, Dictionary<string, Candidate> Pool, MemoryStore Store) Context(
            IEnumerable<FeedbackEvent> events, IDictionary<string, TitleFacts> known, IEnumerable<NetflixSeedTitle> seed = null)
        {
            var profile = new ProfileBuilder(new DiscoverySettings(), Now).AddNetflixSeed(seed).AddFeedback(events).Finish();
            profile.ComputeAffinities(id => known.TryGetValue(id, out var f) ? f : null);
            var pool = new Dictionary<string, Candidate>();
            var store = new MemoryStore();
            var ctx = new DiscoveryContext(profile, new DiscoverySettings(), Now, pool,
                (type, id, token) => Task.FromResult(known.TryGetValue(id, out var f) ? f : null), store, hasLibrary: false);
            return (ctx, pool, store);
        }

        private static FeedbackEvent Ev(long seq, string id, string kind, int daysAgo, string video = null) =>
            new FeedbackEvent { Sequence = seq, ImdbId = id, Kind = kind, VideoId = video, At = Now.AddDays(-daysAgo) };

        [Fact]
        public async Task TvMazeBuildsYourShowsRowWithSeasonOutAndPremieres()
        {
            var known = new Dictionary<string, TitleFacts>
            {
                ["tt0002001"] = Facts("tt0002001", "Harbor Lights", "series", new[] { "Drama" }),
                ["tt0002002"] = Facts("tt0002002", "Quiet Orbit", "series", new[] { "Sci-Fi" }),
                ["tt0002003"] = Facts("tt0002003", "Old Mill", "series", new[] { "Drama" }),
                ["tt0002004"] = Facts("tt0002004", "Unknown Season", "series", new[] { "Drama" }),
            };
            var seed = new[]
            {
                new NetflixSeedTitle { Id = "tt0002001", Type = "series", Name = "Harbor Lights", Watched = true, LastSeason = 1, LastAt = Now.AddDays(-200),
                    Signals = { new TasteSignal { Kind = "netflix_series_watched", Weight = 3, At = Now.AddDays(-200), Family = "netflix" } } },
                new NetflixSeedTitle { Id = "tt0002002", Type = "series", Name = "Quiet Orbit", Watched = true, LastSeason = 2, LastAt = Now.AddDays(-100),
                    Signals = { new TasteSignal { Kind = "netflix_series_watched", Weight = 3, At = Now.AddDays(-100), Family = "netflix" } } },
                new NetflixSeedTitle { Id = "tt0002003", Type = "series", Name = "Old Mill", Watched = true, LastSeason = 4, LastAt = Now.AddDays(-50),
                    Signals = { new TasteSignal { Kind = "netflix_series_watched", Weight = 3, At = Now.AddDays(-50), Family = "netflix" } } },
                new NetflixSeedTitle { Id = "tt0002004", Type = "series", Name = "Unknown Season", Watched = true, LastAt = Now.AddDays(-20),
                    Signals = { new TasteSignal { Kind = "netflix_series_watched", Weight = 3, At = Now.AddDays(-20), Family = "netflix" } } },
            };
            var (ctx, _, store) = Context(Array.Empty<FeedbackEvent>(), known, seed);
            var http = new Routes();
            http.Map.Add(("lookup/shows?imdb=tt0002001", @"{""id"":11}"));
            http.Map.Add(("lookup/shows?imdb=tt0002002", @"{""id"":12}"));
            http.Map.Add(("lookup/shows?imdb=tt0002003", @"{""id"":13}"));
            http.Map.Add(("lookup/shows?imdb=tt0002004", @"{""id"":14}"));
            http.Map.Add(("shows/14?", @"{""status"":""Running"",""_embedded"":{""previousepisode"":{""season"":1,""number"":8,""airdate"":""2026-11-01""}}}"));
            http.Map.Add(("shows/11?", @"{""status"":""Running"",""_embedded"":{""previousepisode"":{""season"":2,""number"":3,""airdate"":""2026-11-20""},""nextepisode"":{""season"":2,""number"":4,""airdate"":""2026-11-28""}}}"));
            http.Map.Add(("shows/12?", @"{""status"":""Running"",""_embedded"":{""previousepisode"":{""season"":2,""number"":8,""airdate"":""2025-06-01""},""nextepisode"":{""season"":3,""number"":1,""airdate"":""2027-01-09""}}}"));
            http.Map.Add(("shows/13?", @"{""status"":""Ended"",""_embedded"":{""previousepisode"":{""season"":4,""number"":10,""airdate"":""2024-03-01""}}}"));

            await new TvMazeShowUpdates(new AddonHttp(http)) { AheadDays = 60 }.CollectAsync(ctx, CancellationToken.None);

            var row = Assert.Single(ctx.Rows);
            Assert.Equal(TvMazeShowUpdates.RowId, row.Id);
            // Out now first, then what is coming; an ended show with nothing new, and a show whose watched season is
            // unknown, are left out.
            Assert.Equal(new[] { "Harbor Lights", "Quiet Orbit" }, row.Items.Select(i => i.Name).ToArray());
            Assert.Equal("New Season", row.Items[0].Reason);
            Assert.Equal("Season 3 · Jan 9", row.Items[1].Reason);
            Assert.Contains(DiscoveryKeys.TvMaze, store.Values.Keys);

            // Within 12 hours the cache answers: no new requests.
            http.Seen.Clear();
            var (again, _, _) = Context(Array.Empty<FeedbackEvent>(), known, seed);
            var cachedCtx = new DiscoveryContext(again.Profile, again.Settings, Now, new Dictionary<string, Candidate>(), (t, i, k) => Task.FromResult<TitleFacts>(null), store, false);
            await new TvMazeShowUpdates(new AddonHttp(http)).CollectAsync(cachedCtx, CancellationToken.None);
            Assert.Empty(http.Seen);
            Assert.Equal(2, Assert.Single(cachedCtx.Rows).Items.Count);
        }

        [Fact]
        public async Task TvMazePremiereReasonNamesTheSeason()
        {
            var known = new Dictionary<string, TitleFacts> { ["tt0002002"] = Facts("tt0002002", "Quiet Orbit", "series", new[] { "Sci-Fi" }) };
            var seed = new[]
            {
                new NetflixSeedTitle { Id = "tt0002002", Type = "series", Name = "Quiet Orbit", Watched = true, LastSeason = 2, LastAt = Now.AddDays(-100),
                    Signals = { new TasteSignal { Kind = "netflix_series_watched", Weight = 3, At = Now.AddDays(-100), Family = "netflix" } } },
            };
            var (ctx, _, _) = Context(Array.Empty<FeedbackEvent>(), known, seed);
            var http = new Routes();
            http.Map.Add(("lookup/shows", @"{""id"":12}"));
            http.Map.Add(("shows/12?", @"{""status"":""Running"",""_embedded"":{""previousepisode"":{""season"":2,""number"":8,""airdate"":""2025-06-01""},""nextepisode"":{""season"":3,""number"":1,""airdate"":""2026-12-15""}}}"));
            await new TvMazeShowUpdates(new AddonHttp(http)).CollectAsync(ctx, CancellationToken.None);
            Assert.Equal("Season 3 · Dec 15", Assert.Single(Assert.Single(ctx.Rows).Items).Reason);
        }

        [Theory]
        [InlineData(new[] { "Animation", "Action" }, new[] { "Japan" }, true)]
        [InlineData(new[] { "Animation", "Family" }, new[] { "United States", "Japan" }, false)]   // a US film co-produced in Japan
        [InlineData(new[] { "Animation", "Comedy" }, new[] { "Japan", "United States" }, false)]  // listed Japan-first, still a co-production
        [InlineData(new[] { "Anime" }, new[] { "United States" }, true)]
        [InlineData(new[] { "Drama" }, new[] { "Japan" }, false)]
        public void AnimeIsAnimationMadeFirstInJapan(string[] genres, string[] countries, bool anime) =>
            Assert.Equal(anime, LanguageClass.IsAnime(new TitleFacts { Genres = genres, Countries = countries }));

        [Fact]
        public async Task KitsuAnimeAddsImdbTitlesOnceAndOnlyForAnimeFans()
        {
            var known = new Dictionary<string, TitleFacts>
            {
                ["tt0003001"] = Facts("tt0003001", "Fan Favourite", "series", new[] { "Animation", "Action" }, "Japan"),
                ["tt0003002"] = Facts("tt0003002", "Airing Hit", "series", new[] { "Animation", "Fantasy" }, "Japan"),
            };
            var http = new Routes();
            http.Map.Add(("kitsu-anime-airing", @"{""metas"":[{""id"":""kitsu:1"",""imdb_id"":""tt0003002"",""type"":""anime"",""animeType"":""TV""},
                {""id"":""kitsu:2"",""imdb_id"":""tt0003002"",""type"":""anime""},{""id"":""kitsu:3"",""type"":""anime""}]}"));
            http.Map.Add(("kitsu-anime", @"{""metas"":[]}"));

            var (fan, fanPool, _) = Context(new[] { Ev(1, "tt0003001", FeedbackKinds.ThumbsUp, 1) }, known);
            await AddonCatalogSource.KitsuAnime(new AddonHttp(http)).CollectAsync(fan, CancellationToken.None);
            var c = Assert.Single(fanPool.Values);
            Assert.Equal("tt0003002", c.Id);
            Assert.True(c.TrustedNew);
            Assert.Equal("Airing now", c.Sources.Values.Single().Label);

            known["tt0003003"] = Facts("tt0003003", "Live Drama", "series", new[] { "Drama" });
            var (other, otherPool, _) = Context(new[] { Ev(1, "tt0003003", FeedbackKinds.ThumbsUp, 1) }, known);
            http.Seen.Clear();
            await AddonCatalogSource.KitsuAnime(new AddonHttp(http)).CollectAsync(other, CancellationToken.None);
            Assert.Empty(otherPool);
            Assert.Empty(http.Seen);
        }

        [Fact]
        public async Task TmdbLinksRelatedTitlesToSeedsOnlyWithAKey()
        {
            var known = new Dictionary<string, TitleFacts>
            {
                ["tt0004001"] = Facts("tt0004001", "Seed Film", "movie", new[] { "Thriller" }),
                ["tt0004002"] = Facts("tt0004002", "Related Film", "movie", new[] { "Thriller" }),
                ["tt0004003"] = Facts("tt0004003", "Trending Show", "series", new[] { "Comedy" }),
            };
            var (ctx, pool, store) = Context(new[] { Ev(1, "tt0004001", FeedbackKinds.ThumbsUp, 1) }, known);
            var http = new Routes();
            http.Map.Add(("trending/movie/week", @"{""results"":[]}"));
            http.Map.Add(("trending/tv/week", @"{""results"":[{""id"":301,""media_type"":""tv""}]}"));
            http.Map.Add(("find/tt0004001", @"{""movie_results"":[{""id"":101}],""tv_results"":[]}"));
            http.Map.Add(("movie/101/recommendations", @"{""results"":[{""id"":102,""media_type"":""movie""}]}"));
            http.Map.Add(("movie/102/external_ids", @"{""imdb_id"":""tt0004002""}"));
            http.Map.Add(("tv/301/external_ids", @"{""imdb_id"":""tt0004003""}"));

            var noKey = new TmdbSource(_ => Task.FromResult(new DiscoveryApiKeys()), http);
            await noKey.CollectAsync(ctx, CancellationToken.None);
            Assert.Empty(http.Seen);

            var source = new TmdbSource(_ => Task.FromResult(new DiscoveryApiKeys { TmdbReadToken = "test-token" }), http);
            await source.CollectAsync(ctx, CancellationToken.None);
            Assert.True(pool["tt0004002"].SeedLinks["tt0004001"] > 0.9);
            Assert.Contains("tmdb:trending:tv", pool["tt0004003"].Sources.Keys);
            Assert.All(http.Auth, a => Assert.Equal("Bearer test-token", a));
            Assert.Contains(DiscoveryKeys.TmdbIds, store.Values.Keys);

            // The id map is cached: a second run asks for no external ids.
            http.Seen.Clear();
            await source.CollectAsync(ctx, CancellationToken.None);
            Assert.DoesNotContain(http.Seen, u => u.Contains("external_ids"));
        }

        /// Counts writes per key.
        private sealed class CountingStore : IKeyValueStore
        {
            public readonly Dictionary<string, string> Values = new Dictionary<string, string>();
            public readonly Dictionary<string, int> Writes = new Dictionary<string, int>();
            public Task<string> ReadAsync(string key, CancellationToken token) => Task.FromResult(Values.TryGetValue(key, out var v) ? v : null);
            public Task WriteAsync(string key, string value, CancellationToken token)
            {
                Values[key] = value;
                Writes[key] = (Writes.TryGetValue(key, out var n) ? n : 0) + 1;
                return Task.CompletedTask;
            }
        }

        private static NetflixSeedTitle Followed(string id, string name, int daysAgo, int lastSeason = 1) => new NetflixSeedTitle
        {
            Id = id, Type = "series", Name = name, Watched = true, LastSeason = lastSeason, LastAt = Now.AddDays(-daysAgo),
            Signals = { new TasteSignal { Kind = "netflix_series_watched", Weight = 3, At = Now.AddDays(-daysAgo), Family = "netflix" } },
        };

        private static DiscoveryContext ShowsContext(IKeyValueStore store, int shows, DateTimeOffset? at = null)
        {
            var known = Enumerable.Range(0, shows).ToDictionary(i => "tt00030" + i.ToString("00"), i => Facts("tt00030" + i.ToString("00"), "Show " + i, "series", new[] { "Drama" }));
            var seed = known.Values.Select((f, i) => Followed(f.Id, f.Name, 10 + i)).ToList();
            var profile = new ProfileBuilder(new DiscoverySettings(), Now).AddNetflixSeed(seed).Finish();
            profile.ComputeAffinities(id => known.TryGetValue(id, out var f) ? f : null);
            return new DiscoveryContext(profile, new DiscoverySettings(), at ?? Now, new Dictionary<string, Candidate>(),
                (type, id, token) => Task.FromResult(known.TryGetValue(id, out var f) ? f : null), store, hasLibrary: false);
        }

        [Fact]
        public async Task TvMazeRemembersShowsItDoesNotKnowAndKeepsAnUnchangedCacheAsItIs()
        {
            var store = new CountingStore();
            var http = new Routes();   // every lookup answers 404: TVmaze has none of these shows
            await new TvMazeShowUpdates(new AddonHttp(http)).CollectAsync(ShowsContext(store, 3), CancellationToken.None);
            Assert.Equal(3, http.Seen.Count);
            Assert.Equal(1, store.Writes[DiscoveryKeys.TvMaze]);

            // An hour later, and again the next day: the misses are remembered, nothing is asked and nothing rewritten.
            http.Seen.Clear();
            await new TvMazeShowUpdates(new AddonHttp(http)).CollectAsync(ShowsContext(store, 3, Now.AddHours(1)), CancellationToken.None);
            await new TvMazeShowUpdates(new AddonHttp(http)).CollectAsync(ShowsContext(store, 3, Now.AddDays(1)), CancellationToken.None);
            Assert.Empty(http.Seen);
            Assert.Equal(1, store.Writes[DiscoveryKeys.TvMaze]);
        }

        [Fact]
        public async Task TvMazeStaysUnderItsRateLimit()
        {
            var http = new Routes();
            for (var i = 0; i < 12; i++)
            {
                http.Map.Add(("lookup/shows?imdb=tt00030" + i.ToString("00"), "{\"id\":" + (100 + i) + "}"));
                http.Map.Add(("shows/" + (100 + i) + "?", @"{""status"":""Running"",""_embedded"":{}}"));
            }
            var waits = new List<TimeSpan>();
            var source = new TvMazeShowUpdates(new AddonHttp(http), delay: (wait, token) => { waits.Add(wait); return Task.CompletedTask; }) { MaxCallsPerWindow = 5 };
            await source.CollectAsync(ShowsContext(new CountingStore(), 12), CancellationToken.None);
            Assert.Equal(24, http.Seen.Count);
            Assert.True(waits.Count >= (24 - 5) / 5, "waits: " + waits.Count);   // at most 5 calls per 10 s window
            Assert.All(waits, w => Assert.True(w > TimeSpan.Zero && w <= TimeSpan.FromSeconds(10)));
        }

        [Fact]
        public async Task TvMazeForgetsShowsNoLongerFollowed()
        {
            var store = new CountingStore();
            var old = new Dictionary<string, TvMazeShowUpdates.ShowInfo>();
            for (var i = 0; i < 300; i++) old["tt09" + i.ToString("00000")] = new TvMazeShowUpdates.ShowInfo { TvMazeId = 5000 + i, At = Now.AddDays(-90) };
            store.Values[DiscoveryKeys.TvMaze] = Newtonsoft.Json.JsonConvert.SerializeObject(old);
            var http = new Routes();
            await new TvMazeShowUpdates(new AddonHttp(http)).CollectAsync(ShowsContext(store, 2), CancellationToken.None);
            var kept = Newtonsoft.Json.JsonConvert.DeserializeObject<Dictionary<string, TvMazeShowUpdates.ShowInfo>>(store.Values[DiscoveryKeys.TvMaze]);
            Assert.True(kept.Count <= 2, "kept " + kept.Count);
        }

        [Fact]
        public async Task TmdbIdMapStaysBounded()
        {
            var known = new Dictionary<string, TitleFacts> { ["tt0004002"] = Facts("tt0004002", "Related Film", "movie", new[] { "Thriller" }) };
            var (ctx, _, store) = Context(Array.Empty<FeedbackEvent>(), known);
            var ids = Enumerable.Range(0, 3000).ToDictionary(i => "movie:" + (900000 + i), i => "");
            store.Values[DiscoveryKeys.TmdbIds] = Newtonsoft.Json.JsonConvert.SerializeObject(ids);
            var http = new Routes();
            http.Map.Add(("trending/movie/week", @"{""results"":[{""id"":102,""media_type"":""movie""}]}"));
            http.Map.Add(("trending/tv/week", @"{""results"":[]}"));
            http.Map.Add(("movie/102/external_ids", @"{""imdb_id"":""tt0004002""}"));
            var source = new TmdbSource(_ => Task.FromResult(new DiscoveryApiKeys { TmdbReadToken = "t" }), http) { MaxCachedIds = 1000 };
            await source.CollectAsync(ctx, CancellationToken.None);
            var kept = Newtonsoft.Json.JsonConvert.DeserializeObject<Dictionary<string, string>>(store.Values[DiscoveryKeys.TmdbIds]);
            Assert.Equal(1000, kept.Count);
            Assert.Equal("tt0004002", kept["movie:102"]);   // what this run used stays
        }
    }
}
