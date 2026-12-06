// Small persistent caches for discovery on the TV: title facts, playability verdicts and the Netflix seed.
// Each is one JSON value in the app's key-value store, capped so it stays small on the RU7100's ~100 MB of free space.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace Ru7100.Core.Discovery
{
    public static class DiscoveryKeys
    {
        public const string Facts = "discovery/facts-v3";   // v3: newest season number
        public const string Playability = "discovery/playability";
        public const string NetflixSeed = "discovery/netflix-seed";
        public const string Report = "discovery/report";
        public const string ApiKeys = "discovery/api-keys";
        public const string TvMaze = "discovery/tvmaze";
        public const string TmdbIds = "discovery/tmdb-ids";
        public const string Impressions = "discovery/impressions";
        public const string ServiceSlice = "discovery/service-slice";
    }

    internal static class StoreJson
    {
        public static readonly JsonSerializerSettings Settings = new JsonSerializerSettings
        {
            NullValueHandling = NullValueHandling.Ignore,
            DateTimeZoneHandling = DateTimeZoneHandling.Utc,
        };

        public static async Task<T> ReadAsync<T>(IKeyValueStore store, string key, CancellationToken token) where T : class
        {
            var text = await store.ReadAsync(key, token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text)) return null;
            try { return JsonConvert.DeserializeObject<T>(text, Settings); }
            catch (JsonException) { return null; }
        }

        public static Task WriteAsync(IKeyValueStore store, string key, object value, CancellationToken token) =>
            store.WriteAsync(key, JsonConvert.SerializeObject(value, Settings), token);
    }

    /// Facts per title with a fetch time. Unknown titles are remembered (Facts null) so they are not fetched every run.
    public sealed class FactsCache
    {
        public sealed class Entry
        {
            public TitleFacts Facts { get; set; }
            public DateTimeOffset At { get; set; }
        }

        public static readonly TimeSpan Fresh = TimeSpan.FromDays(14);
        public static readonly TimeSpan MissingFresh = TimeSpan.FromDays(3);
        public const int MaxEntries = 2400;   // deeper, rotating catalog pages; ~1.5 MB at most
        private readonly IKeyValueStore store;
        private Dictionary<string, Entry> entries;
        private bool dirty;

        public FactsCache(IKeyValueStore store) { this.store = store; }

        public async Task LoadAsync(CancellationToken token)
        {
            if (entries != null) return;
            entries = await StoreJson.ReadAsync<Dictionary<string, Entry>>(store, DiscoveryKeys.Facts, token).ConfigureAwait(false)
                ?? new Dictionary<string, Entry>(StringComparer.Ordinal);
        }

        public bool TryGet(string id, DateTimeOffset now, out TitleFacts facts)
        {
            facts = null;
            if (entries == null || id == null || !entries.TryGetValue(id, out var e)) return false;
            if (now - e.At > (e.Facts == null ? MissingFresh : Fresh)) return false;
            facts = e.Facts;
            return true;
        }

        public TitleFacts Peek(string id) => entries != null && id != null && entries.TryGetValue(id, out var e) ? e.Facts : null;

        public void Put(string id, TitleFacts facts, DateTimeOffset now)
        {
            if (entries == null || id == null) return;
            entries[id] = new Entry { Facts = facts, At = now };
            dirty = true;
        }

        /// keep: ids trimmed last (the profile titles), so rotating candidate pages never push out the viewer's history.
        public async Task SaveAsync(CancellationToken token, ICollection<string> keep = null)
        {
            if (!dirty || entries == null) return;
            if (entries.Count > MaxEntries)
                entries = entries.OrderByDescending(p => keep != null && keep.Contains(p.Key)).ThenByDescending(p => p.Value.At).ThenBy(p => p.Key, StringComparer.Ordinal)
                    .Take(MaxEntries).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
            await StoreJson.WriteAsync(store, DiscoveryKeys.Facts, entries, token).ConfigureAwait(false);
            dirty = false;
        }
    }

    /// Whether a title had a stream the TV accepts. A pass is trusted for 72 h, a fail for 24 h.
    public sealed class PlayabilityCache
    {
        public sealed class Verdict
        {
            public bool Playable { get; set; }
            public DateTimeOffset At { get; set; }
        }

        public static readonly TimeSpan PassFresh = TimeSpan.FromHours(72);
        public static readonly TimeSpan FailFresh = TimeSpan.FromHours(24);
        private readonly IKeyValueStore store;
        private Dictionary<string, Verdict> verdicts;
        private bool dirty;

        public PlayabilityCache(IKeyValueStore store) { this.store = store; }

        public async Task LoadAsync(CancellationToken token)
        {
            if (verdicts != null) return;
            verdicts = await StoreJson.ReadAsync<Dictionary<string, Verdict>>(store, DiscoveryKeys.Playability, token).ConfigureAwait(false)
                ?? new Dictionary<string, Verdict>(StringComparer.Ordinal);
        }

        public bool? Get(string id, DateTimeOffset now)
        {
            if (verdicts == null || !verdicts.TryGetValue(id, out var v)) return null;
            return now - v.At <= (v.Playable ? PassFresh : FailFresh) ? v.Playable : (bool?)null;
        }

        public void Put(string id, bool playable, DateTimeOffset now)
        {
            verdicts[id] = new Verdict { Playable = playable, At = now };
            dirty = true;
        }

        public async Task SaveAsync(DateTimeOffset now, CancellationToken token)
        {
            if (!dirty || verdicts == null) return;
            verdicts = verdicts.Where(p => now - p.Value.At <= PassFresh).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
            await StoreJson.WriteAsync(store, DiscoveryKeys.Playability, verdicts, token).ConfigureAwait(false);
            dirty = false;
        }
    }

    /// The Netflix history seed the Mac exports once (mac/feed `netflix-seed`) and sends to the TV.
    public static class NetflixSeedStore
    {
        public static async Task<IReadOnlyList<NetflixSeedTitle>> LoadAsync(IKeyValueStore store, CancellationToken token) =>
            await StoreJson.ReadAsync<List<NetflixSeedTitle>>(store, DiscoveryKeys.NetflixSeed, token).ConfigureAwait(false)
            ?? new List<NetflixSeedTitle>();

        public static Task SaveAsync(IKeyValueStore store, IReadOnlyList<NetflixSeedTitle> seed, CancellationToken token) =>
            StoreJson.WriteAsync(store, DiscoveryKeys.NetflixSeed, seed ?? new List<NetflixSeedTitle>(), token);

        /// Parses the exported file: {"titles": [...]} or a bare array.
        public static List<NetflixSeedTitle> Parse(string json)
        {
            var token = Newtonsoft.Json.Linq.JToken.Parse(json);
            var array = token is Newtonsoft.Json.Linq.JObject o ? o["titles"] : token;
            return array?.ToObject<List<NetflixSeedTitle>>(JsonSerializer.Create(StoreJson.Settings)) ?? new List<NetflixSeedTitle>();
        }
    }
}
