// Extra discovery sources beside Cinemeta: Stremio catalog add-ons (anime from Kitsu by default), TVmaze updates for
// the viewer's shows, and TMDB related titles when the viewer supplies a key. Each source runs on its own; a failing
// source is reported and the others continue. Every candidate ends up with Cinemeta facts, so ranking is uniform.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Ru7100.Core.Addons;
using Ru7100.Core.Api;
using Tr = Ru7100.Core.Ui.Tr;

namespace Ru7100.Core.Discovery
{
    /// What a source sees and adds to during one refresh.
    public sealed class DiscoveryContext
    {
        private readonly Dictionary<string, Candidate> pool;
        private readonly Func<string, string, CancellationToken, Task<TitleFacts>> factsFor;

        private readonly Func<bool> busy;
        private readonly TimeSpan busyPoll;

        internal DiscoveryContext(TasteProfile profile, DiscoverySettings settings, DateTimeOffset now, Dictionary<string, Candidate> pool,
            Func<string, string, CancellationToken, Task<TitleFacts>> factsFor, IKeyValueStore store, bool hasLibrary,
            Func<bool> busy = null, TimeSpan busyPoll = default(TimeSpan))
        {
            this.busy = busy;
            this.busyPoll = busyPoll > TimeSpan.Zero ? busyPoll : TimeSpan.FromSeconds(2);
            Profile = profile;
            Settings = settings;
            Now = now;
            this.pool = pool;
            this.factsFor = factsFor;
            Store = store;
            HasLibrary = hasLibrary;
        }

        public TasteProfile Profile { get; }
        public DiscoverySettings Settings { get; }
        public DateTimeOffset Now { get; }
        public IKeyValueStore Store { get; }
        /// The library is an input: its shows get Home's own "New episodes" row, so sources may skip them.
        public bool HasLibrary { get; }
        public List<string> Errors { get; } = new List<string>();
        /// Rows a source builds itself (e.g. updates for the viewer's shows), shown before the ranked rows.
        public List<RecommendationRow> Rows { get; } = new List<RecommendationRow>();

        public Candidate Add(TitleFacts facts, string source, int rank, string label = null, bool trustedNew = false)
        {
            if (facts?.Id == null) return null;
            lock (pool)
            {
                if (!pool.TryGetValue(facts.Id, out var c)) pool[facts.Id] = c = new Candidate(facts);
                c.AddSource(source, rank, label, trustedNew);
                return c;
            }
        }

        /// Cinemeta facts for an IMDb id (cached two weeks), or null. Waits while playback starts or runs.
        public async Task<TitleFacts> FactsAsync(string type, string id, CancellationToken token)
        {
            await WaitIfBusyAsync(token).ConfigureAwait(false);
            return await factsFor(type, id, token).ConfigureAwait(false);
        }

        /// Sources call this before each request: a refresh never competes with a playback start for the network.
        public async Task WaitIfBusyAsync(CancellationToken token)
        {
            while (busy != null && busy()) await Task.Delay(busyPoll, token).ConfigureAwait(false);
        }

        /// Share of the viewer's positive taste that is anime (0..1).
        public double AnimeShare()
        {
            double anime = 0, total = 0;
            foreach (var s in Profile.Titles.Values)
            {
                if (s.Weight <= 0 || !Profile.Meta.TryGetValue(s.Id, out var m)) continue;
                total += s.Weight;
                if (LanguageClass.IsAnime(m)) anime += s.Weight;
            }
            return total <= 0 ? 0 : anime / total;
        }
    }

    public interface IDiscoverySource
    {
        string Name { get; }
        Task CollectAsync(DiscoveryContext context, CancellationToken token);
    }

    /// Keys the viewer supplies for optional sources. Stored on the TV; never in the repository.
    public sealed class DiscoveryApiKeys
    {
        public string TmdbApiKey { get; set; }        // TMDB v3 key
        public string TmdbReadToken { get; set; }     // or TMDB v4 read token
        public bool HasTmdb => !string.IsNullOrWhiteSpace(TmdbApiKey) || !string.IsNullOrWhiteSpace(TmdbReadToken);

        public static async Task<DiscoveryApiKeys> LoadAsync(IKeyValueStore store, CancellationToken token) =>
            await StoreJson.ReadAsync<DiscoveryApiKeys>(store, DiscoveryKeys.ApiKeys, token).ConfigureAwait(false) ?? new DiscoveryApiKeys();

        public static Task SaveAsync(IKeyValueStore store, DiscoveryApiKeys keys, CancellationToken token) =>
            StoreJson.WriteAsync(store, DiscoveryKeys.ApiKeys, keys ?? new DiscoveryApiKeys(), token);
    }

    // ---------------------------------------------------------------- Stremio catalog add-ons

    /// One catalog of a Stremio add-on, e.g. Kitsu's "airing now" anime list.
    public sealed class AddonCatalogRef
    {
        public string BaseUrl { get; set; }        // manifest URL without /manifest.json
        public string Type { get; set; }           // catalog type as the add-on names it ("anime", "series", ...)
        public string Id { get; set; }
        public string Label { get; set; }          // "Airing now"
        public bool TrustedNew { get; set; }
    }

    /// Titles from Stremio catalog add-ons. Entries need an IMDb id (`tt…` id or `imdb_id`); add-ons that only use
    /// their own ids (kitsu:, tmdb:) without one are skipped, since playback and feedback key on IMDb ids.
    public sealed class AddonCatalogSource : IDiscoverySource
    {
        public const string KitsuBase = "https://anime-kitsu.strem.fun";
        private readonly AddonHttp http;
        private readonly IReadOnlyList<AddonCatalogRef> catalogs;
        private readonly Func<DiscoveryContext, bool> when;

        public AddonCatalogSource(string name, AddonHttp http, IReadOnlyList<AddonCatalogRef> catalogs, Func<DiscoveryContext, bool> when = null)
        {
            Name = name;
            this.http = http ?? throw new ArgumentNullException(nameof(http));
            this.catalogs = catalogs ?? Array.Empty<AddonCatalogRef>();
            this.when = when;
        }

        public string Name { get; }
        public int MaxPerCatalog { get; set; } = 40;

        /// Anime from the Kitsu catalog add-on, used when anime is part of the viewer's taste.
        public static AddonCatalogSource KitsuAnime(AddonHttp http, double minShare = 0.08) => new AddonCatalogSource("anime", http, new[]
        {
            new AddonCatalogRef { BaseUrl = KitsuBase, Type = "anime", Id = "kitsu-anime-airing", Label = "Airing now", TrustedNew = true },
            new AddonCatalogRef { BaseUrl = KitsuBase, Type = "anime", Id = "kitsu-anime-trending" },
            new AddonCatalogRef { BaseUrl = KitsuBase, Type = "anime", Id = "kitsu-anime-popular" },
        }, ctx => ctx.AnimeShare() >= minShare);

        public async Task CollectAsync(DiscoveryContext ctx, CancellationToken token)
        {
            if (when != null && !when(ctx)) return;
            foreach (var catalog in catalogs)
            {
                JObject json;
                await ctx.WaitIfBusyAsync(token).ConfigureAwait(false);
                try { json = await http.GetJsonAsync(catalog.BaseUrl.TrimEnd('/') + "/catalog/" + Uri.EscapeDataString(catalog.Type) + "/" + Uri.EscapeDataString(catalog.Id) + ".json", token).ConfigureAwait(false); }
                catch (Exception e) when (!token.IsCancellationRequested) { ctx.Errors.Add(Name + "/" + catalog.Id + ": " + e.Message); continue; }
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var rank = 0;
                foreach (var meta in (json?["metas"] as JArray ?? new JArray()).OfType<JObject>())
                {
                    if (seen.Count >= MaxPerCatalog) break;
                    var imdb = CinemetaFacts.IsImdbId((string)meta["id"]) ? (string)meta["id"] : (string)meta["imdb_id"];
                    if (!CinemetaFacts.IsImdbId(imdb) || !seen.Add(imdb)) continue;   // later seasons share the show's IMDb id
                    var type = TitleTypes.IsKnown((string)meta["type"]) ? (string)meta["type"]
                        : string.Equals((string)meta["animeType"], "movie", StringComparison.OrdinalIgnoreCase) ? TitleTypes.Movie : TitleTypes.Series;
                    var facts = await ctx.FactsAsync(type, imdb, token).ConfigureAwait(false);
                    if (facts == null) continue;
                    ctx.Add(facts, "addon:" + Name + ":" + catalog.Id, rank++, catalog.Label, catalog.TrustedNew);
                }
            }
        }
    }

    // ---------------------------------------------------------------- TVmaze: what's next for the viewer's shows

    /// For the shows the viewer follows (watched with a positive weight, not dropped), asks TVmaze what came out and
    /// what is coming, and builds the "Your shows" row: a new season that is out, then the next episodes and premieres.
    public sealed class TvMazeShowUpdates : IDiscoverySource
    {
        public const string RowId = "your-shows";
        public const string BaseUrl = "https://api.tvmaze.com";
        private readonly AddonHttp http;
        private readonly string baseUrl;
        private readonly Func<TimeSpan, CancellationToken, Task> delay;
        private readonly Queue<DateTime> calls = new Queue<DateTime>();   // recent request times (monotonic UTC)

        public TvMazeShowUpdates(AddonHttp http, string baseUrl = BaseUrl, Func<TimeSpan, CancellationToken, Task> delay = null)
        {
            this.http = http ?? throw new ArgumentNullException(nameof(http));
            this.baseUrl = baseUrl.TrimEnd('/');
            this.delay = delay ?? Task.Delay;
        }

        public string Name => "tvmaze";
        public int MaxShows { get; set; } = 40;
        public int AheadDays { get; set; } = 60;
        public int OutDays { get; set; } = 60;
        public static readonly TimeSpan Fresh = TimeSpan.FromHours(12);
        /// A show TVmaze does not know is asked about again after this long.
        public static readonly TimeSpan MissFresh = TimeSpan.FromDays(7);
        /// Entries for shows the viewer no longer follows are kept this long, and at most MaxCached entries in all.
        public static readonly TimeSpan KeepUnfollowed = TimeSpan.FromDays(30);
        public int MaxCached { get; set; } = 200;
        /// TVmaze allows about 20 calls per 10 s; requests are spaced to stay under this.
        public int MaxCallsPerWindow { get; set; } = 18;
        public static readonly TimeSpan CallWindow = TimeSpan.FromSeconds(10);

        public sealed class Episode
        {
            public int Season { get; set; }
            public int Number { get; set; }
            public DateTime? Airdate { get; set; }
        }

        public sealed class ShowInfo
        {
            public int TvMazeId { get; set; }
            public string Status { get; set; }       // Running, Ended, To Be Determined, In Development
            public Episode Next { get; set; }
            public Episode Previous { get; set; }
            public DateTimeOffset At { get; set; }
        }

        public async Task CollectAsync(DiscoveryContext ctx, CancellationToken token)
        {
            var shows = ctx.Profile.Titles.Values
                .Where(s => s.Type == TitleTypes.Series && s.Weight > 0 && s.Notifications && !s.Disliked && !s.NotInterested && !s.Abandoned
                    && !(ctx.HasLibrary && s.InLibrary) && ctx.Profile.Meta.ContainsKey(s.Id))
                .OrderByDescending(s => s.LastAt ?? DateTimeOffset.MinValue).ThenByDescending(s => s.Weight)
                .Take(MaxShows).ToList();
            if (shows.Count == 0) return;
            var cache = await StoreJson.ReadAsync<Dictionary<string, ShowInfo>>(ctx.Store, DiscoveryKeys.TvMaze, token).ConfigureAwait(false)
                ?? new Dictionary<string, ShowInfo>(StringComparer.Ordinal);
            var failures = 0;
            var changed = false;
            foreach (var show in shows)   // one at a time, spaced under TVmaze's rate limit
            {
                if (cache.TryGetValue(show.Id, out var known) && ctx.Now - known.At < (known.TvMazeId > 0 ? Fresh : MissFresh)) continue;
                try
                {
                    await ctx.WaitIfBusyAsync(token).ConfigureAwait(false);
                    var info = await FetchAsync(show.Id, known != null && known.TvMazeId > 0 ? known.TvMazeId : 0, ctx.Now, token).ConfigureAwait(false);
                    cache[show.Id] = info ?? Miss(ctx.Now);   // a show TVmaze does not have is remembered, not asked every run
                    changed = true;
                }
                catch (AddonRequestException e) when (e.StatusCode == 404 && !token.IsCancellationRequested)
                {
                    cache[show.Id] = Miss(ctx.Now);
                    changed = true;
                }
                catch (AddonRequestException e) when (e.StatusCode == 429 && !token.IsCancellationRequested)
                {
                    failures++;
                    break;   // rate limited even after retries: the rest waits for the next run
                }
                catch (Exception) when (!token.IsCancellationRequested) { failures++; }
            }
            if (failures > 0) ctx.Errors.Add("tvmaze: " + failures + " lookups failed");
            changed |= Prune(cache, new HashSet<string>(shows.Select(x => x.Id), StringComparer.Ordinal), ctx.Now);
            if (changed) await StoreJson.WriteAsync(ctx.Store, DiscoveryKeys.TvMaze, cache, token).ConfigureAwait(false);

            var today = ctx.Now.UtcDateTime.Date;
            var outNow = new List<(DateTime Date, RecommendationItem Item)>();
            var coming = new List<(DateTime Date, RecommendationItem Item)>();
            foreach (var show in shows)
            {
                if (!cache.TryGetValue(show.Id, out var info) || info.TvMazeId <= 0) continue;
                var facts = ctx.Profile.Meta[show.Id];
                var seen = show.LastSeason;
                var prev = info.Previous;
                // "Season N is out" only when we know which season the viewer reached.
                if (seen != null && prev?.Airdate != null && prev.Season > seen && (today - prev.Airdate.Value.Date).TotalDays <= OutDays)
                {
                    outNow.Add((prev.Airdate.Value, Item(facts, Phrase.Of(Tr.Ref("home.badge.new-season", "New Season")), show.Id + ":" + prev.Season + ":1")));
                    continue;
                }
                var next = info.Next;
                if (next?.Airdate == null) continue;
                var days = (next.Airdate.Value.Date - today).TotalDays;
                if (days < 0 || days > AheadDays) continue;
                // Badge-length labels in Home's corner-badge vocabulary ("New Season", "Next episode · Fri").
                var when = days < 1 ? Phrase.Nested(Tr.Ref("discovery.when.today", "today")) : days < 7 ? Phrase.Day(next.Airdate.Value.DayOfWeek) : Phrase.MonthDay(next.Airdate.Value);
                var text = next.Number == 1
                    ? Phrase.Of(Tr.Ref("discovery.badge.season-when", "Season {0} · {1}"), next.Season.ToString(CultureInfo.InvariantCulture), when)
                    : Phrase.Of(Tr.Ref("home.badge.next-episode-day", "Next episode · {0}"), when);
                coming.Add((next.Airdate.Value, Item(facts, text, null)));
            }
            var items = outNow.OrderByDescending(x => x.Date).Select(x => x.Item)
                .Concat(coming.OrderBy(x => x.Date).Select(x => x.Item)).ToList();
            if (items.Count > 0)
            {
                var title = Phrase.Of(Tr.Ref("discovery.row.your-shows", "Your shows: new and coming up"));
                ctx.Rows.Add(new RecommendationRow { Id = RowId, Title = title.Text, TitleKey = title.Key, Items = items });
            }
        }

        private static RecommendationItem Item(TitleFacts facts, Phrase reason, string videoId) => new RecommendationItem
        {
            Id = facts.Id, Type = TitleTypes.Series, Name = facts.Name, Poster = facts.Poster, Reason = reason.Text, ReasonKey = reason.Key, ReasonArgs = reason.Args, Score = 1,
        };

        private static ShowInfo Miss(DateTimeOffset now) => new ShowInfo { TvMazeId = -1, At = now };

        /// Drops entries for shows no longer followed once they are old, then the oldest beyond MaxCached.
        private bool Prune(Dictionary<string, ShowInfo> cache, HashSet<string> followed, DateTimeOffset now)
        {
            var drop = cache.Where(p => !followed.Contains(p.Key) && (p.Value == null || now - p.Value.At > KeepUnfollowed)).Select(p => p.Key).ToList();
            var excess = cache.Count - drop.Count - Math.Max(MaxCached, followed.Count);
            if (excess > 0)
                drop.AddRange(cache.Where(p => !followed.Contains(p.Key) && !drop.Contains(p.Key)).OrderBy(p => p.Value.At).Take(excess).Select(p => p.Key));
            foreach (var key in drop) cache.Remove(key);
            return drop.Count > 0;
        }

        /// Waits as needed so no more than MaxCallsPerWindow requests go out in any CallWindow.
        private async Task<JObject> GetAsync(string url, CancellationToken token)
        {
            var max = Math.Max(1, MaxCallsPerWindow);
            var at = DateTime.UtcNow;
            while (calls.Count > 0 && at - calls.Peek() >= CallWindow) calls.Dequeue();
            if (calls.Count >= max)
            {
                var wait = calls.Peek() + CallWindow - at;
                if (wait > TimeSpan.Zero) await delay(wait, token).ConfigureAwait(false);
                calls.Dequeue();
            }
            calls.Enqueue(DateTime.UtcNow);
            return await http.GetJsonAsync(url, token).ConfigureAwait(false);
        }

        private async Task<ShowInfo> FetchAsync(string imdbId, int tvMazeId, DateTimeOffset now, CancellationToken token)
        {
            if (tvMazeId <= 0)
            {
                var found = await GetAsync(baseUrl + "/lookup/shows?imdb=" + Uri.EscapeDataString(imdbId), token).ConfigureAwait(false);
                tvMazeId = (int?)found?["id"] ?? 0;
                if (tvMazeId <= 0) return null;
            }
            var show = await GetAsync(baseUrl + "/shows/" + tvMazeId.ToString(CultureInfo.InvariantCulture) + "?embed[]=nextepisode&embed[]=previousepisode", token).ConfigureAwait(false);
            if (show == null) return null;
            return new ShowInfo
            {
                TvMazeId = tvMazeId, Status = (string)show["status"], At = now,
                Next = ParseEpisode(show["_embedded"]?["nextepisode"]),
                Previous = ParseEpisode(show["_embedded"]?["previousepisode"]),
            };
        }

        internal static Episode ParseEpisode(JToken t)
        {
            if (!(t is JObject e)) return null;
            var season = (int?)e["season"] ?? 0;
            var number = (int?)e["number"] ?? 0;
            DateTime? date = DateTime.TryParse((string)e["airdate"], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d) ? d : (DateTime?)null;
            return season > 0 ? new Episode { Season = season, Number = number, Airdate = date } : null;
        }
    }

    // ---------------------------------------------------------------- TMDB (optional, the viewer's own key)

    /// Related titles for the viewer's strongest titles and this week's trending titles from TMDB. Off until a key is
    /// stored. TMDB ids are mapped to IMDb ids once (cached) and facts come from Cinemeta like every other candidate.
    public sealed class TmdbSource : IDiscoverySource
    {
        public const string Api = "https://api.themoviedb.org/3";
        private readonly HttpMessageHandler handler;
        private readonly Func<CancellationToken, Task<DiscoveryApiKeys>> keys;
        private readonly string api;

        public TmdbSource(Func<CancellationToken, Task<DiscoveryApiKeys>> keys, HttpMessageHandler handler = null, string api = Api)
        {
            this.keys = keys ?? throw new ArgumentNullException(nameof(keys));
            this.handler = handler;
            this.api = api.TrimEnd('/');
        }

        public string Name => "tmdb";
        public int Seeds { get; set; } = 6;
        public int PerSeed { get; set; } = 12;
        public int MaxIdLookups { get; set; } = 120;
        /// TMDB-to-IMDb ids kept in the store; past this the ones this run did not use go, oldest first.
        public int MaxCachedIds { get; set; } = 2000;

        public async Task CollectAsync(DiscoveryContext ctx, CancellationToken token)
        {
            var k = await keys(token).ConfigureAwait(false);
            if (k == null || !k.HasTmdb) return;
            var ids = await StoreJson.ReadAsync<Dictionary<string, string>>(ctx.Store, DiscoveryKeys.TmdbIds, token).ConfigureAwait(false)
                ?? new Dictionary<string, string>(StringComparer.Ordinal);   // "tv:1396" -> "tt0903747", "" when TMDB has none
            var lookups = 0;
            var used = new HashSet<string>(StringComparer.Ordinal);
            var changed = false;
            using (var client = handler == null ? new HttpClient() : new HttpClient(handler, disposeHandler: false))
            {
                client.Timeout = TimeSpan.FromSeconds(20);
                async Task<JObject> Get(string path, string query = null)
                {
                    await ctx.WaitIfBusyAsync(token).ConfigureAwait(false);
                    var url = api + "/" + path + "?" + (query != null ? query + "&" : "") + (string.IsNullOrWhiteSpace(k.TmdbApiKey) ? "" : "api_key=" + Uri.EscapeDataString(k.TmdbApiKey.Trim()));
                    using (var request = new HttpRequestMessage(HttpMethod.Get, url.TrimEnd('&', '?')))
                    {
                        if (string.IsNullOrWhiteSpace(k.TmdbApiKey)) request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + k.TmdbReadToken.Trim());
                        using (var response = await client.SendAsync(request, token).ConfigureAwait(false))
                        {
                            response.EnsureSuccessStatusCode();
                            return JObject.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
                        }
                    }
                }

                async Task<string> ImdbFor(string kind, string tmdbId)
                {
                    var key = kind + ":" + tmdbId;
                    used.Add(key);
                    if (ids.TryGetValue(key, out var known)) return known.Length > 0 ? known : null;
                    if (lookups >= MaxIdLookups) return null;
                    lookups++;
                    var external = await Get(kind + "/" + tmdbId + "/external_ids").ConfigureAwait(false);
                    var imdb = (string)external["imdb_id"];
                    ids[key] = CinemetaFacts.IsImdbId(imdb) ? imdb : "";
                    changed = true;
                    return ids[key].Length > 0 ? imdb : null;
                }

                async Task AddResults(JArray results, string kind, string source, Action<Candidate, int> link)
                {
                    var rank = 0;
                    foreach (var r in (results ?? new JArray()).OfType<JObject>())
                    {
                        var itemKind = (string)r["media_type"] ?? kind;
                        if (itemKind != "movie" && itemKind != "tv") continue;
                        var imdb = await ImdbFor(itemKind, (string)r["id"]).ConfigureAwait(false);
                        if (imdb == null) continue;
                        var facts = await ctx.FactsAsync(itemKind == "tv" ? TitleTypes.Series : TitleTypes.Movie, imdb, token).ConfigureAwait(false);
                        var c = ctx.Add(facts, source, rank);
                        if (c != null) link?.Invoke(c, rank);
                        rank++;
                    }
                }

                try
                {
                    foreach (var kind in new[] { "movie", "tv" })
                        await AddResults((await Get("trending/" + kind + "/week").ConfigureAwait(false))["results"] as JArray, kind, "tmdb:trending:" + kind, null).ConfigureAwait(false);
                    foreach (var seed in ctx.Profile.Seeds(Seeds, ctx.Settings.SeedMinWeight))
                    {
                        var found = await Get("find/" + seed.Id, "external_source=imdb_id").ConfigureAwait(false);
                        var kind = seed.Type == TitleTypes.Series ? "tv" : "movie";
                        var hit = (found[kind == "tv" ? "tv_results" : "movie_results"] as JArray)?.FirstOrDefault();
                        var tmdbId = (string)hit?["id"];
                        if (tmdbId == null) continue;
                        var seedKey = kind + ":" + tmdbId;
                        used.Add(seedKey);
                        if (!ids.TryGetValue(seedKey, out var mapped) || mapped != seed.Id) { ids[seedKey] = seed.Id; changed = true; }
                        var related = await Get(kind + "/" + tmdbId + "/recommendations").ConfigureAwait(false);
                        var results = new JArray((related["results"] as JArray ?? new JArray()).Take(PerSeed));
                        await AddResults(results, kind, "tmdb:related", (c, rank) => c.LinkSeed(seed.Id, Math.Max(0.5, 0.95 - rank * 0.03))).ConfigureAwait(false);
                    }
                }
                catch (Exception e) when (!token.IsCancellationRequested) { ctx.Errors.Add("tmdb: " + e.Message); }
            }
            var excess = ids.Count - Math.Max(MaxCachedIds, used.Count);
            if (excess > 0)
            {
                // Stored in insertion order: the oldest entries this run did not touch go first.
                foreach (var key in ids.Keys.Where(k => !used.Contains(k)).Take(excess).ToList()) ids.Remove(key);
                changed = true;
            }
            if (changed) await StoreJson.WriteAsync(ctx.Store, DiscoveryKeys.TmdbIds, ids, token).ConfigureAwait(false);
        }
    }
}
