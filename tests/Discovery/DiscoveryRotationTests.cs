// Anti-staleness and ranking fixes for the TV's discovery feed: impression fatigue and recovery, seed and genre row
// rotation, the daily exploration offset, Top picks filled before the other rows, the Acclaimed row, IDF-weighted
// "Because you watched" links, the taste-profile fixes (negative taste, people dilution, type bias, genre pairs), and
// the keyless streaming-service and installed-add-on sources.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Ru7100.Core;
using Ru7100.Core.Addons;
using Ru7100.Core.Api;
using Ru7100.Core.Discovery;
using Ru7100.Tests.Ui;
using Xunit;

namespace Ru7100.Tests.Discovery
{
    public class DiscoveryRotationTests
    {
        private static readonly DateTimeOffset Now = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);

        private static TitleFacts F(string id, string type, int year, double? rating, string[] genres, string[] directors = null, string[] cast = null,
            string country = "United States", double? watchers = 5000, double? tmdb = 20, int? runtime = null, string name = null) => new TitleFacts
        {
            Id = id, Name = name ?? "Title " + id, Type = type, Year = year, Rating = rating, Genres = genres,
            Directors = directors ?? Array.Empty<string>(), Cast = cast ?? Array.Empty<string>(), Countries = new[] { country },
            TraktWatchers = watchers, TmdbPopularity = tmdb, RuntimeMinutes = runtime, Released = new DateTime(year, 3, 1),
        };

        private static TasteProfile Profile(DiscoverySettings settings, IEnumerable<(string Id, string Kind)> events, IDictionary<string, TitleFacts> meta)
        {
            var seq = 0L;
            var list = events.Select(e => new FeedbackEvent { Sequence = ++seq, ImdbId = e.Id, Kind = e.Kind, At = Now.AddDays(-1) }).ToList();
            var profile = new ProfileBuilder(settings, Now).AddFeedback(list).Finish();
            profile.ComputeAffinities(id => meta.TryGetValue(id, out var f) ? f : null);
            return profile;
        }

        private static List<Scored> Eligible(Ranker ranker, IEnumerable<TitleFacts> titles) =>
            titles.Select(t => new Candidate(t)).Where(c => ranker.Filter(c) == null).Select(c => ranker.Score(c)).ToList();

        // ---- impression history ----

        [Fact]
        public void FatigueIsZeroAtFirstThenGrowsAndRecoversOverAFewWeeks()
        {
            var s = new DiscoverySettings();
            Assert.Equal(0.0, ImpressionHistory.FatigueFor(1, 0, s));
            Assert.Equal(0.025, ImpressionHistory.FatigueFor(2, 0, s), 6);    // gentle
            Assert.Equal(0.075, ImpressionHistory.FatigueFor(4, 0, s), 6);
            Assert.Equal(0.125, ImpressionHistory.FatigueFor(5, 0, s), 6);    // stronger from the fifth day
            Assert.Equal(0.25, ImpressionHistory.FatigueFor(20, 0, s), 6);    // capped
            Assert.Equal(0.125, ImpressionHistory.FatigueFor(20, 14, s), 6);  // half recovered after two weeks
            Assert.Equal(0.0, ImpressionHistory.FatigueFor(20, 28, s));       // rotated back in
        }

        [Fact]
        public void AnImpressionCountsOncePerDayOfUseAndAFullRestStartsOver()
        {
            var h = new ImpressionHistory(new DiscoverySettings());
            h.Record(new[] { "tt0000001" }, null, null, Now);
            h.Record(new[] { "tt0000001" }, null, null, Now.AddHours(1));    // a manual re-run an hour later
            h.Record(new[] { "tt0000001" }, null, null, Now.AddHours(6));    // the next scheduled refresh
            Assert.Equal(1, h.Get("tt0000001").ShowCount);
            Assert.Equal(0.0, h.Fatigue("tt0000001", Now.AddHours(6)));

            for (var d = 1; d <= 5; d++) h.Record(new[] { "tt0000001" }, null, null, Now.AddDays(d));
            Assert.Equal(6, h.Get("tt0000001").ShowCount);
            Assert.Equal(Now, h.Get("tt0000001").FirstShownAt);
            // Same-day refreshes do not apply today's newly recorded impression yet (so day 2+ never reshuffles mid-day).
            var day5Morning = h.Fatigue("tt0000001", Now.AddDays(5));
            var day5Afternoon = h.Fatigue("tt0000001", Now.AddDays(5).AddHours(6));
            Assert.True(day5Morning > 0);
            Assert.True(day5Afternoon <= day5Morning);
            // Once the impression gap passes (next day), all 6 impressions are active.
            Assert.Equal(ImpressionHistory.FatigueFor(6, 1, new DiscoverySettings()), h.Fatigue("tt0000001", Now.AddDays(6)), 6);

            Assert.Equal(0.0, h.Fatigue("tt0000001", Now.AddDays(35)));
            h.Record(new[] { "tt0000001" }, null, null, Now.AddDays(35));
            Assert.Equal(1, h.Get("tt0000001").ShowCount);
        }

        [Fact]
        public void SameDayRefreshesStayStableFromDayTwoOnwards()
        {
            var s = new DiscoverySettings();
            var h = new ImpressionHistory(s);
            // Day 1: shown once; fatigue is 0.
            h.Record(new[] { "tt0000001" }, null, null, Now);
            // Day 2 morning (21 h later): before recording day 2, fatigue is still 0 (ShowCount == 1).
            var day2Morning = Now.AddHours(21);
            Assert.Equal(0.0, h.Fatigue("tt0000001", day2Morning));
            h.Record(new[] { "tt0000001" }, null, null, day2Morning);
            Assert.Equal(2, h.Get("tt0000001").ShowCount);
            // Day 2 afternoon (6 h later): same day — fatigue must still match morning (0.0), not jump mid-day.
            Assert.Equal(0.0, h.Fatigue("tt0000001", day2Morning.AddHours(6)));
            // Day 3 morning (24 h after day 2): now the 2nd impression applies.
            Assert.True(h.Fatigue("tt0000001", day2Morning.AddHours(24)) > 0.0);
        }

        [Fact]
        public async Task StoredHistoryIsCappedAndForgetsOldEntries()
        {
            var settings = new DiscoverySettings();
            var store = new MemoryStore();
            var h = new ImpressionHistory(settings);
            h.Record(Enumerable.Range(0, 50).Select(i => "tt9" + i.ToString("000000")), new[] { "tt0000777" }, new[] { "Western" }, Now.AddDays(-50));
            h.Record(Enumerable.Range(0, 700).Select(i => "tt8" + i.ToString("000000")), new[] { "tt0000778" }, new[] { "Crime" }, Now);
            await h.SaveAsync(store, Now, CancellationToken.None);

            var loaded = await ImpressionHistory.LoadAsync(store, settings, CancellationToken.None);
            Assert.Equal(ImpressionHistory.MaxTitles, loaded.Count);
            Assert.Null(loaded.Get("tt9000001"));
            Assert.NotNull(loaded.Get("tt8000001"));
            Assert.Null(loaded.SeedLastUsed("tt0000777"));
            Assert.Null(loaded.GenreLastUsed("Western"));
            Assert.Equal(Now, loaded.SeedLastUsed("tt0000778"));
            Assert.Equal(Now, loaded.GenreLastUsed("Crime"));
        }

        [Fact]
        public void RowsFeaturedOnAnEarlierDayAreHeldBackButNotOnesFromToday()
        {
            var h = new ImpressionHistory(new DiscoverySettings());
            Assert.Equal(0.0, h.RowCooldown(null, Now));
            Assert.Equal(0.0, h.RowCooldown(Now.AddHours(-3), Now));
            Assert.Equal(0.6, h.RowCooldown(Now.AddDays(-1), Now), 6);
            Assert.Equal(0.45, h.RowCooldown(Now.AddDays(-2), Now), 6);
            Assert.Equal(0.0, h.RowCooldown(Now.AddDays(-5), Now));
        }

        [Fact]
        public void DailyJitterIsStableWithinADayBoundedAndNewTomorrow()
        {
            var ids = Enumerable.Range(0, 200).Select(i => "tt" + i.ToString("0000000")).ToList();
            foreach (var id in ids)
            {
                var a = DailyJitter.Of(Now, id, 0.045);
                Assert.Equal(a, DailyJitter.Of(Now.AddHours(5), id, 0.045));
                Assert.InRange(a, -0.045, 0.045);
            }
            Assert.True(ids.Count(id => Math.Abs(DailyJitter.Unit(Now, id) - DailyJitter.Unit(Now.AddDays(1), id)) > 1e-9) > 190);
            Assert.Contains(ids, id => DailyJitter.Unit(Now, id) > 0.5);
            Assert.Contains(ids, id => DailyJitter.Unit(Now, id) < -0.5);
        }

        // ---- scoring ----

        [Fact]
        public void TitlesShownOnSeveralDaysTireButTitlesInTheListDoNot()
        {
            var settings = new DiscoverySettings { DailyJitter = 0 };
            var profile = new ProfileBuilder(settings, Now).AddLibrary(new[] { new LibraryFact { Id = "tt0000020", Type = "movie", Name = "Saved" } }).Finish();
            profile.ComputeAffinities(_ => null);
            var h = new ImpressionHistory(settings);
            for (var d = 6; d >= 1; d--) h.Record(new[] { "tt0000020", "tt0000021" }, null, null, Now.AddDays(-d));
            var fresh = new Ranker(profile, settings, Now);
            var tired = new Ranker(profile, settings, Now, h);
            var other = new Candidate(F("tt0000021", "movie", 2025, 7.8, new[] { "Drama" }));
            var saved = new Candidate(F("tt0000020", "movie", 2025, 7.8, new[] { "Drama" }));

            Assert.True(fresh.Score(other).Score - tired.Score(other).Score > 0.1);
            Assert.True(tired.Score(other).Parts.ContainsKey("fatigue"));
            Assert.Equal(fresh.Score(saved).Score, tired.Score(saved).Score);
        }

        [Fact]
        public void TheDailyOffsetReordersCloseContendersButNeverBeatsQuality()
        {
            var settings = new DiscoverySettings();
            var profile = new ProfileBuilder(settings, Now).Finish();
            profile.ComputeAffinities(_ => null);
            var great = new Candidate(F("tt0000031", "movie", 2025, 8.6, new[] { "Drama" }));
            var weak = new Candidate(F("tt0000032", "movie", 2025, 6.5, new[] { "Drama" }));
            var twinA = new Candidate(F("tt0000033", "movie", 2025, 7.5, new[] { "Drama" }));
            var twinB = new Candidate(F("tt0000034", "movie", 2025, 7.5, new[] { "Drama" }));
            var aFirst = 0;
            for (var d = 0; d < 30; d++)
            {
                var ranker = new Ranker(profile, settings, Now.AddDays(d));
                Assert.True(ranker.Score(great).Score > ranker.Score(weak).Score);
                var gap = ranker.Score(twinA).Score - ranker.Score(twinB).Score;
                Assert.InRange(Math.Abs(gap), 0, 2 * settings.DailyJitter + 1e-5);
                if (gap > 0) aFirst++;
            }
            Assert.InRange(aFirst, 1, 29);   // the twins take turns
        }

        [Fact]
        public void QualitySeparatesStrongRatingsAndAMissingTraktFigureIsNotAPenalty()
        {
            var profile = new ProfileBuilder(new DiscoverySettings(), Now).Finish();
            profile.ComputeAffinities(_ => null);
            var ranker = new Ranker(profile, new DiscoverySettings(), Now);
            Assert.True(ranker.Quality(new Candidate(F("tt0000041", "movie", 2025, 8.5, new[] { "Drama" })))
                - ranker.Quality(new Candidate(F("tt0000042", "movie", 2025, 6.4, new[] { "Drama" }))) > 0.6);

            Assert.True(Ranker.Confidence(new Candidate(F("tt0000043", "movie", 2025, 8.0, new[] { "Drama" }, watchers: null, tmdb: 30))) > 0.95);
            var listed = new Candidate(F("tt0000044", "movie", 2025, 8.0, new[] { "Drama" }, watchers: null, tmdb: null));
            listed.AddSource("cinemeta:top:movie", 3);
            Assert.Equal(0.85, Ranker.Confidence(listed), 6);
        }

        [Fact]
        public void BeingInATrustedNewListAddsOnlyALittle()
        {
            var settings = new DiscoverySettings { DailyJitter = 0 };
            var profile = new ProfileBuilder(settings, Now).Finish();
            profile.ComputeAffinities(_ => null);
            var ranker = new Ranker(profile, settings, Now);
            var airing = new Candidate(F("tt0000051", "series", 2026, 7.5, new[] { "Animation" }, country: "Japan"));
            airing.AddSource("addon:anime:kitsu-anime-airing", 0, "Airing now", trustedNew: true);
            airing.AddSource("cinemeta:top:series", 0);
            var plain = new Candidate(F("tt0000052", "series", 2026, 7.5, new[] { "Drama" }));
            plain.AddSource("cinemeta:top:series", 0);
            var a = ranker.Score(airing);
            var p = ranker.Score(plain);
            Assert.Equal(0.55, a.Parts["sources"], 6);
            Assert.Equal(0.2, p.Parts["sources"], 6);
            Assert.True(settings.WeightSources * (a.Parts["sources"] - p.Parts["sources"]) < 0.05);
        }

        // ---- "Because you watched" links ----

        private static readonly IReadOnlyDictionary<string, double> PoolIdf = Ranker.BuildIdf(new Dictionary<string, int>
        {
            ["Drama"] = 400, ["Crime"] = 150, ["Thriller"] = 120, ["Sci-Fi"] = 40, ["Mystery"] = 30, ["Comedy"] = 200, ["Animation"] = 25, ["Romance"] = 90,
        }, 800);

        [Fact]
        public void SharingARareGenreLinksMoreThanSharingACommonOne()
        {
            var seed = new[] { "Drama", "Sci-Fi" };
            var common = new[] { "Drama", "Crime" };
            var rare = new[] { "Sci-Fi", "Crime" };
            Assert.Equal(Ranker.GenreSimilarity(seed, common), Ranker.GenreSimilarity(seed, rare), 6);   // plain Jaccard: the same
            Assert.True(Ranker.GenreSimilarity(seed, rare, PoolIdf) > 3 * Ranker.GenreSimilarity(seed, common, PoolIdf));
            var s = F("tt0000061", "series", 2022, 8, seed, runtime: 50);
            Assert.Equal(0.0, Ranker.ContentLink(s, F("tt0000062", "series", 2023, 8, common, runtime: 50), PoolIdf));
            Assert.True(Ranker.ContentLink(s, F("tt0000063", "series", 2023, 8, rare, runtime: 50), PoolIdf) > 0);
        }

        [Fact]
        public void GenericTitlesNeedRealSimilarityToLink()
        {
            var settings = new DiscoverySettings();
            var drama = F("tt0000071", "series", 2022, 8, new[] { "Drama" }, runtime: 50);
            Assert.Equal(0.0, Ranker.ContentLink(drama, F("tt0000072", "series", 2023, 8, new[] { "Drama" }, runtime: 50), PoolIdf));

            // Anime links only to anime, whatever the genres say.
            var anime = F("tt0000073", "series", 2022, 8, new[] { "Animation", "Action" }, country: "Japan", runtime: 24);
            Assert.Equal(0.0, Ranker.ContentLink(anime, F("tt0000074", "series", 2023, 8, new[] { "Animation", "Action" }, runtime: 24), PoolIdf));

            // Shared creators link titles in different genres.
            var scifi = F("tt0000075", "series", 2022, 8, new[] { "Sci-Fi", "Mystery" }, new[] { "D One" }, runtime: 50);
            Assert.True(Ranker.ContentLink(scifi, F("tt0000076", "series", 2023, 8, new[] { "Drama", "Crime" }, new[] { "D One" }, runtime: 50), PoolIdf) >= settings.BecauseMinLink);

            // A half-hour comedy is closer to another half-hour comedy than to an hour-long one.
            var sitcom = F("tt0000077", "series", 2022, 8, new[] { "Comedy", "Romance" }, runtime: 25);
            var shortOne = Ranker.ContentLink(sitcom, F("tt0000078", "series", 2023, 8, new[] { "Comedy", "Romance" }, runtime: 26), PoolIdf);
            var longOne = Ranker.ContentLink(sitcom, F("tt0000079", "series", 2023, 8, new[] { "Comedy", "Romance" }, runtime: 55), PoolIdf);
            Assert.True(shortOne > longOne);
            Assert.True(shortOne >= settings.BecauseMinLink);
        }

        [Fact]
        public void ExactGenreMatchesInASmallFlatPoolStillLink()
        {
            var idf = Ranker.BuildIdf(new Dictionary<string, int> { ["Crime"] = 12, ["Drama"] = 12, ["Sci-Fi"] = 12, ["Thriller"] = 12, ["Romance"] = 10, ["Comedy"] = 10 }, 34);
            var seed = F("tt0000081", "series", 2023, 8.4, new[] { "Crime", "Drama" });
            Assert.True(Ranker.ContentLink(seed, F("tt0000082", "series", 2025, 7.5, new[] { "Crime", "Drama" }), idf) >= new DiscoverySettings().BecauseMinLink);
        }

        // ---- taste profile ----

        [Fact]
        public void AThumbsDownIsARealDislikeEvenAgainstManyLikes()
        {
            var settings = new DiscoverySettings();
            var meta = new Dictionary<string, TitleFacts>();
            var events = new List<(string, string)>();
            for (var i = 0; i < 10; i++)
            {
                var id = "tt00011" + i.ToString("00");
                meta[id] = F(id, "movie", 2024, 8, new[] { "Drama" });
                events.Add((id, FeedbackKinds.ThumbsUp));
            }
            meta["tt0001200"] = F("tt0001200", "movie", 2024, 6, new[] { "Horror" });
            events.Add(("tt0001200", FeedbackKinds.ThumbsDown));
            var profile = Profile(settings, events, meta);

            Assert.True(profile.Normalized("genre", "Horror") <= -0.5);
            profile.CalibrateGenres(new Dictionary<string, int> { ["Drama"] = 300, ["Horror"] = 40 });
            Assert.True(profile.Normalized("genre", "Horror") <= -0.5);
            Assert.True(profile.Normalized("genre", "Drama") > 0);
            Assert.True(profile.Affinity(F("tt0001201", "movie", 2025, 7, new[] { "Horror" })).Score < -0.3);
        }

        [Fact]
        public void PeopleTheProfileDoesNotKnowDoNotDiluteAffinity()
        {
            var settings = new DiscoverySettings();
            var meta = new Dictionary<string, TitleFacts> { ["tt0001301"] = F("tt0001301", "movie", 2024, 8, new[] { "Crime" }, new[] { "Dir A" }) };
            var profile = Profile(settings, new[] { ("tt0001301", FeedbackKinds.ThumbsUp) }, meta);
            var strangers = profile.Affinity(F("tt0001302", "movie", 2025, 7, new[] { "Crime" }, cast: new[] { "Nobody", "Someone" })).Score;
            var nobody = profile.Affinity(F("tt0001303", "movie", 2025, 7, new[] { "Crime" })).Score;
            var director = profile.Affinity(F("tt0001304", "movie", 2025, 7, new[] { "Crime" }, new[] { "Dir A" })).Score;
            Assert.Equal(nobody, strangers, 9);
            Assert.True(director > nobody);
        }

        [Fact]
        public void WatchingMostlySeriesDoesNotBuryMovies()
        {
            var settings = new DiscoverySettings();
            var meta = new Dictionary<string, TitleFacts>
            {
                ["tt0001401"] = F("tt0001401", "series", 2024, 8, new[] { "Drama" }),
                ["tt0001402"] = F("tt0001402", "series", 2024, 8, new[] { "Drama" }),
                ["tt0001403"] = F("tt0001403", "series", 2024, 8, new[] { "Drama" }),
                ["tt0001404"] = F("tt0001404", "movie", 2024, 8, new[] { "Drama" }),
            };
            var profile = Profile(settings, meta.Keys.Select(id => (id, FeedbackKinds.ThumbsUp)), meta);
            var series = profile.Affinity(F("tt0001405", "series", 2025, 7.5, new[] { "Drama" })).Score;
            var movie = profile.Affinity(F("tt0001406", "movie", 2025, 7.5, new[] { "Drama" })).Score;
            Assert.True(series >= movie);
            Assert.True(series - movie < 0.06);
        }

        [Fact]
        public void GenrePairsMatchEachMoodInsteadOfAHybrid()
        {
            var settings = new DiscoverySettings();
            var meta = new Dictionary<string, TitleFacts>
            {
                ["tt0001501"] = F("tt0001501", "movie", 2024, 8, new[] { "Animation", "Comedy" }),
                ["tt0001502"] = F("tt0001502", "movie", 2024, 8, new[] { "Sci-Fi", "Drama" }),
            };
            var profile = Profile(settings, meta.Keys.Select(id => (id, FeedbackKinds.ThumbsUp)), meta);
            Assert.Equal(1.0, profile.Normalized("genrePair", "Animation+Comedy"), 6);
            Assert.Equal(1.0, profile.Normalized("genrePair", "Drama+Sci-Fi"), 6);
            var mood = profile.Affinity(F("tt0001503", "movie", 2025, 7.5, new[] { "Comedy", "Animation" })).Score;
            var hybrid = profile.Affinity(F("tt0001504", "movie", 2025, 7.5, new[] { "Animation", "Drama" })).Score;
            Assert.True(mood > hybrid + 0.1);
            Assert.Equal(new[] { "Action+Comedy", "Action+Drama", "Comedy+Drama" }, TasteProfile.GenrePairs(new[] { "Drama", "Action", "Comedy", "Action" }));
        }

        // ---- rows ----

        [Fact]
        public void TopPicksGetsTheBestTitlesBeforeGenreRowsTakeThem()
        {
            var settings = new DiscoverySettings { BecauseRows = 0, DailyJitter = 0 };
            var meta = new Dictionary<string, TitleFacts>();
            for (var i = 1; i <= 3; i++) meta["tt000160" + i] = F("tt000160" + i, "movie", 2023, 8, new[] { "Sci-Fi", "Thriller" });
            var profile = Profile(settings, meta.Keys.Select(id => (id, FeedbackKinds.ThumbsUp)), meta);
            var scifi = Enumerable.Range(0, 25).Select(i => F("tt00017" + i.ToString("00"), "movie", 2024, 6.6 + i * 0.1, new[] { "Sci-Fi", "Thriller" }, name: "Orbit" + i)).ToList();
            var drama = Enumerable.Range(0, 10).Select(i => F("tt00018" + i.ToString("00"), "movie", 2025, 7.0, new[] { "Drama" }, name: "Hearth" + i)).ToList();
            var ranker = new Ranker(profile, settings, Now);
            var rows = new RowBuilder(profile, ranker, settings, Now).Build(Eligible(ranker, scifi.Concat(drama)));

            var top = rows.Single(r => r.Id == DiscoveryRowIds.TopPicks);
            var genre = rows.Single(r => r.Id.StartsWith(DiscoveryRowIds.GenrePrefix, StringComparison.Ordinal));
            Assert.True(rows.IndexOf(top) < rows.IndexOf(genre));
            Assert.Contains(top.Items, i => i.Id == "tt0001724");                // the best title of all
            var scifiIds = new HashSet<string>(scifi.Select(t => t.Id));
            Assert.True(top.Items.Where(i => scifiIds.Contains(i.Id)).Min(i => i.Score) >= genre.Items.Max(i => i.Score));
        }

        [Fact]
        public void AcclaimedRowOffersOlderHighlyRatedTitles()
        {
            var settings = new DiscoverySettings { BecauseRows = 0, DailyJitter = 0 };
            var meta = new Dictionary<string, TitleFacts>
            {
                ["tt0001901"] = F("tt0001901", "movie", 2020, 8, new[] { "Crime", "Drama" }),
                ["tt0001902"] = F("tt0001902", "movie", 2020, 8, new[] { "Crime", "Drama" }),
            };
            var profile = Profile(settings, meta.Keys.Select(id => (id, FeedbackKinds.ThumbsUp)), meta);
            var names = new[] { "Alpha", "Bravo", "Charlie", "Delta", "Echo", "Foxtrot", "Golf", "Hotel" };
            var classics = names.Select((n, i) => F("tt00020" + i.ToString("00"), "movie", 2008 + i, 7.8 + i * 0.1, new[] { "Crime", "Drama" }, name: n)).ToList();
            var tooOld = F("tt0002090", "movie", 1990, 8.9, new[] { "Crime", "Drama" }, name: "Ancient");
            var merelyOld = F("tt0002091", "movie", 2010, 7.0, new[] { "Crime", "Drama" }, name: "Middling");
            var recent = Enumerable.Range(0, 3).Select(i => F("tt00021" + i.ToString("00"), "movie", 2025, 7.5, new[] { "Crime", "Drama" }, name: "Recent" + i)).ToList();
            var ranker = new Ranker(profile, settings, Now);
            Assert.Equal("release_window", ranker.Filter(new Candidate(tooOld)));
            Assert.Equal("release_window", ranker.Filter(new Candidate(merelyOld)));
            var rows = new RowBuilder(profile, ranker, settings, Now).Build(Eligible(ranker, classics.Concat(recent).Concat(new[] { tooOld, merelyOld })));

            var acclaimed = rows.Last();
            Assert.Equal(DiscoveryRowIds.Acclaimed, acclaimed.Id);
            Assert.Equal(classics.Count, acclaimed.Items.Count);
            Assert.Equal("tt0002007", acclaimed.Items[0].Id);                     // the best rated first
            Assert.All(acclaimed.Items, i => Assert.StartsWith("Acclaimed · IMDb ", i.Reason));
            Assert.DoesNotContain(rows.Single(r => r.Id == DiscoveryRowIds.TopPicks).Items, i => classics.Any(c => c.Id == i.Id));
        }

        [Fact]
        public void BecauseSeedsRotateAcrossDaysAndStayPutWithinADay()
        {
            var settings = new DiscoverySettings { RowJitter = 0 };
            var genres = new[] { "Action", "Comedy", "Crime", "Drama", "Horror", "Romance", "Sci-Fi", "Western" };
            var meta = new Dictionary<string, TitleFacts>();
            for (var i = 0; i < genres.Length; i++) meta["tt000220" + i] = F("tt000220" + i, "movie", 2020, 8, new[] { genres[i] });
            var profile = Profile(settings, meta.Keys.Select(id => (id, FeedbackKinds.ThumbsUp)), meta);
            var ranker = new Ranker(profile, settings, Now);

            var baseline = new RowBuilder(profile, ranker, settings, Now).RotatedSeeds().Select(x => x.Id).ToList();
            Assert.Equal(meta.Keys.OrderBy(k => k, StringComparer.Ordinal), baseline);

            var yesterday = new ImpressionHistory(settings);
            yesterday.Record(null, baseline.Take(4), null, Now.AddDays(-1));
            var rotated = new RowBuilder(profile, ranker, settings, Now, 0, null, yesterday).RotatedSeeds().Select(x => x.Id).ToList();
            Assert.Equal(new[] { baseline[4], baseline[5], baseline[0], baseline[6] }, rotated.Take(4));
            Assert.Equal(baseline.Count, rotated.Count);                          // nothing is dropped, only reordered

            var earlierToday = new ImpressionHistory(settings);
            earlierToday.Record(null, baseline.Take(4), null, Now.AddHours(-2));
            Assert.Equal(baseline, new RowBuilder(profile, ranker, settings, Now, 0, null, earlierToday).RotatedSeeds().Select(x => x.Id));
        }

        // ---- gathering ----

        [Fact]
        public void CinemetaRequestsReachDeeperPagesThatChangeByDay()
        {
            var genres = new[] { "Crime", "Drama", "Sci-Fi", "Comedy", "Thriller" };
            var today = DiscoveryEngine.CatalogRequests(genres, Now, 2);
            var tomorrow = DiscoveryEngine.CatalogRequests(genres, Now.AddDays(1), 2);
            Assert.Equal(10, today.Count(r => r.Key.StartsWith("cinemeta:genre:", StringComparison.Ordinal)));
            int DeepTop(List<(string Type, string Catalog, string Genre, int Skip, string Key)> list) =>
                list.Where(r => r.Type == TitleTypes.Movie && r.Catalog == "top" && r.Genre == null).Max(r => r.Skip);
            Assert.InRange(DeepTop(today), 100, 250);
            Assert.NotEqual(DeepTop(today), DeepTop(tomorrow));
            Assert.Contains(today, r => r.Catalog == "imdbRating" && r.Skip >= 50);
            Assert.All(DiscoveryEngine.CatalogRequests(genres, Now, 1), r => Assert.Equal(0, r.Skip));   // small runs stay small
        }

        [Fact]
        public async Task FactsCacheKeepsProfileTitlesWhenTrimming()
        {
            var store = new MemoryStore();
            var cache = new FactsCache(store);
            await cache.LoadAsync(CancellationToken.None);
            cache.Put("tt0009999", F("tt0009999", "movie", 2020, 8, new[] { "Drama" }), Now.AddDays(-10));
            for (var i = 0; i <= FactsCache.MaxEntries; i++)
            {
                var id = "tt1" + i.ToString("000000");
                cache.Put(id, F(id, "movie", 2024, 7, new[] { "Drama" }), Now);
            }
            await cache.SaveAsync(CancellationToken.None, new HashSet<string> { "tt0009999" });
            var reloaded = new FactsCache(store);
            await reloaded.LoadAsync(CancellationToken.None);
            Assert.NotNull(reloaded.Peek("tt0009999"));
        }

        // ---- sources ----

        private static DiscoveryContext Context(TasteProfile profile, Dictionary<string, Candidate> pool, IDictionary<string, TitleFacts> known) =>
            new DiscoveryContext(profile, new DiscoverySettings(), Now, pool,
                (type, id, token) => Task.FromResult(known.TryGetValue(id, out var f) ? f : null), new MemoryStore(), hasLibrary: false);

        private sealed class FakeServices : IServiceCatalog
        {
            public readonly List<string> Asked = new List<string>();
            public Func<StreamingService, IReadOnlyList<ServiceTitle>> Popular = _ => Array.Empty<ServiceTitle>();
            public Func<StreamingService, IReadOnlyList<ServiceTitle>> New = _ => Array.Empty<ServiceTitle>();

            public Task<ServicePage> GetTitlesAsync(StreamingService service, MediaType? type, string genre, int skip, int count, CancellationToken token)
            {
                lock (Asked) Asked.Add(service.Id + ":popular");
                return Task.FromResult(new ServicePage { Titles = Popular(service) });
            }

            public Task<IReadOnlyList<ServiceTitle>> GetNewAsync(StreamingService service, DateTime today, int maxDays, int count, CancellationToken token)
            {
                lock (Asked) Asked.Add(service.Id + ":new");
                return Task.FromResult(New(service));
            }
        }

        private static ServiceTitle T(string id, MediaType type) => new ServiceTitle { Meta = new MetaSummary { Id = id, Type = type, Name = id } };

        [Fact]
        public async Task StreamingServicesAddPopularAndNewTitlesWithinBudget()
        {
            var known = new Dictionary<string, TitleFacts>
            {
                ["tt0004001"] = F("tt0004001", "series", 2026, 7.9, new[] { "Drama" }),
                ["tt0004002"] = F("tt0004002", "movie", 2026, 7.2, new[] { "Thriller" }),
                ["tt0004003"] = F("tt0004003", "movie", 2025, 7.0, new[] { "Comedy" }),
                ["tt0004004"] = F("tt0004004", "series", 2025, 8.1, new[] { "Drama" }),
                ["tt0004100"] = F("tt0004100", "movie", 2024, 8, new[] { "Drama" }),
            };
            var services = new[]
            {
                new StreamingService { Id = "nfx", Name = "Netflix" },
                new StreamingService { Id = "atp", Name = "Apple TV" },
                new StreamingService { Id = StreamingServicesSource.AnimeServiceId, Name = "Crunchyroll" },
            };
            var fake = new FakeServices
            {
                New = s => s.Id == "nfx" ? new[] { T("tt0004001", MediaType.Series), T("tt0004002", MediaType.Movie), T("kitsu:9", MediaType.Series) } : (IReadOnlyList<ServiceTitle>)Array.Empty<ServiceTitle>(),
                Popular = s => s.Id == "nfx" ? new[] { T("tt0004002", MediaType.Movie), T("tt0004003", MediaType.Movie) }
                    : s.Id == "atp" ? new[] { T("tt0004004", MediaType.Series) } : (IReadOnlyList<ServiceTitle>)Array.Empty<ServiceTitle>(),
            };
            var profile = Profile(new DiscoverySettings(), new[] { ("tt0004100", FeedbackKinds.ThumbsUp) }, known);   // no anime taste
            var pool = new Dictionary<string, Candidate>();
            await new StreamingServicesSource(fake, services).CollectAsync(Context(profile, pool, known), CancellationToken.None);

            Assert.Equal(new[] { "tt0004001", "tt0004002", "tt0004003", "tt0004004" }, pool.Keys.OrderBy(k => k, StringComparer.Ordinal));
            Assert.True(pool["tt0004001"].TrustedNew);
            Assert.Equal("Netflix", pool["tt0004001"].Sources["service:nfx:new"].Label);
            Assert.True(pool["tt0004002"].Sources.ContainsKey("service:nfx:new") && pool["tt0004002"].Sources.ContainsKey("service:nfx:popular"));
            Assert.False(pool["tt0004004"].TrustedNew);
            Assert.DoesNotContain(fake.Asked, a => a.StartsWith("cru", StringComparison.Ordinal));   // anime service only for anime fans

            var small = new Dictionary<string, Candidate>();
            await new StreamingServicesSource(fake, services) { MaxTitles = 2 }.CollectAsync(Context(profile, small, known), CancellationToken.None);
            Assert.Equal(2, small.Count);
        }

        [Fact]
        public void StreamingServicesRotateDayByDay()
        {
            var days = Enumerable.Range(0, 3).Select(d => StreamingServicesSource.ForDay(StreamingServices.All, Now.AddDays(d), 3).Select(s => s.Id).ToList()).ToList();
            Assert.NotEqual(days[0], days[1]);
            Assert.Equal(StreamingServices.All.Count, days.SelectMany(d => d).Distinct().Count());
        }

        /// Answers by the first route whose key the URL contains; 404 otherwise. Records every URL.
        private sealed class Routes : HttpMessageHandler
        {
            public readonly List<(string Key, string Json)> Map = new List<(string, string)>();
            public readonly List<string> Seen = new List<string>();
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                var url = request.RequestUri.ToString();
                lock (Seen) Seen.Add(url);
                var hit = Map.FirstOrDefault(r => url.Contains(r.Key));
                return Task.FromResult(hit.Json == null
                    ? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") }
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(hit.Json, Encoding.UTF8, "application/json") });
            }
        }

        [Fact]
        public async Task InstalledCatalogAddonsAddBrowsableImdbTitles()
        {
            var manifest = JObject.Parse(@"{""id"":""org.example.lists"",""name"":""Lists"",""resources"":[""catalog""],""types"":[""movie"",""series""],
                ""catalogs"":[{""type"":""movie"",""id"":""popular"",""name"":""Popular""},
                              {""type"":""series"",""id"":""search-only"",""name"":""Search"",""extra"":[{""name"":""search"",""isRequired"":true}]},
                              {""type"":""anime"",""id"":""weird"",""name"":""Anime""}]}");
            var lists = AddonManifestParser.Parse(manifest, "https://lists.example.org/abc/manifest.json");
            var cinemeta = new AddonDescriptor { Id = AddonRegistry.CinemetaId, Name = "Cinemeta", TransportUrl = "https://v3-cinemeta.strem.io/manifest.json", Resources = new[] { "catalog", "meta" } };
            var bare = new AddonDescriptor { Id = "org.example.bare", Name = "Bare", TransportUrl = "https://bare.example.org/manifest.json", Resources = new[] { "catalog" } };
            var streams = new AddonDescriptor { Id = "org.example.streams", Name = "Streams", TransportUrl = "https://streams.example.org/manifest.json", Resources = new[] { "stream" } };
            IReadOnlyList<AddonDescriptor> addons = new[] { lists, cinemeta, bare, streams };
            Task<IReadOnlyList<CatalogDescriptor>> CatalogsOf(AddonDescriptor a, CancellationToken t) => Task.FromResult<IReadOnlyList<CatalogDescriptor>>(
                a.Id == "org.example.bare" ? new[] { new CatalogDescriptor { AddonId = a.Id, Type = "series", Id = "top", Name = "Top" } } : Array.Empty<CatalogDescriptor>());

            var http = new Routes();
            http.Map.Add(("lists.example.org/abc/catalog/movie/popular.json", @"{""metas"":[{""id"":""tt0005001"",""type"":""movie""},
                {""id"":""x:1"",""imdb_id"":""tt0005002"",""type"":""movie""},{""id"":""x:2"",""type"":""movie""}]}"));
            http.Map.Add(("bare.example.org/catalog/series/top.json", @"{""metas"":[{""id"":""tt0005003"",""type"":""series""}]}"));
            var known = new Dictionary<string, TitleFacts>
            {
                ["tt0005001"] = F("tt0005001", "movie", 2025, 7.6, new[] { "Drama" }),
                ["tt0005002"] = F("tt0005002", "movie", 2025, 7.1, new[] { "Comedy" }),
                ["tt0005003"] = F("tt0005003", "series", 2024, 8.0, new[] { "Crime" }),
            };
            var profile = Profile(new DiscoverySettings(), Array.Empty<(string, string)>(), known);
            var pool = new Dictionary<string, Candidate>();
            var source = new InstalledCatalogsSource(new AddonHttp(http), _ => Task.FromResult(addons), CatalogsOf);
            await source.CollectAsync(Context(profile, pool, known), CancellationToken.None);

            Assert.Equal(new[] { "tt0005001", "tt0005002", "tt0005003" }, pool.Keys.OrderBy(k => k, StringComparer.Ordinal));
            Assert.Equal("Popular", pool["tt0005001"].Sources["installed:org.example.lists:popular"].Label);
            Assert.True(pool["tt0005003"].Sources.ContainsKey("installed:org.example.bare:top"));
            Assert.DoesNotContain(http.Seen, u => u.Contains("cinemeta") || u.Contains("search-only") || u.Contains("weird") || u.Contains("streams.example.org"));

            http.Seen.Clear();
            var capped = new InstalledCatalogsSource(new AddonHttp(http), _ => Task.FromResult(addons), CatalogsOf) { MaxCatalogs = 1 };
            await capped.CollectAsync(Context(profile, new Dictionary<string, Candidate>(), known), CancellationToken.None);
            Assert.Single(http.Seen);
        }
    }
}
