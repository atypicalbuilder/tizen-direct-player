// Row assembly for the discovery feed: New for you, Because you watched X, <Genre> for you, Top picks.
// A title appears in one row only. Every card carries a short reason. Port of mac/feed/rows.py, plus genre rows.
// "New episodes of your shows" is not built here: Home checks the viewer's shows live.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Ru7100.Core.Api;

namespace Ru7100.Core.Discovery
{
    public static class DiscoveryRowIds
    {
        public const string NewForYou = "new-for-you";
        public const string TopPicks = "top-picks";
        public const string BecausePrefix = "because-";
        public const string GenrePrefix = "genre-";
        public const string Anime = "anime";
    }

    public sealed class RowBuilder
    {
        private readonly TasteProfile profile;
        private readonly Ranker ranker;
        private readonly DiscoverySettings s;
        private readonly DateTimeOffset now;
        private readonly Func<Scored, bool> accept;
        private readonly HashSet<string> used = new HashSet<string>(StringComparer.Ordinal);
        public Dictionary<string, int> Rejected { get; } = new Dictionary<string, int>();
        public List<string> ThinSeeds { get; } = new List<string>();

        private readonly double animeShare;

        public RowBuilder(TasteProfile profile, Ranker ranker, DiscoverySettings settings, DateTimeOffset now, double animeShare = 0, Func<Scored, bool> accept = null)
        {
            this.animeShare = animeShare;
            this.profile = profile;
            this.ranker = ranker;
            s = settings;
            this.now = now;
            this.accept = accept ?? (_ => true);
        }

        private List<Scored> Select(IEnumerable<Scored> items, int size, Func<Scored, double> key = null) =>
            Ranker.MmrSelect(items.Where(i => !used.Contains(i.Id)), size, key ?? (i => i.Score), s, accept, Rejected);

        private bool WithinYears(Scored item, int years)
        {
            var year = item.Facts.RecentYear;
            return year != null && year >= now.Year - years;
        }

        private RecommendationItem Item(Scored item, string reason, double? score = null)
        {
            used.Add(item.Id);
            var t = item.Facts;
            return new RecommendationItem
            {
                Id = t.Id, Type = t.Type, Name = t.Name, Poster = t.Poster, Reason = reason,
                Score = Math.Round(score ?? item.Score, 4),
            };
        }

        // ---- reasons ----

        private static AffinityNote? PersonNote(IEnumerable<AffinityNote> notes, double minimum)
        {
            foreach (var n in notes)
                if ((n.Role == "director" || n.Role == "writer" || n.Role == "cast") && n.Value >= minimum) return n;
            return null;
        }

        private static List<string> GenreNotes(IEnumerable<AffinityNote> notes, int count = 2) =>
            notes.Where(n => n.Role == "genre" && n.Value > 0).Select(n => n.Feature).Take(count).ToList();

        private static string CatalogLabel(Candidate c) =>
            c.Sources.OrderBy(p => p.Key, StringComparer.Ordinal).Where(p => p.Key.StartsWith("addon:", StringComparison.Ordinal) && p.Value.Label != null)
                .Select(p => p.Value.Label).FirstOrDefault();

        private string NewReason(Scored item)
        {
            var t = item.Facts;
            var prefix = "New";
            if (t.Type == TitleTypes.Series && t.LatestSeasonStart != null && t.Released != null && (now.UtcDateTime.Date - t.Released.Value.Date).TotalDays > s.NewDays)
                prefix = "New season";
            var label = item.Candidate.TrustedNew ? CatalogLabel(item.Candidate) : null;
            if (label != null && prefix == "New") prefix = "New on " + label;
            var person = PersonNote(item.Notes, 0.3);
            if (person != null) return prefix + " · " + (person.Value.Role == "cast" ? "with " : "from ") + person.Value.Feature;
            var genres = GenreNotes(item.Notes);
            return genres.Count > 0 ? prefix + " · " + string.Join(" & ", genres) : prefix;
        }

        private static string PickReason(Scored item)
        {
            var person = PersonNote(item.Notes, 0.4);
            if (person != null)
            {
                var p = person.Value;
                return p.Role == "director" ? "From director " + p.Feature : p.Role == "writer" ? "From writer " + p.Feature : "With " + p.Feature;
            }
            var genres = GenreNotes(item.Notes);
            if (genres.Count > 0) return "Matches your taste for " + string.Join(" & ", genres);
            var rating = item.Facts.Rating;
            if (rating >= 7.5) return item.Facts.Genres.Count > 0 ? "Highly rated · " + item.Facts.Genres[0] : "Highly rated";
            return "Popular now";
        }

        private static string RatingReason(Scored item, string fallback)
        {
            var person = PersonNote(item.Notes, 0.4);
            if (person != null) return (person.Value.Role == "cast" ? "With " : "From ") + person.Value.Feature;
            return item.Facts.Rating != null ? "IMDb " + item.Facts.Rating.Value.ToString("0.0", CultureInfo.InvariantCulture) + " · " + fallback : fallback;
        }

        // ---- rows ----

        public RecommendationRow NewForYou(IReadOnlyList<Scored> eligible)
        {
            var pool = eligible.Where(i => { var age = Ranker.AgeDays(i.Facts, now); return age != null && age <= s.NewDays && WithinYears(i, s.ReleaseWindowYears); });
            var items = Select(pool, s.RowSize).Select(i => Item(i, NewReason(i))).ToList();
            return new RecommendationRow { Id = DiscoveryRowIds.NewForYou, Title = "New for you", Items = items };
        }

        public List<RecommendationRow> Because(IReadOnlyList<Scored> eligible)
        {
            var rows = new List<RecommendationRow>();
            foreach (var seed in profile.Seeds(s.BecauseRows * 2, s.SeedMinWeight))
            {
                if (rows.Count >= s.BecauseRows) break;
                var meta = profile.Meta[seed.Id];
                var name = !string.IsNullOrEmpty(seed.Name) ? seed.Name : meta.Name;
                var linked = new Dictionary<string, double>(StringComparer.Ordinal);
                var pool = new List<Scored>();
                foreach (var item in eligible)
                {
                    if (item.Id == seed.Id || !WithinYears(item, s.BecauseWindowYears)) continue;
                    var link = Math.Max(item.Candidate.SeedLinks.TryGetValue(seed.Id, out var l) ? l : 0.0, Ranker.ContentLink(meta, item.Facts));
                    if (link < s.BecauseMinLink) continue;
                    linked[item.Id] = 0.5 * link + 0.5 * item.Score;
                    pool.Add(item);
                }
                var picked = Select(pool, s.BecauseRowSize, i => linked[i.Id]);
                if (picked.Count < s.BecauseMinItems)
                {
                    ThinSeeds.Add(seed.Id);
                    continue;
                }
                rows.Add(new RecommendationRow
                {
                    Id = DiscoveryRowIds.BecausePrefix + seed.Id,
                    Title = "Because you watched " + name,
                    Items = picked.Select(i => Item(i, "Because you watched " + name, linked[i.Id])).ToList(),
                });
            }
            return rows;
        }

        /// "<Genre> for you": the viewer's strongest genres, best matches first, any age within the top-picks window.
        public List<RecommendationRow> Genres(IReadOnlyList<Scored> eligible)
        {
            var rows = new List<RecommendationRow>();
            if (!profile.HasTaste) return rows;
            foreach (var genre in profile.TopFeatures("genre", s.GenreRows * 2))
            {
                if (rows.Count >= s.GenreRows) break;
                if (s.BlockedGenres.Contains(genre)) continue;
                var pool = eligible.Where(i => i.Facts.Genres.Contains(genre) && WithinYears(i, s.TopPicksWindowYears) && i.Affinity > 0).ToList();
                // Genre is fixed for this row, so diversity comes from the other genres and franchises.
                var picked = Ranker.MmrSelect(pool.Where(i => !used.Contains(i.Id)), s.RowSize, i => i.Score, Relaxed(), accept, Rejected);
                if (picked.Count < s.GenreRowMinItems) continue;
                rows.Add(new RecommendationRow
                {
                    Id = DiscoveryRowIds.GenrePrefix + TitleKeys.TitleKey(genre).Replace(' ', '-'),
                    Title = genre + " for you",
                    Items = picked.Select(i => Item(i, RatingReason(i, genre))).ToList(),
                });
            }
            return rows;
        }

        private DiscoverySettings relaxed;
        private DiscoverySettings Relaxed()
        {
            if (relaxed != null) return relaxed;
            relaxed = new DiscoverySettings { MmrLambda = s.MmrLambda, MaxPerFranchise = s.MaxPerFranchise, MaxDominantGenreShare = 1.0 };
            return relaxed;
        }

        /// "Anime for you" when anime is a real part of the viewer's taste (Cinemeta genres alone do not name it).
        public RecommendationRow Anime(IReadOnlyList<Scored> eligible)
        {
            var row = new RecommendationRow { Id = DiscoveryRowIds.Anime, Title = "Anime for you", Items = Array.Empty<RecommendationItem>() };
            if (animeShare < s.AnimeRowMinShare) return row;
            bool FromAnimeCatalog(Scored i) => i.Candidate.Sources.Keys.Any(k => k.StartsWith("addon:anime:", StringComparison.Ordinal));
            var pool = eligible.Where(i => (i.Language == LanguageClass.Anime || (FromAnimeCatalog(i) && i.Facts.Countries.Count == 0))
                && WithinYears(i, s.BecauseWindowYears)).ToList();
            var picked = Ranker.MmrSelect(pool.Where(i => !used.Contains(i.Id)), s.RowSize, i => i.Score, Relaxed(), accept, Rejected);
            if (picked.Count < s.GenreRowMinItems) return row;
            row.Items = picked.Select(i => Item(i, i.Candidate.Sources.Values.Any(x => x.Label == "Airing now") ? "Airing now" : RatingReason(i, "Anime"))).ToList();
            return row;
        }

        public RecommendationRow TopPicks(IReadOnlyList<Scored> eligible)
        {
            var hasTaste = profile.HasTaste;
            var pool = eligible.Where(i => WithinYears(i, s.TopPicksWindowYears) && (!hasTaste || i.Affinity > s.TopPicksMinAffinity));
            var items = Select(pool, s.RowSize).Select(i => Item(i, PickReason(i))).ToList();
            return new RecommendationRow { Id = DiscoveryRowIds.TopPicks, Title = "Top picks for you", Items = items };
        }

        /// Rows in fill order; empty rows are left out.
        public List<RecommendationRow> Build(IReadOnlyList<Scored> eligible)
        {
            var newForYou = NewForYou(eligible);
            var because = Because(eligible);
            var anime = Anime(eligible);
            var genres = Genres(eligible);
            var top = TopPicks(eligible);
            // Display order: New for you, Top picks, then the because and genre rows interleaved.
            var rows = new List<RecommendationRow> { newForYou, top, anime };
            for (var i = 0; i < Math.Max(because.Count, genres.Count); i++)
            {
                if (i < because.Count) rows.Add(because[i]);
                if (i < genres.Count) rows.Add(genres[i]);
            }
            return rows.Where(r => r.Items.Count > 0).ToList();
        }
    }
}
