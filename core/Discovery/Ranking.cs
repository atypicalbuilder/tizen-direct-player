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
        private readonly ImpressionHistory impressions;

        /// impressions: what the feed showed recently (fatigue); null = none. poolGenreCounts/poolSize: how common each
        /// genre is among the candidates, so sharing a rare genre links titles more than sharing a common one.
        public Ranker(TasteProfile profile, DiscoverySettings settings, DateTimeOffset now, ImpressionHistory impressions = null,
            IReadOnlyDictionary<string, int> poolGenreCounts = null, int poolSize = 0)
        {
            this.profile = profile;
            s = settings;
            this.now = now;
            this.impressions = impressions;
            GenreIdf = BuildIdf(poolGenreCounts, poolSize);
        }

        /// Inverse document frequency per genre over the candidate pool; null when the pool is unknown.
        public IReadOnlyDictionary<string, double> GenreIdf { get; }

        public static IReadOnlyDictionary<string, double> BuildIdf(IReadOnlyDictionary<string, int> counts, int poolSize)
        {
            if (counts == null || counts.Count == 0) return null;
            var n = Math.Max(poolSize, counts.Values.Max());
            return counts.ToDictionary(p => p.Key, p => Math.Log((n + 1.0) / (Math.Max(0, p.Value) + 1.0)) + 0.3, StringComparer.Ordinal);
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
            if (t.Rating >= s.AcclaimedMinRating) window = Math.Max(window, s.AcclaimedWindowYears);   // acclaimed older titles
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

        /// 0..1 from the IMDb rating on a convex curve (8.5 stands well clear of 6.4), times how sure we are that enough
        /// people rated it. Unrated titles get a neutral 0.3.
        public double Quality(Candidate c)
        {
            var t = c.Facts;
            if (t.Rating == null) return 0.3;
            var range = s.QualityRange > 0 ? s.QualityRange : 3.0;
            var linear = Math.Max(0.0, Math.Min(1.0, (t.Rating.Value - s.QualityFloorRating) / range));
            return Math.Pow(linear, s.QualityExponent > 0 ? s.QualityExponent : 1.0) * Confidence(c);
        }

        /// Trakt watchers when Cinemeta has them, else TMDB popularity, else presence in a catalog: a missing Trakt
        /// figure is not a reason to doubt a rating.
        public static double Confidence(Candidate c)
        {
            var t = c.Facts;
            if (t.TraktWatchers > 0) return 0.55 + 0.45 * Math.Min(1.0, Math.Log10(t.TraktWatchers.Value + 1) / 3.5);
            if (t.TmdbPopularity > 0) return 0.55 + 0.45 * Math.Min(1.0, Math.Log10(t.TmdbPopularity.Value + 1) / 1.5);
            return c.Sources.Values.Any(x => x.Rank < 50) ? 0.85 : 0.75;
        }

        public Scored Score(Candidate c)
        {
            var t = c.Facts;
            var (affinity, notes) = profile.Affinity(t);
            var quality = Quality(c);
            var age = AgeDays(t, now);
            var freshness = age == null ? 0.0 : Math.Pow(0.5, Math.Max(0, age.Value) / s.FreshnessHalfLifeDays);
            // Being in several kinds of list helps a little; a trusted new-release list alone does not outweigh taste.
            var sources = Math.Min(1.0, 0.2 * Math.Min(3, SourceFamilies(c)) + (c.TrustedNew ? 0.15 : 0) + (c.SeedLinks.Count > 0 ? 0.2 : 0));
            var bestRank = c.Sources.Count == 0 ? 50 : c.Sources.Values.Min(x => x.Rank);
            var popularity = Math.Max(0.0, 1.0 - bestRank / 50.0);
            var parts = new Dictionary<string, double>
            {
                ["affinity"] = affinity, ["quality"] = quality, ["freshness"] = freshness, ["sources"] = sources, ["popularity"] = popularity,
            };
            var score = s.WeightAffinity * affinity + s.WeightQuality * quality + s.WeightFreshness * freshness + s.WeightSources * sources + s.WeightPopularity * popularity;
            // Rotation: a small daily offset, and fatigue for titles shown on several days that the viewer passed over
            // (a title in the viewer's list or one they started is never tired).
            var jitter = DailyJitter.Of(now, c.Id, s.DailyJitter);
            if (jitter != 0) { score += jitter; parts["jitter"] = jitter; }
            var state = profile.Get(c.Id);
            if (impressions != null && (state == null || (!state.InLibrary && state.Weight <= 0)))
            {
                var fatigue = impressions.Fatigue(c.Id, now);
                if (fatigue > 0) { score -= fatigue; parts["fatigue"] = fatigue; }
            }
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

        /// Shared genres weigh more the rarer they are: a genre overlap counts in full only when the shared genres add up
        /// to at least this much rarity (IDF); sharing only Drama does not.
        public const double SpecificGenreTarget = 3.0;

        /// The keyless link with this pool's genre rarity.
        public double Link(TitleFacts seed, TitleFacts c) => ContentLink(seed, c, GenreIdf);

        /// Keyless "Because you watched" link (0..1): shared creators and cast, IDF-weighted genre overlap, and context
        /// (country, type, era, runtime). Anime links only to anime. Two titles that share only common genres stay
        /// below the row threshold; without people, the genres must genuinely match.
        public static double ContentLink(TitleFacts seed, TitleFacts c, IReadOnlyDictionary<string, double> genreIdf = null)
        {
            if (seed == null || c == null) return 0.0;
            if (LanguageClass.IsAnime(seed) != LanguageClass.IsAnime(c)) return 0.0;
            var creators = seed.Directors.Concat(seed.Writers).Distinct().Intersect(c.Directors.Concat(c.Writers)).Count();
            var cast = seed.Cast.Take(5).Intersect(c.Cast.Take(5)).Count();
            var people = Math.Min(1.0, 0.6 * creators + 0.3 * cast);
            var genres = GenreSimilarity(seed.Genres, c.Genres, genreIdf);
            if (people == 0 && genres < 0.5) return 0.0;
            double sum = 0, weight = 0;
            void Context(double value, double w) { sum += value * w; weight += w; }
            if (seed.Countries.Count > 0 && c.Countries.Count > 0) Context(seed.Countries[0] == c.Countries[0] ? 1.0 : 0.0, 1.0);
            if (TitleTypes.IsKnown(seed.Type) && TitleTypes.IsKnown(c.Type)) Context(seed.Type == c.Type ? 1.0 : 0.0, 0.6);
            var ys = ReleaseYear(seed);
            var yc = ReleaseYear(c);
            if (ys != null && yc != null) Context(Math.Max(0.0, 1.0 - Math.Abs(ys.Value - yc.Value) / 15.0), 1.0);
            if (seed.RuntimeMinutes > 0 && c.RuntimeMinutes > 0)   // a ~25 min comedy and a ~50 min drama are different viewing
                Context(Math.Max(0.0, 1.0 - Math.Abs(Math.Log((double)seed.RuntimeMinutes.Value / c.RuntimeMinutes.Value)) / Math.Log(2.5)), 1.4);
            var context = weight > 0 ? sum / weight : 0.5;
            return Math.Min(1.0, 0.45 * people + 0.35 * genres + 0.2 * context);
        }

        /// IDF-weighted Jaccard of two genre lists, scaled down when the shared genres are all common ones. Without
        /// IDF weights it is the plain Jaccard.
        public static double GenreSimilarity(IEnumerable<string> a, IEnumerable<string> b, IReadOnlyDictionary<string, double> idf = null)
        {
            var x = new HashSet<string>(a ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
            var y = new HashSet<string>(b ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
            if (x.Count == 0 || y.Count == 0) return 0.0;
            var rarest = idf != null && idf.Count > 0 ? idf.Values.Max() : 1.0;
            double W(string g) => idf == null ? 1.0 : idf.TryGetValue(g, out var v) ? v : rarest;
            double shared = 0, union = 0;
            foreach (var g in x) { var w = W(g); union += w; if (y.Contains(g)) shared += w; }
            foreach (var g in y) if (!x.Contains(g)) union += W(g);
            if (union <= 0 || shared <= 0) return 0.0;
            var similarity = shared / union;
            return idf == null ? similarity : similarity * Math.Min(1.0, shared / SpecificGenreTarget);
        }

        private static int Count(Dictionary<string, int> d, string k) => d.TryGetValue(k, out var v) ? v : 0;
        internal static void Bump(Dictionary<string, int> d, string k) { if (d != null) d[k] = Count(d, k) + 1; }
    }
}
