// Row assembly for the discovery feed: New for you, Top picks, Anime, Because you watched X, <Genre> for you and
// Acclaimed picks. A title appears in one row only. Every card carries a short reason. Port of mac/feed/rows.py, plus
// genre and acclaimed rows. Top picks is filled right after New for you, so it gets the best titles, not leftovers;
// a few of each seed's strongest links are held back for its "Because you watched" row. Seeds and genre rows rotate
// across days (ImpressionHistory).
// "New episodes of your shows" is not built here: Home checks the viewer's shows live.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Ru7100.Core.Api;
using Tr = Ru7100.Core.Ui.Tr;

namespace Ru7100.Core.Discovery
{
    public static class DiscoveryRowIds
    {
        public const string NewForYou = "new-for-you";
        public const string TopPicks = "top-picks";
        public const string BecausePrefix = "because-";
        public const string GenrePrefix = "genre-";
        public const string Anime = "anime";
        public const string Acclaimed = "acclaimed";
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

        /// Seeds and genres that got a row in this build (recorded so they rotate on later days).
        public List<string> UsedSeeds { get; } = new List<string>();
        public List<string> UsedGenres { get; } = new List<string>();

        private readonly double animeShare;
        private readonly ImpressionHistory impressions;
        private readonly Dictionary<string, (List<Scored> Pool, Dictionary<string, double> Linked)> becausePools =
            new Dictionary<string, (List<Scored>, Dictionary<string, double>)>(StringComparer.Ordinal);

        public RowBuilder(TasteProfile profile, Ranker ranker, DiscoverySettings settings, DateTimeOffset now, double animeShare = 0, Func<Scored, bool> accept = null,
            ImpressionHistory impressions = null)
        {
            this.impressions = impressions;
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

        private RecommendationItem Item(Scored item, Phrase reason, double? score = null)
        {
            used.Add(item.Id);
            var t = item.Facts;
            return new RecommendationItem
            {
                Id = t.Id, Type = t.Type, Name = t.Name, Poster = t.Poster, Reason = reason.Text, ReasonKey = reason.Key, ReasonArgs = reason.Args,
                Score = Math.Round(score ?? item.Score, 4),
            };
        }

        private static RecommendationRow Row(string id, Phrase title, IReadOnlyList<RecommendationItem> items) =>
            new RecommendationRow { Id = id, Title = title.Text, TitleKey = title.Key, TitleArgs = title.Args, Items = items };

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
            c.Sources.OrderBy(p => p.Key, StringComparer.Ordinal)
                .Where(p => (p.Key.StartsWith("addon:", StringComparison.Ordinal) || p.Key.StartsWith(StreamingServicesSource.KeyPrefix, StringComparison.Ordinal)) && p.Value.Label != null && p.Value.TrustedNew)
                .Select(p => p.Value.Label).FirstOrDefault();

        // Reasons keep their English text (the agent API and the store) and carry a key for the TV's other UI languages.
        private Phrase NewReason(Scored item)
        {
            var t = item.Facts;
            var season = t.Type == TitleTypes.Series && t.LatestSeasonStart != null && t.Released != null && (now.UtcDateTime.Date - t.Released.Value.Date).TotalDays > s.NewDays;
            var label = !season && item.Candidate.TrustedNew ? CatalogLabel(item.Candidate) : null;
            var person = PersonNote(item.Notes, 0.3);
            var genres = GenreNotes(item.Notes);
            if (label != null)
            {
                if (person != null)
                    return person.Value.Role == "cast"
                        ? Phrase.Of(Tr.Ref("discovery.reason.new-on-with", "New on {0} · with {1}"), label, person.Value.Feature)
                        : Phrase.Of(Tr.Ref("discovery.reason.new-on-from", "New on {0} · from {1}"), label, person.Value.Feature);
                return genres.Count > 0
                    ? Phrase.Of(Tr.Ref("discovery.reason.new-on-genres", "New on {0} · {1}"), label, Phrase.Genres(genres))
                    : Phrase.Of(Tr.Ref("discovery.reason.new-on", "New on {0}"), label);
            }
            var prefix = season ? Tr.Ref("discovery.reason.new-season", "New season") : Tr.Ref("discovery.reason.new", "New");
            if (person != null)
                return person.Value.Role == "cast"
                    ? Phrase.Of(Tr.Ref("discovery.reason.prefix-with", "{0} · with {1}"), Phrase.Nested(prefix), person.Value.Feature)
                    : Phrase.Of(Tr.Ref("discovery.reason.prefix-from", "{0} · from {1}"), Phrase.Nested(prefix), person.Value.Feature);
            return genres.Count > 0
                ? Phrase.Of(Tr.Ref("discovery.reason.prefix-genres", "{0} · {1}"), Phrase.Nested(prefix), Phrase.Genres(genres))
                : Phrase.Of(prefix);
        }

        private static Phrase PickReason(Scored item)
        {
            var person = PersonNote(item.Notes, 0.4);
            if (person != null)
            {
                var p = person.Value;
                return p.Role == "director" ? Phrase.Of(Tr.Ref("discovery.reason.from-director", "From director {0}"), p.Feature)
                    : p.Role == "writer" ? Phrase.Of(Tr.Ref("discovery.reason.from-writer", "From writer {0}"), p.Feature)
                    : Phrase.Of(Tr.Ref("discovery.reason.with", "With {0}"), p.Feature);
            }
            var genres = GenreNotes(item.Notes);
            if (genres.Count > 0) return Phrase.Of(Tr.Ref("discovery.reason.taste", "Matches your taste for {0}"), Phrase.Genres(genres));
            var rating = item.Facts.Rating;
            if (rating >= 7.5)
                return item.Facts.Genres.Count > 0
                    ? Phrase.Of(Tr.Ref("discovery.reason.highly-rated-genre", "Highly rated · {0}"), Phrase.Genre(item.Facts.Genres[0]))
                    : Phrase.Of(Tr.Ref("discovery.reason.highly-rated", "Highly rated"));
            return Phrase.Of(Tr.Ref("discovery.reason.popular", "Popular now"));
        }

        private static Phrase AcclaimedReason(Scored item)
        {
            var person = PersonNote(item.Notes, 0.4);
            if (person != null)
                return person.Value.Role == "cast"
                    ? Phrase.Of(Tr.Ref("discovery.reason.with", "With {0}"), person.Value.Feature)
                    : Phrase.Of(Tr.Ref("discovery.reason.from", "From {0}"), person.Value.Feature);
            var score = item.Facts.Rating.GetValueOrDefault().ToString("0.0", CultureInfo.InvariantCulture);
            var genres = GenreNotes(item.Notes, 1);
            return genres.Count > 0
                ? Phrase.Of(Tr.Ref("discovery.reason.acclaimed-genre", "Acclaimed · IMDb {0} · {1}"), score, Phrase.Genre(genres[0]))
                : Phrase.Of(Tr.Ref("discovery.reason.acclaimed", "Acclaimed · IMDb {0}"), score);
        }

        /// `fallback`: a Phrase argument (a genre, or a nested phrase such as "Anime").
        private static Phrase RatingReason(Scored item, string fallback)
        {
            var person = PersonNote(item.Notes, 0.4);
            if (person != null)
                return person.Value.Role == "cast"
                    ? Phrase.Of(Tr.Ref("discovery.reason.with", "With {0}"), person.Value.Feature)
                    : Phrase.Of(Tr.Ref("discovery.reason.from", "From {0}"), person.Value.Feature);
            return item.Facts.Rating != null
                ? Phrase.Of(Tr.Ref("discovery.reason.imdb", "IMDb {0} · {1}"), item.Facts.Rating.Value.ToString("0.0", CultureInfo.InvariantCulture), fallback)
                : Phrase.Of(Tr.Ref("discovery.reason.plain", "{0}"), fallback);
        }

        // ---- rotation ----

        /// Orders keys strongest first, but holds back ones featured on an earlier day (fading over a few days) and adds
        /// a small daily offset, so rows rotate across days and stay stable within one.
        private List<T> Rotate<T>(IReadOnlyList<T> items, Func<T, string> key, Func<string, DateTimeOffset?> lastUsed, string kind)
        {
            if (impressions == null && s.RowJitter <= 0) return items.ToList();
            return items.Select((item, index) =>
            {
                var k = key(item);
                var cooldown = impressions == null ? 0.0 : impressions.RowCooldown(lastUsed(k), now);
                return (Item: item, Index: index, Priority: -0.1 * index - cooldown + DailyJitter.Of(now, kind + ":" + k, s.RowJitter));
            }).OrderByDescending(x => x.Priority).ThenBy(x => x.Index).Select(x => x.Item).ToList();
        }

        /// "Because you watched" seeds in the order they get a row today.
        public IReadOnlyList<TitleState> RotatedSeeds()
        {
            var candidates = profile.Seeds(s.BecauseRows * Math.Max(1, s.RotationCandidates), s.SeedMinWeight);
            return Rotate(candidates, x => x.Id, id => impressions?.SeedLastUsed(id), "seed");
        }

        private (List<Scored> Pool, Dictionary<string, double> Linked) BecausePool(TitleState seed, IReadOnlyList<Scored> eligible)
        {
            if (becausePools.TryGetValue(seed.Id, out var cached)) return cached;
            var meta = profile.Meta[seed.Id];
            var linked = new Dictionary<string, double>(StringComparer.Ordinal);
            var pool = new List<Scored>();
            foreach (var item in eligible)
            {
                if (item.Id == seed.Id || !WithinYears(item, s.BecauseWindowYears)) continue;
                var link = Math.Max(item.Candidate.SeedLinks.TryGetValue(seed.Id, out var l) ? l : 0.0, ranker.Link(meta, item.Facts));
                if (link < s.BecauseMinLink) continue;
                linked[item.Id] = 0.5 * link + 0.5 * item.Score;
                pool.Add(item);
            }
            var result = (pool, linked);
            becausePools[seed.Id] = result;
            return result;
        }

        /// A few of each leading seed's strongest playable links, kept out of Top picks so the seed's row can form.
        private HashSet<string> Reserve(IReadOnlyList<Scored> eligible, IReadOnlyList<TitleState> seeds)
        {
            var reserved = new HashSet<string>(StringComparer.Ordinal);
            var perSeed = Math.Max(s.BecauseMinItems, s.BecauseRowSize / 2);
            foreach (var seed in seeds.Take(s.BecauseRows))
            {
                var (pool, linked) = BecausePool(seed, eligible);
                var taken = 0;
                foreach (var item in pool.OrderByDescending(i => linked[i.Id]).ThenBy(i => i.Id, StringComparer.Ordinal))
                {
                    if (taken >= perSeed) break;
                    if (used.Contains(item.Id) || reserved.Contains(item.Id) || !accept(item)) continue;
                    reserved.Add(item.Id);
                    taken++;
                }
            }
            return reserved;
        }

        // ---- rows ----

        public RecommendationRow NewForYou(IReadOnlyList<Scored> eligible)
        {
            var pool = eligible.Where(i => { var age = Ranker.AgeDays(i.Facts, now); return age != null && age <= s.NewDays && WithinYears(i, s.ReleaseWindowYears); });
            var items = Select(pool, s.NewRowSize > 0 ? Math.Min(s.NewRowSize, s.RowSize) : s.RowSize).Select(i => Item(i, NewReason(i))).ToList();
            return Row(DiscoveryRowIds.NewForYou, Phrase.Of(Tr.Ref("discovery.row.new-for-you", "New for you")), items);
        }

        public List<RecommendationRow> Because(IReadOnlyList<Scored> eligible) => Because(eligible, RotatedSeeds());

        public List<RecommendationRow> Because(IReadOnlyList<Scored> eligible, IReadOnlyList<TitleState> seeds)
        {
            var rows = new List<RecommendationRow>();
            foreach (var seed in seeds)
            {
                if (rows.Count >= s.BecauseRows) break;
                var meta = profile.Meta[seed.Id];
                var name = !string.IsNullOrEmpty(seed.Name) ? seed.Name : meta.Name;
                var (pool, linked) = BecausePool(seed, eligible);
                var picked = Select(pool, s.BecauseRowSize, i => linked[i.Id]);
                if (picked.Count < s.BecauseMinItems)
                {
                    ThinSeeds.Add(seed.Id);
                    continue;
                }
                UsedSeeds.Add(seed.Id);
                var because = Phrase.Of(Tr.Ref("discovery.row.because", "Because you watched {0}"), name);
                rows.Add(Row(DiscoveryRowIds.BecausePrefix + seed.Id, because, picked.Select(i => Item(i, because, linked[i.Id])).ToList()));
            }
            return rows;
        }

        /// "<Genre> for you": the viewer's strongest genres (rotating across days), best matches first, any age within
        /// the top-picks window.
        public List<RecommendationRow> Genres(IReadOnlyList<Scored> eligible)
        {
            var rows = new List<RecommendationRow>();
            if (!profile.HasTaste) return rows;
            var candidates = profile.TopFeatures("genre", s.GenreRows * Math.Max(2, s.RotationCandidates)).Where(g => !s.BlockedGenres.Contains(g)).ToList();
            foreach (var genre in Rotate(candidates, g => g, g => impressions?.GenreLastUsed(g), "genre"))
            {
                if (rows.Count >= s.GenreRows) break;
                var pool = eligible.Where(i => i.Facts.Genres.Contains(genre) && WithinYears(i, s.TopPicksWindowYears) && i.Affinity > 0).ToList();
                // Genre is fixed for this row, so diversity comes from the other genres and franchises.
                var picked = Ranker.MmrSelect(pool.Where(i => !used.Contains(i.Id)), s.RowSize, i => i.Score, Relaxed(), accept, Rejected);
                if (picked.Count < s.GenreRowMinItems) continue;
                UsedGenres.Add(genre);
                rows.Add(Row(DiscoveryRowIds.GenrePrefix + TitleKeys.TitleKey(genre).Replace(' ', '-'),
                    Phrase.Of(Tr.Ref("discovery.row.genre", "{0} for you"), Phrase.Genre(genre)),
                    picked.Select(i => Item(i, RatingReason(i, Phrase.Genre(genre)))).ToList()));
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
            var row = Row(DiscoveryRowIds.Anime, Phrase.Of(Tr.Ref("discovery.row.anime", "Anime for you")), Array.Empty<RecommendationItem>());
            if (animeShare < s.AnimeRowMinShare) return row;
            bool FromAnimeCatalog(Scored i) => i.Candidate.Sources.Keys.Any(k => k.StartsWith("addon:anime:", StringComparison.Ordinal));
            var pool = eligible.Where(i => (i.Language == LanguageClass.Anime || (FromAnimeCatalog(i) && i.Facts.Countries.Count == 0))
                && WithinYears(i, s.BecauseWindowYears)).ToList();
            var picked = Ranker.MmrSelect(pool.Where(i => !used.Contains(i.Id)), s.RowSize, i => i.Score, Relaxed(), accept, Rejected);
            if (picked.Count < s.GenreRowMinItems) return row;
            row.Items = picked.Select(i => Item(i, i.Candidate.Sources.Values.Any(x => x.Label == "Airing now")
                ? Phrase.Of(Tr.Ref("discovery.reason.airing", "Airing now"))
                : RatingReason(i, Phrase.Nested(Tr.Ref("discovery.reason.anime", "Anime"))))).ToList();
            return row;
        }

        public RecommendationRow TopPicks(IReadOnlyList<Scored> eligible) => TopPicks(eligible, null);

        /// The best-scoring titles of the last few years that match the viewer's taste. held: titles kept for other rows.
        public RecommendationRow TopPicks(IReadOnlyList<Scored> eligible, ICollection<string> held)
        {
            var hasTaste = profile.HasTaste;
            var pool = eligible.Where(i => (held == null || !held.Contains(i.Id)) && WithinYears(i, s.TopPicksWindowYears) && (!hasTaste || i.Affinity > s.TopPicksMinAffinity));
            var items = Select(pool, s.RowSize).Select(i => Item(i, PickReason(i))).ToList();
            return Row(DiscoveryRowIds.TopPicks, Phrase.Of(Tr.Ref("discovery.row.top-picks", "Top picks for you")), items);
        }

        /// "Acclaimed picks for you": highly rated titles older than the top-picks window (classics and hidden gems the
        /// viewer has not seen), ranked by taste and quality since freshness says nothing here.
        public RecommendationRow Acclaimed(IReadOnlyList<Scored> eligible)
        {
            var row = Row(DiscoveryRowIds.Acclaimed, Phrase.Of(Tr.Ref("discovery.row.acclaimed", "Acclaimed picks for you")), Array.Empty<RecommendationItem>());
            var hasTaste = profile.HasTaste;
            var pool = eligible.Where(i => i.Facts.Rating >= s.AcclaimedMinRating && !WithinYears(i, s.TopPicksWindowYears)
                && WithinYears(i, s.AcclaimedWindowYears) && (!hasTaste || i.Affinity > 0)).ToList();
            double Key(Scored i) => s.WeightAffinity * i.Affinity + s.WeightQuality * 1.5 * Part(i, "quality") + Part(i, "jitter") - Part(i, "fatigue");
            var picked = Select(pool, s.RowSize, Key);
            if (picked.Count < s.AcclaimedRowMinItems) return row;
            row.Items = picked.Select(i => Item(i, AcclaimedReason(i), Key(i))).ToList();
            return row;
        }

        private static double Part(Scored item, string name) => item.Parts.TryGetValue(name, out var v) ? v : 0.0;

        /// Rows in fill order; empty rows are left out. Fill: New for you, Top picks (minus each leading seed's held
        /// links), Because, Anime, genres, Acclaimed. Display: New for you, Top picks, Anime, Because and genre rows
        /// interleaved, Acclaimed.
        public List<RecommendationRow> Build(IReadOnlyList<Scored> eligible)
        {
            var newForYou = NewForYou(eligible);
            var seeds = RotatedSeeds();
            var held = Reserve(eligible, seeds);
            var top = TopPicks(eligible, held);
            var because = Because(eligible, seeds);
            var anime = Anime(eligible);
            var genres = Genres(eligible);
            var acclaimed = Acclaimed(eligible);
            var rows = new List<RecommendationRow> { newForYou, top, anime };
            for (var i = 0; i < Math.Max(because.Count, genres.Count); i++)
            {
                if (i < because.Count) rows.Add(because[i]);
                if (i < genres.Count) rows.Add(genres[i]);
            }
            rows.Add(acclaimed);
            return rows.Where(r => r.Items.Count > 0).ToList();
        }
    }
}
