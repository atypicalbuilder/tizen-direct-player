// Rule-based filtering, scoring and diversity (maximal marginal relevance) for discovery candidates.
// Port of mac/feed/ranking.py and language.py; vote counts are replaced by Cinemeta's popularity figures.
using System;
using System.Collections.Generic;
using System.Linq;

namespace Ru7100.Core.Discovery
{
    public static class LanguageClass
    {
        public const string English = "english", Preferred = "preferred", Anime = "anime", Foreign = "foreign", Unknown = "unknown";
        private static readonly HashSet<string> EnglishCountries = new HashSet<string> { "United States", "United Kingdom", "Canada", "Australia", "Ireland", "New Zealand" };

        private static bool HasGenre(TitleFacts t, string genre) =>
            t.Genres.Any(g => string.Equals((g ?? "").Trim(), genre, StringComparison.OrdinalIgnoreCase));

        /// Genre Anime, or Japanese-language animation. Without a known original language: animation made first in
        /// Japan and not co-produced in the US (Cinemeta lists some US-Japanese studio films with Japan first).
        public static bool IsAnime(TitleFacts t)
        {
            if (HasGenre(t, "anime")) return true;
            if (!HasGenre(t, "animation")) return false;
            if (!string.IsNullOrEmpty(t.OriginalLanguage)) return t.OriginalLanguage == "ja";
            return t.Countries.Count > 0 && t.Countries[0] == "Japan" && !t.Countries.Contains("United States");
        }

        public static string Of(TitleFacts t, DiscoverySettings settings)
        {
            if (IsAnime(t)) return Anime;
            var preferred = (settings.PreferredLanguage ?? "en").ToLowerInvariant();
            var language = (t.OriginalLanguage ?? "").ToLowerInvariant();
            if (language.Length > 0)
            {
                if (language == "en") return English;
                if (preferred != "en" && language == preferred) return Preferred;
                return Foreign;
            }
            if (t.Countries.Count > 0)
            {
                var first = t.Countries[0];
                if (EnglishCountries.Contains(first)) return English;
                if (settings.PreferredCountries.Contains(first)) return Preferred;
                return Foreign;
            }
            return Unknown;
        }
    }

    public sealed class Scored
    {
        public Candidate Candidate { get; set; }
        public double Score { get; set; }
        public Dictionary<string, double> Parts { get; set; } = new Dictionary<string, double>();
        public IReadOnlyList<AffinityNote> Notes { get; set; } = Array.Empty<AffinityNote>();
        public string Language { get; set; } = LanguageClass.Unknown;
        public string DominantGenre { get; set; } = "none";
        public string Franchise { get; set; } = "";
        public string Id => Candidate.Id;
        public TitleFacts Facts => Candidate.Facts;
        public double Affinity => Parts.TryGetValue("affinity", out var a) ? a : 0;
    }

    public sealed class Ranker
    {
        private readonly TasteProfile profile;
        private readonly DiscoverySettings s;
        private readonly DateTimeOffset now;

        public Ranker(TasteProfile profile, DiscoverySettings settings, DateTimeOffset now)
        {
            this.profile = profile;
            s = settings;
            this.now = now;
        }

        /// Days since the most relevant release: movie release, series premiere or newest season start.
        public static int? AgeDays(TitleFacts t, DateTimeOffset now)
        {
            var today = now.UtcDateTime.Date;
            DateTime? best = null;
            if (t.Released != null) best = t.Released.Value.Date;
            if (t.LatestSeasonStart != null && (best == null || t.LatestSeasonStart.Value.Date > best)) best = t.LatestSeasonStart.Value.Date;
            if (best != null) return (int)(today - best.Value).TotalDays;
            if (t.Year == null) return null;
            var start = new DateTime(t.Year.Value, 1, 1);
            var end = new DateTime(t.Year.Value, 12, 31);
            if (end > today) end = today;
            if (end < start) return -1;
            return (int)(today - start.AddDays((end - start).TotalDays / 2)).TotalDays;
        }

        public static int? ReleaseYear(TitleFacts t) => t.Year ?? t.Released?.Year;

        /// Why the candidate cannot appear in discovery rows, or null.
        public string Filter(Candidate c)
        {
            var t = c.Facts;
            if (string.IsNullOrWhiteSpace(t.Name)) return "no_name";
            var excluded = profile.Exclusion(c.Id);
            if (excluded != null) return excluded;
            if (profile.FranchiseDisliked(t.Name)) return "disliked_franchise";
            if (t.Genres.Any(s.BlockedGenres.Contains)) return "blocked_genre";
            if (t.Released != null && t.Released.Value.Date > now.UtcDateTime.Date) return "unreleased";
            var year = ReleaseYear(t);
            if (year == null) return "no_release_info";
            if (year > now.Year) return "unreleased";
            year = t.RecentYear ?? year;   // a show with a few seasons and a new one is recent
            var window = Math.Max(s.ReleaseWindowYears, s.TopPicksWindowYears);
            if (c.SeedLinks.Count > 0) window = Math.Max(window, s.BecauseWindowYears);
            if (year < now.Year - window) return "release_window";
            var quality = QualityGate(c);
            if (quality != null) return quality;
            if (s.ExcludeForeign && LanguageClass.Of(t, s) == LanguageClass.Foreign) return "language";
            return null;
        }

        /// Rating and popularity thresholds that scale with recency (new titles need less).
        public string QualityGate(Candidate c)
        {
            var t = c.Facts;
            var age = Math.Max(0, AgeDays(t, now) ?? 10000);
            var ramp = Math.Min(1.0, age / s.RecencyRampDays);
            if (t.Rating == null)
            {
                var vouched = c.TrustedNew || c.SeedLinks.Count > 0 || SourceFamilies(c) >= 2;
                return age <= s.UnratedGraceDays && vouched ? null : "unrated";
            }
            var minRating = s.MinRatingNew + (s.MinRatingBase - s.MinRatingNew) * ramp;
            if (t.Rating < minRating) return "low_rating";
            if (t.TraktWatchers != null || t.TmdbPopularity != null)
            {
                var needWatchers = Math.Max(s.MinTraktWatchers * 0.1, s.MinTraktWatchers * ramp);
                var needTmdb = Math.Max(s.MinTmdbPopularity * 0.1, s.MinTmdbPopularity * ramp);
                if ((t.TraktWatchers ?? 0) < needWatchers && (t.TmdbPopularity ?? 0) < needTmdb) return "few_viewers";
            }
            return null;
        }

        private static int SourceFamilies(Candidate c) =>
            c.Sources.Keys.Select(k => k.Split(':')[0]).Distinct().Count();

        public Scored Score(Candidate c)
        {
            var t = c.Facts;
            var (affinity, notes) = profile.Affinity(t);
            double quality;
            if (t.Rating == null) quality = 0.35;
            else
            {
                var watchers = t.TraktWatchers ?? 0;
                var confidence = watchers > 0 ? Math.Min(1.0, Math.Log10(watchers + 1) / 3.5) : 0.6;
                quality = Math.Max(0.0, Math.Min(1.0, (t.Rating.Value - 5.5) / 4.0)) * confidence;
            }
            var age = AgeDays(t, now);
            var freshness = age == null ? 0.0 : Math.Pow(0.5, Math.Max(0, age.Value) / s.FreshnessHalfLifeDays);
            var sources = Math.Min(1.0, 0.3 * SourceFamilies(c) + (c.TrustedNew ? 0.25 : 0) + (c.SeedLinks.Count > 0 ? 0.2 : 0));
            var bestRank = c.Sources.Count == 0 ? 50 : c.Sources.Values.Min(x => x.Rank);
            var popularity = Math.Max(0.0, 1.0 - bestRank / 50.0);
            var parts = new Dictionary<string, double>
            {
                ["affinity"] = affinity, ["quality"] = quality, ["freshness"] = freshness, ["sources"] = sources, ["popularity"] = popularity,
            };
            var score = s.WeightAffinity * affinity + s.WeightQuality * quality + s.WeightFreshness * freshness + s.WeightSources * sources + s.WeightPopularity * popularity;
            var language = LanguageClass.Of(t, s);
            if (language == LanguageClass.Foreign)
            {
                var country = t.Countries.Count > 0 ? t.Countries[0] : null;
                if (profile.Normalized("country", country) <= 0)
                {
                    score -= s.ForeignPenalty;
                    parts["foreignPenalty"] = s.ForeignPenalty;
                }
            }
            var dominant = t.Genres.OrderByDescending(g => profile.Normalized("genre", g)).ThenBy(g => g, StringComparer.Ordinal).FirstOrDefault() ?? "none";
            return new Scored
            {
                Candidate = c, Score = Math.Round(score, 6), Parts = parts, Notes = notes, Language = language,
                DominantGenre = dominant, Franchise = TitleKeys.FranchiseKey(t.Name),
            };
        }

        /// 0..1 overlap used by MMR: same franchise 1, else genres (0.7) and shared people (0.3).
        public static double Similarity(Scored a, Scored b)
        {
            if (!string.IsNullOrEmpty(a.Franchise) && TitleKeys.SameFranchise(a.Franchise, b.Franchise)) return 1.0;
            var x = a.Facts;
            var y = b.Facts;
            var genres = TasteProfile.Jaccard(new HashSet<string>(x.Genres), new HashSet<string>(y.Genres));
            double people;
            if (x.Directors.Concat(x.Writers).Intersect(y.Directors.Concat(y.Writers)).Any()) people = 1.0;
            else if (x.Cast.Take(4).Intersect(y.Cast.Take(4)).Any()) people = 0.5;
            else people = 0.0;
            return 0.7 * genres + 0.3 * people;
        }

        /// Greedy MMR pick with hard caps on dominant genre and franchise. accept runs only for an item about to be
        /// picked (lazy playability); returning false skips it. rejected collects why items were passed over.
        public static List<Scored> MmrSelect(IEnumerable<Scored> items, int size, Func<Scored, double> key, DiscoverySettings s,
            Func<Scored, bool> accept = null, Dictionary<string, int> rejected = null, int limit = 250)
        {
            var remaining = items.OrderByDescending(key).ThenBy(i => i.Id, StringComparer.Ordinal).Take(limit).ToList();
            var genreCap = Math.Max(2, (int)Math.Ceiling(s.MaxDominantGenreShare * size));
            var genres = new Dictionary<string, int>();
            var franchises = new Dictionary<string, int>();
            var selected = new List<Scored>();
            while (remaining.Count > 0 && selected.Count < size)
            {
                Scored best = null;
                double bestValue = double.NegativeInfinity;
                foreach (var item in remaining)
                {
                    var redundancy = selected.Count == 0 ? 0.0 : selected.Max(chosen => Similarity(item, chosen));
                    var value = s.MmrLambda * key(item) - (1 - s.MmrLambda) * redundancy;
                    if (best == null || value > bestValue + 1e-12) { best = item; bestValue = value; }
                }
                remaining.Remove(best);
                if (Count(genres, best.DominantGenre) >= genreCap) { Bump(rejected, "diversity_genre_cap"); continue; }
                if (!string.IsNullOrEmpty(best.Franchise) && Count(franchises, best.Franchise) >= s.MaxPerFranchise) { Bump(rejected, "diversity_franchise_cap"); continue; }
                if (accept != null && !accept(best)) continue;
                selected.Add(best);
                genres[best.DominantGenre] = Count(genres, best.DominantGenre) + 1;
                if (!string.IsNullOrEmpty(best.Franchise)) franchises[best.Franchise] = Count(franchises, best.Franchise) + 1;
            }
            return selected;
        }

        /// Keyless "Because you watched" link from shared creators/cast, genres, country and type.
        public static double ContentLink(TitleFacts seed, TitleFacts c)
        {
            var creators = seed.Directors.Concat(seed.Writers).Intersect(c.Directors.Concat(c.Writers)).Count();
            var cast = seed.Cast.Take(5).Intersect(c.Cast.Take(5)).Count();
            var people = Math.Min(1.0, 0.6 * creators + 0.3 * cast);
            var genres = TasteProfile.Jaccard(new HashSet<string>(seed.Genres), new HashSet<string>(c.Genres));
            if (people == 0 && genres < 0.66) return 0.0;
            var country = seed.Countries.Count > 0 && c.Countries.Count > 0 && seed.Countries[0] == c.Countries[0] ? 0.1 : 0.0;
            var sameType = seed.Type == c.Type ? 0.05 : 0.0;
            return Math.Min(1.0, 0.5 * people + 0.4 * genres + country + sameType);
        }

        private static int Count(Dictionary<string, int> d, string k) => d.TryGetValue(k, out var v) ? v : 0;
        internal static void Bump(Dictionary<string, int> d, string k) { if (d != null) d[k] = Count(d, k) + 1; }
    }
}
