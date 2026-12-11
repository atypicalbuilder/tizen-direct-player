// Discovery engine on the TV: builds the taste profile from the TV's own data, gathers candidates from online
// catalogs, filters and scores them with explicit rules, checks the shown titles are playable, and writes the rows
// into the recommendations snapshot (so the last good feed renders at launch, offline and with the Mac asleep).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ru7100.Core.Api;

namespace Ru7100.Core.Discovery
{
    /// Where the engine reads the viewer's data. Each function may be null (that input is skipped).
    public sealed class DiscoveryInputs
    {
        public Func<CancellationToken, Task<IReadOnlyList<FeedbackEvent>>> Feedback { get; set; }
        public Func<CancellationToken, Task<IReadOnlyList<LibraryFact>>> Library { get; set; }
        public Func<CancellationToken, Task<IReadOnlyList<NetflixSeedTitle>>> NetflixSeed { get; set; }
        /// Whether the title (movie id or series S1E1/first-new-episode id) has a stream the TV accepts.
        /// null = could not tell (network error); such titles are shown.
        public Func<TitleFacts, string, CancellationToken, Task<bool?>> Playable { get; set; }
    }

    public sealed class DiscoveryReport
    {
        public string GeneratedAt { get; set; }
        internal long FeedbackThrough { get; set; }
        public double Seconds { get; set; }
        public int ProfileTitles { get; set; }
        public int Positive { get; set; }
        public int Negative { get; set; }
        public double NetflixFactor { get; set; }
        public int InAppTitles { get; set; }
        public Dictionary<string, int> Coverage { get; set; }
        public List<string> TopGenres { get; set; }
        public List<string> DislikedGenres { get; set; }
        public List<string> TopPeople { get; set; }
        public List<string> TopCountries { get; set; }
        public List<string> Seeds { get; set; }
        public List<string> DislikedFranchises { get; set; }
        public int Candidates { get; set; }
        public int Eligible { get; set; }
        public Dictionary<string, int> Filtered { get; set; }
        public Dictionary<string, int> Rows { get; set; }
        public Dictionary<string, int> Playability { get; set; }
        public List<string> Errors { get; set; }
        public int TotalItems { get; set; }
        /// Seeds and genres that got rows this run (they rotate across days), and how many eligible titles carried
        /// impression fatigue.
        public List<string> RowSeeds { get; set; }
        public List<string> RowGenres { get; set; }
        public int Fatigued { get; set; }
    }

    public sealed class DiscoveryEngine
    {
        public const string SnapshotSource = "tv/discovery";
        private readonly IDiscoveryCatalog catalog;
        private readonly IKeyValueStore store;
        private readonly IRecommendationsStore output;
        private readonly DiscoveryInputs inputs;
        private readonly Func<DateTimeOffset> now;
        private readonly Action<string> log;
        public DiscoverySettings Settings { get; }
        public int MaxFactLookups { get; set; } = 300;
        public int MaxPlayabilityChecks { get; set; } = 140;
        public int Concurrency { get; set; } = 4;
        public int CatalogPages { get; set; } = 2;
        /// The viewer's strongest genres whose popular lists are gathered.
        public int GatherGenres { get; set; } = 5;
        /// True while playback starts or runs: the engine waits between requests so it never competes with a start.
        public Func<bool> Busy { get; set; }
        /// How often a waiting refresh looks at Busy again.
        public TimeSpan BusyPoll { get; set; } = TimeSpan.FromSeconds(2);
        /// Sources beside Cinemeta (catalog add-ons, TVmaze, TMDB), run in order after the Cinemeta lists.
        public IList<IDiscoverySource> Sources { get; } = new List<IDiscoverySource>();

        public DiscoveryEngine(IDiscoveryCatalog catalog, IKeyValueStore store, IRecommendationsStore output, DiscoveryInputs inputs,
            Func<DateTimeOffset> now = null, DiscoverySettings settings = null, Action<string> log = null)
        {
            this.catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
            this.store = store ?? throw new ArgumentNullException(nameof(store));
            this.output = output;
            this.inputs = inputs ?? new DiscoveryInputs();
            this.now = now ?? (() => DateTimeOffset.UtcNow);
            Settings = settings ?? new DiscoverySettings();
            this.log = log ?? (_ => { });
        }

        public async Task<(IReadOnlyList<RecommendationRow> Rows, DiscoveryReport Report)> RefreshAsync(CancellationToken token)
        {
            var watch = Stopwatch.StartNew();
            var at = now();
            var errors = new List<string>();
            var facts = new FactsCache(store);
            var verdicts = new PlayabilityCache(store);
            await facts.LoadAsync(token).ConfigureAwait(false);
            await verdicts.LoadAsync(token).ConfigureAwait(false);
            var impressions = await ImpressionHistory.LoadAsync(store, Settings, token).ConfigureAwait(false);

            // 1. Taste profile from the TV's own data.
            var builder = new ProfileBuilder(Settings, at);
            builder.AddNetflixSeed(await Read(inputs.NetflixSeed, "netflix seed", errors, token).ConfigureAwait(false));
            builder.AddLibrary(await Read(inputs.Library, "library", errors, token).ConfigureAwait(false));
            var feedback = await Read(inputs.Feedback, "feedback", errors, token).ConfigureAwait(false);
            builder.AddFeedback(feedback);
            var profile = builder.Finish();
            log("discovery: profile " + profile.Titles.Count + " titles (" + watch.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s)");

            // 2. Facts for the profile titles (people, countries, genres), cached for two weeks. Each run fetches at most
            //    MaxFactLookups uncached titles, strongest first, so a large history is covered over a few runs.
            var history = profile.RankedTitles().Where(s => s.Weight != 0).ToList();
            await FillFactsAsync(history.Select(s => (s.Id, s.Type)), facts, at, errors, token).ConfigureAwait(false);
            profile.ComputeAffinities(id => facts.Peek(id));
            log("discovery: facts for " + profile.Meta.Count + " of " + history.Count + " profile titles (" + watch.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s)");

            // 3. Candidates from online catalogs, then the other sources.
            var pool = await GatherAsync(profile, at, errors, token).ConfigureAwait(false);
            var context = new DiscoveryContext(profile, Settings, at, pool, async (type, id, t) =>
            {
                lock (facts) { if (facts.TryGet(id, at, out var known)) return known; }
                TitleFacts found = null;
                try { found = await catalog.GetFactsAsync(type, id, t).ConfigureAwait(false); }
                catch (Exception) when (!t.IsCancellationRequested) { return null; }
                lock (facts) facts.Put(id, found, at);
                return found;
            }, store, inputs.Library != null, Busy, BusyPoll);
            foreach (var source in Sources)
            {
                try { await source.CollectAsync(context, token).ConfigureAwait(false); }
                catch (Exception e) when (!token.IsCancellationRequested) { errors.Add(source.Name + ": " + e.Message); }
            }
            errors.AddRange(context.Errors);
            foreach (var c in pool.Values) if (facts.Peek(c.Id) == null) facts.Put(c.Id, c.Facts, at);
            var genreCounts = pool.Values.SelectMany(c => c.Facts.Genres).GroupBy(g => g).ToDictionary(g => g.Key, g => g.Count());
            profile.CalibrateGenres(genreCounts);
            log("discovery: " + pool.Count + " candidates (" + watch.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s)");

            // 4. Filter and score (with impression fatigue, the daily offset and the pool's genre rarity).
            var ranker = new Ranker(profile, Settings, at, impressions, genreCounts, pool.Count);
            var filtered = new Dictionary<string, int>();
            var eligible = new List<Scored>();
            var inSourceRows = new HashSet<string>(context.Rows.SelectMany(r => r.Items).Select(i => i.Id), StringComparer.Ordinal);
            foreach (var c in pool.Values)
            {
                if (inSourceRows.Contains(c.Id)) continue;
                var reason = ranker.Filter(c);
                if (reason != null) { Ranker.Bump(filtered, reason); continue; }
                eligible.Add(ranker.Score(c));
            }

            // 5. Rows, with playability settled in passes: pick, check the picks, pick again without the unplayable.
            var playability = new Dictionary<string, int>();
            var animeShare = context.AnimeShare();
            var checksLeft = inputs.Playable == null ? 0 : MaxPlayabilityChecks;
            var unknown = new HashSet<string>(StringComparer.Ordinal);   // checks that could not tell: shown, not cached
            List<RecommendationRow> rows = null;
            RowBuilder rowBuilder = null;
            for (var pass = 0; pass < 3; pass++)
            {
                var last = pass == 2;
                rowBuilder = new RowBuilder(profile, ranker, Settings, at, animeShare, item =>
                {
                    var v = verdicts.Get(item.Id, at);
                    if (v == false) return false;
                    return v == true || unknown.Contains(item.Id) || !last || inputs.Playable == null;   // unchecked titles only fill the final pass when nothing can check
                }, impressions);
                rows = rowBuilder.Build(eligible);
                if (inputs.Playable == null) break;
                var unchecked_ = rows.SelectMany(r => r.Items).Select(i => i.Id).Where(id => verdicts.Get(id, at) == null && !unknown.Contains(id)).Distinct().ToList();
                if (unchecked_.Count == 0 || last) break;
                var batch = unchecked_.Take(checksLeft).ToList();
                checksLeft -= batch.Count;
                var byId = eligible.ToDictionary(e => e.Id);
                await CheckAsync(batch.Select(id => byId[id].Facts), verdicts, unknown, playability, at, token).ConfigureAwait(false);
                if (checksLeft <= 0) { pass = 1; }   // budget spent: go straight to the final pass
            }
            foreach (var p in rowBuilder.Rejected) filtered[p.Key] = (filtered.TryGetValue(p.Key, out var n) ? n : 0) + p.Value;

            var sourceRowIds = new HashSet<string>(context.Rows.Select(r => r.Id), StringComparer.Ordinal);
            rows = Clean(context.Rows.Concat(rows).ToList());
            // Remember what the ranked rows showed (the first cards of each), so later runs rotate.
            var shown = rows.Where(r => !sourceRowIds.Contains(r.Id))
                .SelectMany(r => r.Items.Take(Math.Max(1, Settings.ImpressionVisibleItems))).Select(i => i.Id).ToList();
            impressions.Record(shown, rowBuilder.UsedSeeds, rowBuilder.UsedGenres, at);
            await impressions.SaveAsync(store, at, token).ConfigureAwait(false);
            await facts.SaveAsync(token, new HashSet<string>(profile.Titles.Keys, StringComparer.Ordinal)).ConfigureAwait(false);
            await verdicts.SaveAsync(at, token).ConfigureAwait(false);
            var report = new DiscoveryReport
            {
                GeneratedAt = at.ToString("o", CultureInfo.InvariantCulture),
                FeedbackThrough = feedback.Select(e => e?.Sequence ?? 0).DefaultIfEmpty(0).Max(),
                Seconds = Math.Round(watch.Elapsed.TotalSeconds, 1),
                ProfileTitles = profile.Titles.Count,
                Positive = profile.Titles.Values.Count(s => s.Weight > 0),
                Negative = profile.Titles.Values.Count(s => s.Weight < 0),
                NetflixFactor = Math.Round(profile.NetflixFactor, 3),
                InAppTitles = profile.InAppTitles,
                Coverage = profile.Coverage.ToDictionary(p => p.Key, p => p.Value),
                TopGenres = profile.TopFeatures("genre", 8).ToList(),
                DislikedGenres = profile.TopFeatures("genre", 3, positive: false).ToList(),
                TopPeople = profile.TopFeatures("person", 8).ToList(),
                TopCountries = profile.TopFeatures("country", 4).ToList(),
                Seeds = profile.Seeds(Settings.BecauseRows * 2, Settings.SeedMinWeight).Select(s => s.Name).ToList(),
                DislikedFranchises = profile.DislikedFranchises.Take(8).ToList(),
                Candidates = pool.Count,
                Eligible = eligible.Count,
                Filtered = filtered,
                Rows = rows.ToDictionary(r => r.Id, r => r.Items.Count),
                Playability = playability,
                Errors = errors,
                TotalItems = rows.Sum(r => r.Items.Count),
                RowSeeds = rowBuilder.UsedSeeds.ToList(),
                RowGenres = rowBuilder.UsedGenres.ToList(),
                Fatigued = eligible.Count(e => e.Parts.ContainsKey("fatigue")),
            };
            await StoreJson.WriteAsync(store, DiscoveryKeys.Report, report, token).ConfigureAwait(false);
            if (output != null && rows.Count > 0)
            {
                await output.ReplaceAsync(new RecommendationSnapshot
                {
                    GeneratedAt = report.GeneratedAt, Source = SnapshotSource, Rows = rows,
                }, null, token).ConfigureAwait(false);
            }
            log("discovery: " + rows.Count + " rows, " + report.TotalItems + " titles from " + pool.Count + " candidates in " + report.Seconds + " s"
                + (errors.Count > 0 ? " (" + errors.Count + " errors)" : ""));
            return (rows, report);
        }

        private async Task<IReadOnlyList<T>> Read<T>(Func<CancellationToken, Task<IReadOnlyList<T>>> source, string what, List<string> errors, CancellationToken token)
        {
            if (source == null) return Array.Empty<T>();
            try { return await source(token).ConfigureAwait(false) ?? (IReadOnlyList<T>)Array.Empty<T>(); }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                errors.Add(what + ": " + e.Message);
                return Array.Empty<T>();
            }
        }

        private async Task FillFactsAsync(IEnumerable<(string Id, string Type)> titles, FactsCache facts, DateTimeOffset at, List<string> errors, CancellationToken token)
        {
            var missing = titles.Where(t => CinemetaFacts.IsImdbId(t.Id) && !facts.TryGet(t.Id, at, out _)).Take(MaxFactLookups).ToList();
            var failures = 0;
            await ForEachAsync(missing, async t =>
            {
                TitleFacts found = null;
                var types = TitleTypes.IsKnown(t.Type) ? new[] { t.Type } : new[] { TitleTypes.Movie, TitleTypes.Series };
                try
                {
                    foreach (var type in types)
                    {
                        found = await catalog.GetFactsAsync(type, t.Id, token).ConfigureAwait(false);
                        if (found != null) break;
                    }
                    lock (facts) facts.Put(t.Id, found, at);
                }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    Interlocked.Increment(ref failures);
                }
            }, token).ConfigureAwait(false);
            if (failures > 0) errors.Add("facts: " + failures + " lookups failed");
        }

        /// The Cinemeta requests of one refresh: popular and top-rated lists (plus a deeper page of each that changes
        /// with the day, so ranks ~100-300 and older acclaimed titles enter the pool over a few days), this and last
        /// year's lists, and popular titles in the viewer's strongest genres. Deeper pages only when CatalogPages >= 2.
        internal static List<(string Type, string Catalog, string Genre, int Skip, string Key)> CatalogRequests(
            IReadOnlyList<string> genres, DateTimeOffset at, int catalogPages)
        {
            var requests = new List<(string Type, string Catalog, string Genre, int Skip, string Key)>();
            var day = at.UtcDateTime.DayOfYear;
            foreach (var type in new[] { TitleTypes.Movie, TitleTypes.Series })
            {
                for (var page = 0; page < catalogPages; page++) requests.Add((type, "top", null, page * 50, "cinemeta:top:" + type));
                if (catalogPages >= 2) requests.Add((type, "top", null, (catalogPages + day % 4) * 50, "cinemeta:top:" + type));
                requests.Add((type, "imdbRating", null, 0, "cinemeta:rating:" + type));
                if (catalogPages >= 2) requests.Add((type, "imdbRating", null, (1 + day % 3) * 50, "cinemeta:rating:" + type));
                for (var y = 0; y < 2; y++)
                {
                    var year = (at.Year - y).ToString(CultureInfo.InvariantCulture);
                    requests.Add((type, "year", year, 0, "cinemeta:year:" + type));
                }
                foreach (var genre in genres ?? Array.Empty<string>())
                    requests.Add((type, "top", genre, 0, "cinemeta:genre:" + type));
            }
            return requests;
        }

        private async Task<Dictionary<string, Candidate>> GatherAsync(TasteProfile profile, DateTimeOffset at, List<string> errors, CancellationToken token)
        {
            var requests = CatalogRequests(profile.TopFeatures("genre", Math.Max(0, GatherGenres)), at, CatalogPages);
            var pool = new Dictionary<string, Candidate>(StringComparer.Ordinal);
            var failures = new List<string>();
            await ForEachAsync(requests, async r =>
            {
                try
                {
                    var list = await catalog.GetCatalogAsync(r.Type, r.Catalog, r.Genre, r.Skip, token).ConfigureAwait(false);
                    lock (pool)
                    {
                        for (var i = 0; i < list.Count; i++)
                        {
                            var f = list[i];
                            if (!pool.TryGetValue(f.Id, out var c)) pool[f.Id] = c = new Candidate(f);
                            c.AddSource(r.Key, r.Skip + i);
                        }
                    }
                }
                catch (Exception e) when (!token.IsCancellationRequested)
                {
                    lock (failures) failures.Add(r.Catalog + "/" + r.Type + (r.Genre != null ? "/" + r.Genre : "") + ": " + e.Message);
                }
            }, token).ConfigureAwait(false);
            errors.AddRange(failures.Take(5));
            return pool;
        }

        private async Task CheckAsync(IEnumerable<TitleFacts> titles, PlayabilityCache verdicts, HashSet<string> unknown, Dictionary<string, int> counts, DateTimeOffset at, CancellationToken token)
        {
            await ForEachAsync(titles.ToList(), async t =>
            {
                var videoId = t.Type == TitleTypes.Series ? t.Id + ":1:1" : t.Id;
                bool? ok;
                try { ok = await inputs.Playable(t, videoId, token).ConfigureAwait(false); }
                catch (Exception) when (!token.IsCancellationRequested) { ok = null; }
                lock (verdicts)
                {
                    var key = ok == null ? "unknown" : ok.Value ? "playable" : "unplayable";
                    counts[key] = (counts.TryGetValue(key, out var n) ? n : 0) + 1;
                    if (ok != null) verdicts.Put(t.Id, ok.Value, at);
                    else unknown.Add(t.Id);
                }
            }, token).ConfigureAwait(false);
        }

        private async Task ForEachAsync<T>(IReadOnlyList<T> items, Func<T, Task> work, CancellationToken token)
        {
            using (var gate = new SemaphoreSlim(Math.Max(1, Concurrency)))
            {
                var tasks = items.Select(async item =>
                {
                    await gate.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        while (Busy != null && Busy()) await Task.Delay(BusyPoll, token).ConfigureAwait(false);
                        await work(item).ConfigureAwait(false);
                    }
                    finally { gate.Release(); }
                }).ToList();
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
        }

        /// Snapshot limits (recommendations.set rules): slug ids, short titles and reasons, at most 20 rows / 300 items.
        private static List<RecommendationRow> Clean(List<RecommendationRow> rows)
        {
            var result = new List<RecommendationRow>();
            var total = 0;
            foreach (var row in rows.Take(RecommendationLimits.MaxRows))
            {
                var items = row.Items.Take(Math.Min(RecommendationLimits.MaxItemsPerRow, RecommendationLimits.MaxItems - total)).Select(i => new RecommendationItem
                {
                    Id = i.Id, Type = i.Type, Name = Cut(i.Name, RecommendationLimits.MaxName),
                    Poster = i.Poster != null && i.Poster.Length <= RecommendationLimits.MaxUrl ? i.Poster : null,
                    Reason = Cut(i.Reason, RecommendationLimits.MaxReason), Score = i.Score,
                    ReasonKey = Key(i.ReasonKey, i.ReasonArgs), ReasonArgs = Key(i.ReasonKey, i.ReasonArgs) == null ? null : Args(i.ReasonArgs),
                }).ToList();
                if (items.Count == 0) continue;
                total += items.Count;
                result.Add(new RecommendationRow { Id = Cut(row.Id, 40), Title = Cut(row.Title, RecommendationLimits.MaxTitle),
                    TitleKey = Key(row.TitleKey, row.TitleArgs), TitleArgs = Key(row.TitleKey, row.TitleArgs) == null ? null : Args(row.TitleArgs), Items = items });
            }
            return result;
        }

        private static string Cut(string s, int max) => s == null || s.Length <= max ? s : s.Substring(0, max - 1).TrimEnd() + "…";

        // Translation keys within the API's limits, so a snapshot read back through recommendations.set passes: a key
        // that does not fit (or has too many arguments) is dropped and the English text is shown instead.
        private static string Key(string key, string[] args) =>
            key == null || key.Length > RecommendationLimits.MaxKey || (args?.Length ?? 0) > RecommendationLimits.MaxArgs ? null : key;

        private static string[] Args(string[] args) =>
            args?.Select(a => Cut(a ?? "", RecommendationLimits.MaxArg)).ToArray();
    }
}
