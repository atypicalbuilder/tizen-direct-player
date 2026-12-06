// What the discovery feed showed recently, so the feed rotates instead of showing the same titles and rows forever.
// Titles collect impressions (once per day of use at most) and pick up a fatigue penalty that fades over a few weeks;
// "Because you watched" seeds and genre rows remember when they were last featured so other ones get a turn.
// One small JSON value in the key-value store, capped and pruned, so it stays tiny on the RU7100.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Ru7100.Core.Discovery
{
    public sealed class ImpressionHistory
    {
        public sealed class Entry
        {
            public DateTimeOffset FirstShownAt { get; set; }
            public DateTimeOffset LastShownAt { get; set; }
            public DateTimeOffset? PreviousShownAt { get; set; }
            public int ShowCount { get; set; }
        }

        /// The stored value.
        public sealed class State
        {
            public Dictionary<string, Entry> Titles { get; set; } = new Dictionary<string, Entry>(StringComparer.Ordinal);
            public Dictionary<string, DateTimeOffset> SeedLastUsed { get; set; } = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            public Dictionary<string, DateTimeOffset> GenreLastUsed { get; set; } = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        }

        public const int MaxTitles = 600;
        public const int MaxRows = 100;
        public static readonly TimeSpan Keep = TimeSpan.FromDays(45);

        private readonly DiscoverySettings settings;
        private State state;

        public ImpressionHistory(DiscoverySettings settings = null, State state = null)
        {
            this.settings = settings ?? new DiscoverySettings();
            this.state = Clean(state);
        }

        public static async Task<ImpressionHistory> LoadAsync(IKeyValueStore store, DiscoverySettings settings, CancellationToken token)
        {
            var loaded = await StoreJson.ReadAsync<State>(store, DiscoveryKeys.Impressions, token).ConfigureAwait(false);
            return new ImpressionHistory(settings, loaded);
        }

        public Task SaveAsync(IKeyValueStore store, DateTimeOffset now, CancellationToken token)
        {
            Prune(now);
            return StoreJson.WriteAsync(store, DiscoveryKeys.Impressions, state, token);
        }

        public int Count => state.Titles.Count;

        public Entry Get(string id) => id != null && state.Titles.TryGetValue(id, out var e) ? e : null;

        public DateTimeOffset? SeedLastUsed(string id) => id != null && state.SeedLastUsed.TryGetValue(id, out var at) ? at : (DateTimeOffset?)null;

        public DateTimeOffset? GenreLastUsed(string genre) => genre != null && state.GenreLastUsed.TryGetValue(genre, out var at) ? at : (DateTimeOffset?)null;

        /// Score penalty (0..FatigueMax) for a title shown on several days without the viewer taking it up.
        /// An impression recorded within the current ImpressionMinGapHours window is not counted yet, so repeated
        /// refreshes on the same day produce the same ranking and do not reshuffle mid-day.
        public double Fatigue(string id, DateTimeOffset now)
        {
            var e = Get(id);
            if (e == null) return 0.0;
            var gap = TimeSpan.FromHours(Math.Max(0, settings.ImpressionMinGapHours));
            if (gap > TimeSpan.Zero && now - e.LastShownAt < gap)
            {
                var priorCount = e.ShowCount - 1;
                if (priorCount <= 1) return 0.0;
                var priorAt = e.PreviousShownAt ?? e.LastShownAt;
                return FatigueFor(priorCount, (now - priorAt).TotalDays, settings);
            }
            return FatigueFor(e.ShowCount, (now - e.LastShownAt).TotalDays, settings);
        }

        public static double FatigueFor(int showCount, double daysSinceShown, DiscoverySettings s)
        {
            if (showCount <= 1) return 0.0;
            var gentleSteps = Math.Min(showCount, s.FatigueStrongAfter) - 1;
            var strongSteps = Math.Max(0, showCount - s.FatigueStrongAfter);
            var penalty = Math.Min(s.FatigueMax, s.FatigueGentle * gentleSteps + s.FatigueStrong * strongSteps);
            if (s.FatigueRecoveryDays <= 0) return penalty;
            var recovery = Math.Max(0.0, 1.0 - Math.Max(0.0, daysSinceShown) / s.FatigueRecoveryDays);
            return penalty * recovery;
        }

        /// How far a seed or genre row featured on an earlier day is held back (0 when used today or never).
        public double RowCooldown(DateTimeOffset? lastUsed, DateTimeOffset now)
        {
            if (lastUsed == null || settings.RowCooldownDays <= 0) return 0.0;
            var days = (now.UtcDateTime.Date - lastUsed.Value.UtcDateTime.Date).TotalDays;
            if (days < 1) return 0.0;
            return settings.RowCooldown * Math.Max(0.0, 1.0 - (days - 1) / settings.RowCooldownDays);
        }

        /// Records one refresh: titles shown (an impression counts only after ImpressionMinGapHours), and the seeds and
        /// genres that had rows.
        public void Record(IEnumerable<string> titleIds, IEnumerable<string> seeds, IEnumerable<string> genres, DateTimeOffset now)
        {
            var gap = TimeSpan.FromHours(Math.Max(0, settings.ImpressionMinGapHours));
            foreach (var id in (titleIds ?? Enumerable.Empty<string>()).Where(i => !string.IsNullOrEmpty(i)).Distinct(StringComparer.Ordinal))
            {
                if (!state.Titles.TryGetValue(id, out var e))
                {
                    state.Titles[id] = new Entry { FirstShownAt = now, LastShownAt = now, ShowCount = 1 };
                    continue;
                }
                if (now - e.LastShownAt >= gap)
                {
                    // A title that rested long enough to recover fully starts over.
                    if (settings.FatigueRecoveryDays > 0 && (now - e.LastShownAt).TotalDays >= settings.FatigueRecoveryDays)
                    {
                        e.FirstShownAt = now;
                        e.PreviousShownAt = null;
                        e.ShowCount = 0;
                    }
                    else
                    {
                        e.PreviousShownAt = e.LastShownAt;
                    }
                    e.ShowCount++;
                    e.LastShownAt = now;
                }
            }
            foreach (var seed in seeds ?? Enumerable.Empty<string>())
                if (!string.IsNullOrEmpty(seed)) state.SeedLastUsed[seed] = now;
            foreach (var genre in genres ?? Enumerable.Empty<string>())
                if (!string.IsNullOrEmpty(genre)) state.GenreLastUsed[genre] = now;
        }

        /// Drops entries older than Keep, then the least recently shown beyond the caps.
        public void Prune(DateTimeOffset now)
        {
            state.Titles = state.Titles.Where(p => p.Value != null && now - p.Value.LastShownAt <= Keep)
                .OrderByDescending(p => p.Value.LastShownAt).ThenBy(p => p.Key, StringComparer.Ordinal).Take(MaxTitles)
                .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
            state.SeedLastUsed = Recent(state.SeedLastUsed, now);
            state.GenreLastUsed = Recent(state.GenreLastUsed, now);
        }

        private static Dictionary<string, DateTimeOffset> Recent(Dictionary<string, DateTimeOffset> values, DateTimeOffset now) =>
            values.Where(p => now - p.Value <= Keep).OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal).Take(MaxRows)
                .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);

        private static State Clean(State s)
        {
            s = s ?? new State();
            s.Titles = s.Titles == null
                ? new Dictionary<string, Entry>(StringComparer.Ordinal)
                : s.Titles.Where(p => !string.IsNullOrEmpty(p.Key) && p.Value != null).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
            s.SeedLastUsed = s.SeedLastUsed == null ? new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal) : new Dictionary<string, DateTimeOffset>(s.SeedLastUsed, StringComparer.Ordinal);
            s.GenreLastUsed = s.GenreLastUsed == null ? new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal) : new Dictionary<string, DateTimeOffset>(s.GenreLastUsed, StringComparer.Ordinal);
            return s;
        }
    }

    /// Deterministic day-based exploration: the same title gets the same offset all day and a new one tomorrow.
    /// Hand-rolled FNV-1a, because string.GetHashCode is randomised per process.
    public static class DailyJitter
    {
        public static string Day(DateTimeOffset now) => now.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        /// A value in [-1, 1] for (day, key).
        public static double Unit(DateTimeOffset now, string key)
        {
            unchecked
            {
                uint hash = 2166136261;
                foreach (var b in Encoding.UTF8.GetBytes(Day(now) + "|" + (key ?? "")))
                {
                    hash ^= b;
                    hash *= 16777619;
                }
                // Final avalanche so neighbouring ids spread over the whole range.
                hash ^= hash >> 15;
                hash *= 2246822519;
                hash ^= hash >> 13;
                return hash / (double)uint.MaxValue * 2.0 - 1.0;
            }
        }

        public static double Of(DateTimeOffset now, string key, double amplitude) => amplitude <= 0 ? 0.0 : Unit(now, key) * amplitude;
    }
}
