// Statistical taste profile built on the TV: fixed per-signal weights, time decay and feature affinities.
// No model is trained. Inputs: the TV's own viewing/feedback events, the Stremio library, and (once) a Netflix seed
// exported on the Mac. Netflix signals fade as in-app activity grows. Port of mac/feed/profile.py.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Ru7100.Core.Api;

namespace Ru7100.Core.Discovery
{
    /// One weighted signal for a title.
    public sealed class TasteSignal
    {
        public string Kind { get; set; }
        public double Weight { get; set; }
        public DateTimeOffset? At { get; set; }
        public string Family { get; set; }    // netflix | netflix_explicit | explicit | inApp | library
    }

    /// A Netflix title as the Mac's one-time import exported it (weights already computed by mac/feed).
    public sealed class NetflixSeedTitle
    {
        public string Id { get; set; }
        public string Type { get; set; }
        public string Name { get; set; }
        public DateTimeOffset? LastAt { get; set; }
        public bool Watched { get; set; }
        public bool Abandoned { get; set; }
        public bool Disliked { get; set; }
        public int? LastSeason { get; set; }
        public List<TasteSignal> Signals { get; set; } = new List<TasteSignal>();
    }

    /// The parts of a Stremio library item the profile reads.
    public sealed class LibraryFact
    {
        public string Id { get; set; }
        public string Type { get; set; }
        public string Name { get; set; }
        public bool Removed { get; set; }
        public bool Temp { get; set; }
        public DateTimeOffset? LastWatched { get; set; }
        public DateTimeOffset? Modified { get; set; }
        public DateTimeOffset? Created { get; set; }
        public int TimesWatched { get; set; }
        public long TimeOffsetMs { get; set; }
        public bool FlaggedWatched { get; set; }
        public long OverallTimeWatchedMs { get; set; }
        public string VideoId { get; set; }
        public bool NoNotifications { get; set; }
    }

    public sealed class TitleState
    {
        public TitleState(string id) { Id = id; }
        public string Id { get; }
        public string Type { get; set; }
        public string Name { get; set; } = "";
        public List<TasteSignal> Signals { get; } = new List<TasteSignal>();
        public HashSet<string> Sources { get; } = new HashSet<string>();
        public double Weight { get; set; }
        public bool Watched { get; set; }          // seen (completed, partially or abandoned): never re-recommend
        public bool Disliked { get; set; }         // latest explicit opinion is negative
        public bool NotInterested { get; set; }
        public bool Abandoned { get; set; }        // series dropped early
        public bool InLibrary { get; set; }
        public bool Notifications { get; set; } = true;
        public DateTimeOffset? LastAt { get; set; }
        public (int Season, int Episode)? LastEpisode { get; set; }
        /// Furthest season reached anywhere (in-app episodes, the library, the Netflix seed).
        public int? NetflixLastSeason { get; set; }
        public int? LastSeason => LastEpisode?.Season > (NetflixLastSeason ?? 0) ? LastEpisode?.Season : NetflixLastSeason ?? LastEpisode?.Season;

        public void Touch(DateTimeOffset? at)
        {
            if (at != null && (LastAt == null || at > LastAt)) LastAt = at;
        }

        public void Reach((int, int)? episode)
        {
            if (episode == null || episode.Value.Item1 <= 0) return;
            if (LastEpisode == null || Compare(episode.Value, LastEpisode.Value) > 0) LastEpisode = episode;
        }

        private static int Compare((int, int) a, (int, int) b) => a.Item1 != b.Item1 ? a.Item1.CompareTo(b.Item1) : a.Item2.CompareTo(b.Item2);
    }

    public static class TitleKeys
    {
        private static readonly Regex SequelSuffix = new Regex(@"\s+(?:\d{1,2}|[ivx]{1,4}|part \w+|chapter \w+|vol(?:ume)? \w+)$", RegexOptions.CultureInvariant);
        private static readonly Regex LeadingArticle = new Regex(@"^(?:the|a|an)\s+", RegexOptions.CultureInvariant);
        private static readonly Regex VideoId = new Regex(@"^(tt\d+)(?::(\d+):(\d+))?$", RegexOptions.CultureInvariant);

        /// Lower-case letters and digits separated by single spaces.
        public static string TitleKey(string value)
        {
            var text = (value ?? "").Normalize(NormalizationForm.FormKC).ToLowerInvariant();
            var sb = new StringBuilder(text.Length);
            foreach (var ch in text) sb.Append(char.IsLetterOrDigit(ch) ? ch : ' ');
            return string.Join(" ", sb.ToString().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries));
        }

        /// Name without subtitle, sequel number or leading article ("The Saw X: Y" -> "saw").
        public static string FranchiseKey(string name)
        {
            var baseName = Regex.Split(name ?? "", ":| - ")[0];
            var key = LeadingArticle.Replace(TitleKey(baseName), "");
            string previous = null;
            while (previous != key)
            {
                previous = key;
                key = SequelSuffix.Replace(key, "").Trim();
            }
            return key.Length > 0 ? key : TitleKey(name ?? "");
        }

        /// Exact key match, or one key is a word-prefix of the other with at least two words.
        public static bool SameFranchise(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
            if (a == b) return true;
            var shorter = a.Length <= b.Length ? a : b;
            var longer = a.Length <= b.Length ? b : a;
            return shorter.Split(' ').Length >= 2 && (longer + " ").StartsWith(shorter + " ", StringComparison.Ordinal);
        }

        public static (int Season, int Episode)? Episode(string videoId)
        {
            var m = VideoId.Match(videoId ?? "");
            if (!m.Success || !m.Groups[2].Success) return null;
            return (int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture));
        }
    }

    /// Collects signals from every input; Finish() returns the TasteProfile.
    public sealed class ProfileBuilder
    {
        private readonly DiscoverySettings settings;
        private readonly SignalWeights w;
        private readonly DateTimeOffset now;
        private readonly Dictionary<string, TitleState> titles = new Dictionary<string, TitleState>(StringComparer.Ordinal);
        public Dictionary<string, int> Coverage { get; } = new Dictionary<string, int>();

        public ProfileBuilder(DiscoverySettings settings, DateTimeOffset now)
        {
            this.settings = settings ?? new DiscoverySettings();
            w = this.settings.Weights;
            this.now = now;
        }

        private TitleState State(string id, string type = null, string name = null)
        {
            if (!titles.TryGetValue(id, out var state)) titles[id] = state = new TitleState(id);
            if (!string.IsNullOrEmpty(type) && state.Type == null) state.Type = type;
            if (!string.IsNullOrEmpty(name) && string.IsNullOrEmpty(state.Name)) state.Name = name;
            return state;
        }

        private static void Add(TitleState state, string kind, double weight, DateTimeOffset? at, string family, string source)
        {
            if (weight != 0) state.Signals.Add(new TasteSignal { Kind = kind, Weight = weight, At = at, Family = family });
            state.Sources.Add(source);
        }

        // ---- Netflix seed (bootstrap, exported once on the Mac) ----

        public ProfileBuilder AddNetflixSeed(IEnumerable<NetflixSeedTitle> seed)
        {
            var count = 0;
            foreach (var title in seed ?? Enumerable.Empty<NetflixSeedTitle>())
            {
                if (title?.Id == null) continue;
                count++;
                var state = State(title.Id, title.Type, title.Name);
                state.Touch(title.LastAt);
                state.Watched |= title.Watched;
                state.Abandoned |= title.Abandoned;
                state.Disliked |= title.Disliked;
                if (title.LastSeason > (state.NetflixLastSeason ?? 0)) state.NetflixLastSeason = title.LastSeason;
                foreach (var s in title.Signals ?? new List<TasteSignal>())
                    Add(state, s.Kind, s.Weight, s.At, s.Family == "netflix_explicit" ? "netflix_explicit" : "netflix", "netflix");
                state.Sources.Add("netflix");
            }
            Coverage["netflixTitles"] = count;
            return this;
        }

        // ---- TV feedback (keeps the profile current) ----

        private static readonly HashSet<string> PlayKinds = new HashSet<string> { FeedbackKinds.PlayStarted, FeedbackKinds.Progress, FeedbackKinds.Completed, FeedbackKinds.Abandoned };
        private static readonly HashSet<string> ClearsNotInterested = new HashSet<string> { FeedbackKinds.ThumbsUp, FeedbackKinds.AddedToLibrary, FeedbackKinds.PlayStarted, FeedbackKinds.Completed };

        public ProfileBuilder AddFeedback(IEnumerable<FeedbackEvent> events)
        {
            var all = (events ?? Enumerable.Empty<FeedbackEvent>()).Where(e => e?.ImdbId != null).ToList();
            Coverage["feedbackEvents"] = all.Count;
            var byTitle = all.GroupBy(e => e.ImdbId, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal).ToList();
            Coverage["feedbackTitles"] = byTitle.Count;
            foreach (var group in byTitle)
            {
                var evs = group.OrderBy(e => e.At).ThenBy(e => e.Kind, StringComparer.Ordinal).ToList();
                var series = evs.Any(e => TitleKeys.Episode(e.VideoId) != null);
                var state = State(group.Key, series ? TitleTypes.Series : null);
                var plays = evs.Where(e => PlayKinds.Contains(e.Kind)).ToList();
                foreach (var e in plays)
                {
                    state.Touch(e.At);
                    state.Reach(TitleKeys.Episode(e.VideoId));
                }

                var explicitEvents = evs.Where(e => e.Kind == FeedbackKinds.ThumbsUp || e.Kind == FeedbackKinds.ThumbsDown).ToList();
                if (explicitEvents.Count > 0)
                {
                    var last = explicitEvents[explicitEvents.Count - 1];
                    var up = last.Kind == FeedbackKinds.ThumbsUp;
                    Add(state, last.Kind, up ? w.ThumbsUp : w.ThumbsDown, last.At, "explicit", "tv");
                    state.Disliked = !up;
                }

                var notInterested = evs.Where(e => e.Kind == FeedbackKinds.NotInterested).ToList();
                if (notInterested.Count > 0)
                {
                    var last = notInterested[notInterested.Count - 1];
                    if (!evs.Any(e => e.At > last.At && ClearsNotInterested.Contains(e.Kind)))
                    {
                        state.NotInterested = true;
                        Add(state, FeedbackKinds.NotInterested, w.NotInterested, last.At, "explicit", "tv");
                    }
                }

                var membership = evs.Where(e => e.Kind == FeedbackKinds.AddedToLibrary || e.Kind == FeedbackKinds.Removed).ToList();
                if (membership.Count > 0)
                {
                    var last = membership[membership.Count - 1];
                    if (last.Kind == FeedbackKinds.AddedToLibrary)
                    {
                        state.InLibrary = true;
                        Add(state, last.Kind, w.AddedToLibrary, last.At, "inApp", "tv");
                    }
                    else Add(state, last.Kind, w.RemovedFromLibrary, last.At, "inApp", "tv");
                }

                var completed = evs.Where(e => e.Kind == FeedbackKinds.Completed).ToList();
                if (completed.Count > 0)
                {
                    state.Watched = true;
                    var videos = new HashSet<string>(completed.Select(e => e.VideoId ?? group.Key));
                    var weight = series ? Math.Min(w.CompletedSeriesMax, w.CompletedEpisode * videos.Count) : w.CompletedMovie;
                    Add(state, FeedbackKinds.Completed, weight, completed[completed.Count - 1].At, "inApp", "tv");
                    var rewatched = completed.GroupBy(e => e.VideoId ?? group.Key)
                        .Any(g => (g.Max(e => e.At) - g.Min(e => e.At)).TotalDays >= settings.RewatchMinDays);
                    if (rewatched) Add(state, "rewatch", w.Rewatch, completed[completed.Count - 1].At, "inApp", "tv");
                }
                else
                {
                    var starts = evs.Where(e => e.Kind == FeedbackKinds.PlayStarted).ToList();
                    if (starts.Count > 0) Add(state, FeedbackKinds.PlayStarted, w.PlayStarted, starts[starts.Count - 1].At, "inApp", "tv");
                    var ratios = evs.Where(e => e.Kind == FeedbackKinds.Progress && e.PositionMs != null && e.DurationMs > 0)
                        .Select(e => (Ratio: (double)e.PositionMs.Value / e.DurationMs.Value, e.At)).ToList();
                    if (ratios.Count > 0)
                    {
                        var best = ratios.OrderByDescending(r => r.Ratio).ThenByDescending(r => r.At).First();
                        Add(state, FeedbackKinds.Progress, w.ProgressMax * Math.Min(1.0, best.Ratio), best.At, "inApp", "tv");
                    }
                }

                var abandons = evs.Where(e => e.Kind == FeedbackKinds.Abandoned).ToList();
                if (abandons.Count > 0)
                {
                    var last = abandons[abandons.Count - 1];
                    if (!evs.Any(e => e.Kind == FeedbackKinds.Completed && e.At > last.At))
                        AddAbandon(state, last, series, plays);
                }
            }
            return this;
        }

        private void AddAbandon(TitleState state, FeedbackEvent e, bool series, List<FeedbackEvent> plays)
        {
            bool early;
            if (e.PositionMs != null && e.DurationMs > 0) early = (double)e.PositionMs.Value / e.DurationMs.Value < settings.AbandonEarlyRatio;
            else early = e.PositionMs != null && e.PositionMs.Value < settings.AbandonEarlyMinutes * 60000;
            if (series)
            {
                var videos = new HashSet<string>(plays.Where(p => p.VideoId != null).Select(p => p.VideoId));
                var firstEpisode = TitleKeys.Episode(e.VideoId) == (1, 1) || videos.Count <= 1;
                if (early && firstEpisode)
                {
                    state.Abandoned = true;
                    Add(state, "abandoned_early", w.AbandonedEarly, e.At, "inApp", "tv");
                }
                else if (early) Add(state, "abandoned_early_episode", w.AbandonedEarlyEpisode, e.At, "inApp", "tv");
                else Add(state, "abandoned_late", w.AbandonedLate, e.At, "inApp", "tv");
            }
            else
            {
                state.Watched = true;
                Add(state, early ? "abandoned_early" : "abandoned_late", early ? w.AbandonedEarly : w.AbandonedLate, e.At, "inApp", "tv");
            }
        }

        // ---- Stremio library ----

        public ProfileBuilder AddLibrary(IEnumerable<LibraryFact> items)
        {
            var list = (items ?? Enumerable.Empty<LibraryFact>()).Where(i => i?.Id != null).OrderBy(i => i.Id, StringComparer.Ordinal).ToList();
            Coverage["libraryItems"] = list.Count;
            foreach (var item in list)
            {
                if (item.Removed || item.Temp) continue;
                var type = TitleTypes.IsKnown(item.Type) ? item.Type : null;
                var state = State(item.Id, type, item.Name);
                // For series LastWatched can be the air date of an old episode. Use the
                // viewer's latest activity for recency decay, just like Continue watching.
                var at = item.LastWatched ?? item.Modified ?? item.Created;
                if (type == TitleTypes.Series && item.Modified > at)
                    at = item.Modified;
                state.InLibrary = true;
                Add(state, "library_item", w.LibraryItem, at, "library", "library");
                if (type == TitleTypes.Movie)
                {
                    if (item.FlaggedWatched || item.TimesWatched > 0)
                    {
                        state.Watched = true;
                        state.Touch(at);
                        Add(state, "library_watched", w.LibraryWatchedMovie, at, "library", "library");
                    }
                    else if (item.TimeOffsetMs > 0)
                    {
                        state.Touch(at);
                        Add(state, "library_in_progress", w.LibraryInProgress, at, "library", "library");
                    }
                }
                else if (type == TitleTypes.Series)
                {
                    state.Notifications = !item.NoNotifications;
                    var episode = TitleKeys.Episode(item.VideoId);
                    if (item.TimesWatched > 0 || item.OverallTimeWatchedMs > 0 || episode != null)
                    {
                        state.Watched = true;
                        state.Touch(at);
                        var weight = w.LibraryWatchedSeries + Math.Min(2.0, Math.Log(1 + item.TimesWatched)) * 0.5;
                        Add(state, "library_watched", weight, at, "library", "library");
                        state.Reach(episode);
                    }
                }
            }
            return this;
        }

        // ---- combine ----

        public TasteProfile Finish()
        {
            var activity = new HashSet<string> { "library_watched", "library_in_progress" };
            var inApp = titles.Values.Count(s => s.Sources.Contains("tv") || s.Signals.Any(x => activity.Contains(x.Kind)));
            var factor = w.NetflixFadeAfterTitles > 0 ? Math.Max(w.NetflixFactorFloor, 1.0 - (double)inApp / w.NetflixFadeAfterTitles) : 1.0;
            var h = settings.HalfLives;
            foreach (var state in titles.Values)
            {
                double total = 0;
                foreach (var s in state.Signals)
                {
                    double halfLife;
                    switch (s.Family)
                    {
                        case "netflix": halfLife = h.NetflixDays; break;
                        case "netflix_explicit":
                        case "explicit": halfLife = h.ExplicitDays; break;
                        case "library": halfLife = h.LibraryDays; break;
                        default: halfLife = h.InAppDays; break;
                    }
                    var weight = s.Weight * Decay(s.At, now, halfLife);
                    if (s.Family != null && s.Family.StartsWith("netflix", StringComparison.Ordinal)) weight *= factor;
                    total += weight;
                }
                state.Weight = total;
            }
            return new TasteProfile(titles, settings, now, factor, inApp, Coverage);
        }

        internal static double Decay(DateTimeOffset? at, DateTimeOffset now, double halfLifeDays)
        {
            if (at == null || halfLifeDays <= 0) return 1.0;
            var age = Math.Max(0.0, (now - at.Value).TotalDays);
            return Math.Pow(0.5, age / halfLifeDays);
        }
    }

    /// A strongest-positive feature note: ("genre", "Crime", 0.8), ("director", "Name", 0.6), ...
    public struct AffinityNote
    {
        public AffinityNote(string role, string feature, double value) { Role = role; Feature = feature; Value = value; }
        public string Role { get; }
        public string Feature { get; }
        public double Value { get; }
    }

    public sealed class TasteProfile
    {
        public static readonly string[] Families = { "genre", "genrePair", "person", "country", "era", "type", "keyword" };
        private readonly DiscoverySettings settings;
        private readonly Dictionary<string, Dictionary<string, double>> raw = new Dictionary<string, Dictionary<string, double>>();
        private readonly Dictionary<string, Dictionary<string, double>> normalized = new Dictionary<string, Dictionary<string, double>>();

        internal TasteProfile(Dictionary<string, TitleState> titles, DiscoverySettings settings, DateTimeOffset now, double netflixFactor, int inAppTitles, Dictionary<string, int> coverage)
        {
            Titles = titles;
            this.settings = settings;
            Now = now;
            NetflixFactor = netflixFactor;
            InAppTitles = inAppTitles;
            Coverage = coverage;
            foreach (var f in Families) { raw[f] = new Dictionary<string, double>(); normalized[f] = new Dictionary<string, double>(); }
        }

        public IReadOnlyDictionary<string, TitleState> Titles { get; }
        public DateTimeOffset Now { get; }
        public double NetflixFactor { get; }
        public int InAppTitles { get; }
        public IReadOnlyDictionary<string, int> Coverage { get; }
        public Dictionary<string, TitleFacts> Meta { get; } = new Dictionary<string, TitleFacts>(StringComparer.Ordinal);
        public IReadOnlyList<string> DislikedFranchises { get; private set; } = Array.Empty<string>();
        public bool HasTaste => Titles.Values.Any(s => s.Weight > 0);

        public TitleState Get(string id) => id != null && Titles.TryGetValue(id, out var s) ? s : null;

        /// Why this title must not be recommended in discovery rows, or null.
        public string Exclusion(string id)
        {
            var state = Get(id);
            if (state == null) return null;
            if (state.NotInterested) return "not_interested";
            if (state.Disliked) return "disliked";
            if (state.Watched) return "watched";
            return null;
        }

        public bool FranchiseDisliked(string name)
        {
            var key = TitleKeys.FranchiseKey(name);
            return DislikedFranchises.Any(d => TitleKeys.SameFranchise(key, d));
        }

        public IEnumerable<TitleState> RankedTitles() =>
            Titles.Values.OrderByDescending(s => Math.Abs(s.Weight)).ThenBy(s => s.Id, StringComparer.Ordinal);

        public double Normalized(string family, string feature) =>
            feature != null && normalized[family].TryGetValue(feature, out var v) ? v : 0.0;

        public IReadOnlyList<string> TopFeatures(string family, int count, bool positive = true) =>
            raw[family].Where(p => p.Value != 0 && (p.Value > 0) == positive)
                .OrderByDescending(p => Math.Abs(p.Value)).ThenBy(p => p.Key, StringComparer.Ordinal)
                .Take(count).Select(p => p.Key).ToList();

        /// Strongest positive titles with metadata; near-duplicates in genre go to the back, so Seeds(n) is a prefix of Seeds(m).
        public IReadOnlyList<TitleState> Seeds(int count, double minWeight)
        {
            var distinct = new List<TitleState>();
            var similar = new List<TitleState>();
            foreach (var state in RankedTitles())
            {
                if (state.Weight < minWeight || state.Disliked || state.NotInterested || !Meta.ContainsKey(state.Id)) continue;
                var genres = new HashSet<string>(Meta[state.Id].Genres);
                if (distinct.Any(o => Jaccard(genres, new HashSet<string>(Meta[o.Id].Genres)) >= 0.67)) similar.Add(state);
                else distinct.Add(state);
            }
            return distinct.Concat(similar).Take(count).ToList();
        }

        /// Fills feature affinities from the facts of every profile title. metaFor returns null when unknown.
        public void ComputeAffinities(Func<string, TitleFacts> metaFor)
        {
            var sums = Families.ToDictionary(f => f, f => new Dictionary<string, double>());
            void Bump(string family, string key, double value)
            {
                if (string.IsNullOrEmpty(key)) return;
                sums[family][key] = (sums[family].TryGetValue(key, out var v) ? v : 0) + value;
            }
            foreach (var state in Titles.Values.OrderBy(s => s.Id, StringComparer.Ordinal))
            {
                var meta = metaFor(state.Id);
                if (meta == null) continue;
                Meta[state.Id] = meta;
                if (string.IsNullOrEmpty(state.Name)) state.Name = meta.Name ?? "";
                if (state.Type == null) state.Type = meta.Type;
                var weight = state.Weight;
                if (weight == 0) continue;
                foreach (var g in meta.Genres) Bump("genre", g, weight / meta.Genres.Count);
                var pairs = GenrePairs(meta.Genres);
                foreach (var pair in pairs) Bump("genrePair", pair, weight / pairs.Count);
                var people = new Dictionary<string, double>();
                void Person(IEnumerable<string> names, string role)
                {
                    foreach (var n in names) people[n] = Math.Max(people.TryGetValue(n, out var v) ? v : 0, settings.PersonRoleWeights[role]);
                }
                Person(meta.Directors, "director");
                Person(meta.Writers, "writer");
                Person(meta.Cast.Take(settings.CastLimit), "cast");
                foreach (var p in people) Bump("person", p.Key, weight * p.Value);
                if (meta.Countries.Count > 0) Bump("country", meta.Countries[0], weight);
                if (meta.Year != null) Bump("era", Era(meta.Year.Value), weight);
                if (meta.Type != null) Bump("type", meta.Type, weight);
            }
            foreach (var f in Families)
            {
                raw[f] = sums[f];
                normalized[f] = Normalize(sums[f], sums[f], settings.NegativeNormFloor);
            }
            FindDislikedFranchises();
        }

        /// Genre affinity relative to how common the genre is in the candidate pool, so Drama does not win by being everywhere.
        public void CalibrateGenres(IReadOnlyDictionary<string, int> poolGenreCounts)
        {
            // Likes are calibrated by how common the genre is; dislikes keep their own scale (a disliked genre is
            // disliked however common it is).
            var adjusted = raw["genre"].ToDictionary(p => p.Key, p => p.Value / Math.Sqrt(5 + (poolGenreCounts != null && poolGenreCounts.TryGetValue(p.Key, out var c) ? c : 0)));
            normalized["genre"] = Normalize(adjusted, raw["genre"], settings.NegativeNormFloor);
        }

        private void FindDislikedFranchises()
        {
            var groups = new Dictionary<string, List<TitleState>>();
            foreach (var state in Titles.Values)
            {
                var name = !string.IsNullOrEmpty(state.Name) ? state.Name : Meta.TryGetValue(state.Id, out var m) ? m.Name : null;
                if (string.IsNullOrEmpty(name)) continue;
                var key = TitleKeys.FranchiseKey(name);
                if (!groups.TryGetValue(key, out var list)) groups[key] = list = new List<TitleState>();
                list.Add(state);
            }
            DislikedFranchises = groups.Where(g => g.Value.Any(s => s.Disliked || s.NotInterested) && g.Value.Sum(s => s.Weight) <= settings.DislikedFranchiseThreshold)
                .Select(g => g.Key).OrderBy(k => k, StringComparer.Ordinal).ToList();
        }

        /// Score in [-1, 1] and the strongest positive contributions.
        public (double Score, IReadOnlyList<AffinityNote> Notes) Affinity(TitleFacts c)
        {
            var parts = new Dictionary<string, double>();
            var notes = new List<AffinityNote>();
            if (c.Genres.Count > 0)
            {
                var values = c.Genres.Select(g => (Value: Normalized("genre", g), Genre: g)).ToList();
                parts["genre"] = values.Average(v => v.Value);
                notes.AddRange(values.Where(v => v.Value > 0).Select(v => new AffinityNote("genre", v.Genre, v.Value)));
            }
            // Genre combinations: the best-matching mood counts, a disliked combination pulls down, and a combination the
            // viewer has never watched counts 0 (so a hybrid of two moods ranks below a title that matches one of them).
            var pairs = GenrePairs(c.Genres);
            if (pairs.Count > 0 && normalized["genrePair"].Count > 0)
            {
                var values = pairs.Select(p => Normalized("genrePair", p)).ToList();
                parts["genrePair"] = Math.Max(0.0, values.Max()) + Math.Min(0.0, values.Min());
            }
            var people = c.Directors.Select(n => (Role: "director", Name: n))
                .Concat(c.Writers.Select(n => (Role: "writer", Name: n)))
                .Concat(c.Cast.Take(settings.CastLimit).Select(n => (Role: "cast", Name: n)))
                .Select(p => (p.Role, p.Name, Value: Normalized("person", p.Name))).ToList();
            // People count only when the title shares someone with the profile: most titles share no one, and a zero
            // there must not dilute the other features.
            if (people.Any(p => p.Value != 0))
            {
                parts["person"] = Math.Max(0.0, people.Max(p => p.Value)) + Math.Min(0.0, people.Min(p => p.Value));
                notes.AddRange(people.Where(p => p.Value > 0).Select(p => new AffinityNote(p.Role, p.Name, p.Value)));
            }
            if (c.Countries.Count > 0) parts["country"] = Normalized("country", c.Countries[0]);
            if (c.Year != null) parts["era"] = Normalized("era", Era(c.Year.Value));
            // Centred on the two types, so a viewer of mostly series still gets good movies (and the other way round).
            if (TitleTypes.IsKnown(c.Type))
                parts["type"] = Normalized("type", c.Type) - (Normalized("type", TitleTypes.Movie) + Normalized("type", TitleTypes.Series)) / 2;
            var totalWeight = parts.Keys.Sum(f => FeatureWeight(f));
            if (totalWeight <= 0) totalWeight = 1.0;
            var score = parts.Sum(p => FeatureWeight(p.Key) * p.Value) / totalWeight;
            var ordered = notes.OrderByDescending(n => n.Value).ThenBy(n => n.Role, StringComparer.Ordinal).ThenBy(n => n.Feature, StringComparer.Ordinal).ToList();
            return (Math.Max(-1.0, Math.Min(1.0, score)), ordered);
        }

        public static string Era(int year) => (year / 10 * 10).ToString(CultureInfo.InvariantCulture) + "s";

        private double FeatureWeight(string family) => settings.FeatureWeights != null && settings.FeatureWeights.TryGetValue(family, out var w) ? w : 0.0;

        /// Sorted two-genre combinations ("Action+Sci-Fi"), at most 10 (the first five genres).
        public static IReadOnlyList<string> GenrePairs(IEnumerable<string> genres)
        {
            var list = (genres ?? Enumerable.Empty<string>()).Where(g => !string.IsNullOrWhiteSpace(g)).Select(g => g.Trim())
                .Distinct(StringComparer.Ordinal).Take(5).OrderBy(g => g, StringComparer.Ordinal).ToList();
            var pairs = new List<string>();
            for (var i = 0; i < list.Count; i++)
                for (var j = i + 1; j < list.Count; j++)
                    pairs.Add(list[i] + "+" + list[j]);
            return pairs;
        }

        /// Likes scaled by the strongest like; dislikes (from negativeSource) scaled apart by the strongest dislike, but
        /// at least negativeFloor, so one thumbs down is a real dislike without every small negative becoming -1.
        private static Dictionary<string, double> Normalize(Dictionary<string, double> values, Dictionary<string, double> negativeSource, double negativeFloor)
        {
            var strongest = values.Count == 0 ? 0 : values.Values.Where(v => v > 0).DefaultIfEmpty(0).Max();
            if (strongest <= 0) strongest = 1.0;
            var weakest = negativeSource.Count == 0 ? 0 : -negativeSource.Values.Where(v => v < 0).DefaultIfEmpty(0).Min();
            var negativeScale = Math.Max(weakest, Math.Max(negativeFloor, 1e-9));
            var result = new Dictionary<string, double>(values.Count);
            foreach (var p in values)
            {
                if (p.Value > 0) result[p.Key] = p.Value / strongest;
                else if (p.Value < 0)
                {
                    var rawValue = negativeSource.TryGetValue(p.Key, out var r) ? r : p.Value;
                    result[p.Key] = Math.Max(-1.0, rawValue / negativeScale);
                }
                else result[p.Key] = 0.0;
            }
            return result;
        }

        internal static double Jaccard(ICollection<string> a, ICollection<string> b)
        {
            if (a.Count == 0 && b.Count == 0) return 0.0;
            var inter = a.Count(b.Contains);
            var union = a.Count + b.Count - inter;
            return union == 0 ? 0.0 : (double)inter / union;
        }
    }
}
