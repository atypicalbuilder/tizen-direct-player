// Discovery on the TV: the facts the engine knows about a title, and a candidate gathered from the sources.
// Facts come from Cinemeta (and other Stremio catalog add-ons) and are cached; nothing is bundled in the app.
using System;
using System.Collections.Generic;

namespace Ru7100.Core.Discovery
{
    public static class TitleTypes
    {
        public const string Movie = "movie";
        public const string Series = "series";
        public static bool IsKnown(string type) => type == Movie || type == Series;
    }

    /// What the engine knows about one title. Every list is non-null.
    public sealed class TitleFacts
    {
        public string Id { get; set; }                    // IMDb id
        public string Type { get; set; }                  // TitleTypes
        public string Name { get; set; }
        public string Poster { get; set; }
        public int? Year { get; set; }                    // first release year
        public DateTime? Released { get; set; }           // movie release or series premiere (UTC date)
        public DateTime? LatestSeasonStart { get; set; }  // first episode of the newest released season
        public int? LatestSeason { get; set; }            // number of the newest released season (series)
        /// A recent new season makes a show recent, but only for shows with a few seasons: a 30-season procedural's
        /// yearly season is not news.
        public int? RecentYear => LatestSeasonStart != null && LatestSeason <= 5 && LatestSeasonStart.Value.Year > (Year ?? Released?.Year ?? 0)
            ? LatestSeasonStart.Value.Year : Year ?? Released?.Year;
        public double? Rating { get; set; }               // IMDb rating, null when unrated
        /// Popularity proxies from Cinemeta's `popularities` (TMDB popularity, Trakt watchers). The IMDb vote counts
        /// the Mac feed used do not fit on the TV, so these stand in for "enough people have seen it".
        public double? TmdbPopularity { get; set; }
        public double? TraktWatchers { get; set; }
        public string Status { get; set; }                // series: Continuing / Ended
        public string Awards { get; set; }
        public int? RuntimeMinutes { get; set; }
        public string OriginalLanguage { get; set; }      // ISO 639-1 when a source knows it
        public IReadOnlyList<string> Genres { get; set; } = Array.Empty<string>();
        public IReadOnlyList<string> Directors { get; set; } = Array.Empty<string>();
        public IReadOnlyList<string> Writers { get; set; } = Array.Empty<string>();
        public IReadOnlyList<string> Cast { get; set; } = Array.Empty<string>();
        public IReadOnlyList<string> Countries { get; set; } = Array.Empty<string>();
    }

    /// Where a candidate was seen: "cinemeta:top:series", "addon:<id>:<catalog>", ...
    public sealed class CandidateSource
    {
        public int Rank { get; set; } = 50;               // position in that list, 0 = first
        public string Label { get; set; }                 // "Netflix" for "New on Netflix"
        public bool TrustedNew { get; set; }              // a catalog of new releases we trust without a rating
    }

    public sealed class Candidate
    {
        public Candidate(TitleFacts facts) { Facts = facts ?? throw new ArgumentNullException(nameof(facts)); }
        public TitleFacts Facts { get; }
        public string Id => Facts.Id;
        public Dictionary<string, CandidateSource> Sources { get; } = new Dictionary<string, CandidateSource>(StringComparer.Ordinal);
        /// Seed title id -> link strength 0..1 from a related-titles source.
        public Dictionary<string, double> SeedLinks { get; } = new Dictionary<string, double>(StringComparer.Ordinal);
        public bool TrustedNew
        {
            get { foreach (var s in Sources.Values) if (s.TrustedNew) return true; return false; }
        }

        public void AddSource(string key, int rank, string label = null, bool trustedNew = false)
        {
            if (Sources.TryGetValue(key, out var existing))
            {
                existing.Rank = Math.Min(existing.Rank, rank);
                existing.TrustedNew |= trustedNew;
                if (existing.Label == null) existing.Label = label;
                return;
            }
            Sources[key] = new CandidateSource { Rank = rank, Label = label, TrustedNew = trustedNew };
        }

        public void LinkSeed(string seedId, double strength)
        {
            if (seedId == null) return;
            SeedLinks[seedId] = SeedLinks.TryGetValue(seedId, out var old) ? Math.Max(old, strength) : strength;
        }
    }
}
