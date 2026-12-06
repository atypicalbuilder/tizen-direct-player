// Cinemeta (and Stremio-catalog-shaped) JSON -> TitleFacts, and the catalog/meta fetches the discovery engine needs.
// Cinemeta quirks: `imdbRating` may be "", `year` is "2019" or "2019–2023", `country` is a comma list, `released`
// may be null, catalog entries already carry cast/director/writer/popularities.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Ru7100.Core.Addons;

namespace Ru7100.Core.Discovery
{
    public static class CinemetaFacts
    {
        private static readonly Regex ImdbId = new Regex(@"^tt\d{5,10}$", RegexOptions.CultureInvariant);
        private static readonly Regex FirstNumber = new Regex(@"\d+", RegexOptions.CultureInvariant);

        public static bool IsImdbId(string id) => id != null && ImdbId.IsMatch(id);

        /// A catalog entry or full meta -> facts, or null without an IMDb id or a known type.
        public static TitleFacts Parse(JToken token, string fallbackType = null)
        {
            if (!(token is JObject meta)) return null;
            var id = Str(meta, "id");
            if (!IsImdbId(id) && IsImdbId(Str(meta, "imdb_id"))) id = Str(meta, "imdb_id");
            if (!IsImdbId(id)) return null;
            var type = Str(meta, "type");
            if (!TitleTypes.IsKnown(type)) type = fallbackType;
            if (!TitleTypes.IsKnown(type)) return null;

            var facts = new TitleFacts
            {
                Id = id, Type = type, Name = Str(meta, "name"), Poster = Str(meta, "poster"),
                Rating = Positive(Number(meta["imdbRating"])),
                Released = Date(meta["released"]),
                Status = Str(meta, "status"),
                Awards = Str(meta, "awards"),
                RuntimeMinutes = Int(Str(meta, "runtime")),
                Genres = Strings(meta["genres"] ?? meta["genre"]),
                Directors = Strings(meta["director"]),
                Writers = Strings(meta["writer"]),
                Cast = Strings(meta["cast"]),
                Countries = (Str(meta, "country") ?? "").Split(',').Select(c => c.Trim()).Where(c => c.Length > 0).ToList(),
            };
            facts.Year = Int(Str(meta, "year") ?? Str(meta, "releaseInfo")) ?? facts.Released?.Year;
            if (meta["popularities"] is JObject pop)
            {
                facts.TmdbPopularity = Positive(Number(pop["moviedb"]));
                facts.TraktWatchers = Positive(Number(pop["trakt"]));
            }
            if (type == TitleTypes.Series)
            {
                facts.LatestSeasonStart = LatestSeasonStart(meta["videos"] as JArray, out var seasons);
                facts.LatestSeason = seasons > 0 ? seasons : (int?)null;
            }
            return facts;
        }

        /// First air date of the newest season that has started.
        public static DateTime? LatestSeasonStart(JArray videos, DateTime? today = null) => LatestSeasonStart(videos, out _, today);

        public static DateTime? LatestSeasonStart(JArray videos, out int seasons, DateTime? today = null)
        {
            seasons = 0;
            if (videos == null) return null;
            var limit = (today ?? DateTime.UtcNow).Date;
            var starts = new Dictionary<int, DateTime>();
            foreach (var v in videos.OfType<JObject>())
            {
                var season = (int?)Number(v["season"]);
                var released = Date(v["released"] ?? v["firstAired"]);
                if (season == null || season <= 0 || released == null || released.Value.Date > limit) continue;
                if (!starts.TryGetValue(season.Value, out var first) || released < first) starts[season.Value] = released.Value;
            }
            seasons = starts.Count == 0 ? 0 : starts.Keys.Max();   // the newest season's number (catalog entries list only recent episodes)
            return starts.Count == 0 ? (DateTime?)null : starts[starts.Keys.Max()];
        }

        internal static string Str(JObject o, string key)
        {
            var t = o[key];
            if (t == null || t.Type == JTokenType.Null) return null;
            var s = t.Type == JTokenType.String ? (string)t : t.ToString();
            s = s?.Trim();
            return string.IsNullOrEmpty(s) ? null : s;
        }

        private static IReadOnlyList<string> Strings(JToken t)
        {
            if (t == null || t.Type == JTokenType.Null) return Array.Empty<string>();
            if (t.Type == JTokenType.String) return new[] { ((string)t).Trim() }.Where(s => s.Length > 0).ToList();
            if (t is JArray a) return a.Where(x => x.Type == JTokenType.String).Select(x => ((string)x).Trim()).Where(s => s.Length > 0).Distinct().ToList();
            return Array.Empty<string>();
        }

        private static double? Number(JToken t)
        {
            if (t == null) return null;
            if (t.Type == JTokenType.Integer || t.Type == JTokenType.Float) return (double)t;
            if (t.Type == JTokenType.String && double.TryParse((string)t, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
            return null;
        }

        private static double? Positive(double? d) => d > 0 ? d : null;

        private static int? Int(string s)
        {
            if (s == null) return null;
            var m = FirstNumber.Match(s);
            return m.Success && int.TryParse(m.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : (int?)null;
        }

        private static DateTime? Date(JToken t)
        {
            if (t == null || t.Type == JTokenType.Null) return null;
            if (t.Type == JTokenType.Date) return ((DateTime)t).ToUniversalTime();
            var s = (string)t;
            return DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) ? d : (DateTime?)null;
        }
    }

    /// The Cinemeta requests the engine makes. Separate from StremioCatalog because discovery needs the raw fields
    /// (people, popularities, videos) that MetaSummary/MetaDetail drop.
    public interface IDiscoveryCatalog
    {
        /// Catalog page as facts. genre may be a genre name or a year ("2026") for Cinemeta's year catalog.
        Task<IReadOnlyList<TitleFacts>> GetCatalogAsync(string type, string catalogId, string genre, int skip, CancellationToken token);
        Task<TitleFacts> GetFactsAsync(string type, string id, CancellationToken token);
    }

    public sealed class CinemetaDiscoveryCatalog : IDiscoveryCatalog
    {
        public const string BaseUrl = "https://v3-cinemeta.strem.io";
        private readonly AddonHttp http;
        private readonly string baseUrl;

        public CinemetaDiscoveryCatalog(AddonHttp http, string baseUrl = BaseUrl)
        {
            this.http = http ?? throw new ArgumentNullException(nameof(http));
            this.baseUrl = baseUrl.TrimEnd('/');
        }

        public async Task<IReadOnlyList<TitleFacts>> GetCatalogAsync(string type, string catalogId, string genre, int skip, CancellationToken token)
        {
            var extras = new List<string>();
            if (!string.IsNullOrEmpty(genre)) extras.Add("genre=" + Uri.EscapeDataString(genre));
            if (skip > 0) extras.Add("skip=" + skip.ToString(CultureInfo.InvariantCulture));
            var url = baseUrl + "/catalog/" + Uri.EscapeDataString(type) + "/" + Uri.EscapeDataString(catalogId)
                + (extras.Count > 0 ? "/" + string.Join("&", extras) : "") + ".json";
            var json = await http.GetJsonAsync(url, token).ConfigureAwait(false);
            return (json?["metas"] as JArray ?? new JArray()).Select(m => CinemetaFacts.Parse(m, type)).Where(f => f != null).ToList();
        }

        public async Task<TitleFacts> GetFactsAsync(string type, string id, CancellationToken token)
        {
            var json = await http.GetJsonSharedAsync(baseUrl + "/meta/" + Uri.EscapeDataString(type) + "/" + Uri.EscapeDataString(id) + ".json", token).ConfigureAwait(false);
            return CinemetaFacts.Parse(json?["meta"], type);
        }
    }
}
