using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Ru7100.Core.Playback
{
    // Local to this player. Hiding a card is independent of the account's watch history.
    internal sealed class ViewingHistory
    {
        private const string Key = "playback/viewing-history";
        private sealed class Data
        {
            public HashSet<string> Hidden = new HashSet<string>();
            public Dictionary<string, DateTimeOffset> Mismatches = new Dictionary<string, DateTimeOffset>();
            public Dictionary<string, Release> Releases = new Dictionary<string, Release>();
        }

        private sealed class Release
        {
            public string Video, Group;
            public DateTimeOffset At;
        }

        private readonly IKeyValueStore store;
        private readonly IClock clock;
        private readonly object gate = new object();
        private Data data = new Data();
        private Task writer = Task.CompletedTask;

        public ViewingHistory(IKeyValueStore store, IClock clock)
        {
            this.store = store;
            this.clock = clock;
        }

        public async Task LoadAsync(CancellationToken token)
        {
            var saved = await JsonStore.ReadAsync<Data>(store, Key, token).ConfigureAwait(false);
            if (saved?.Hidden == null || saved.Mismatches == null || saved.Releases == null) return;
            var now = clock.UtcNow;
            foreach (var key in saved.Mismatches.Where(p => p.Value <= now).Select(p => p.Key).ToList())
                saved.Mismatches.Remove(key);
            lock (gate) data = saved;
        }

        public bool Hidden(string id) { lock (gate) return data.Hidden.Contains(id); }

        public void Hide(string id, bool hide)
        {
            lock (gate)
                if (id != null && (hide ? data.Hidden.Add(id) : data.Hidden.Remove(id)))
                    Save();
        }

        // Include file index even for season packs. Never save a direct URL with its access token.
        private static string FileKey(string video, StreamCandidate source, string language)
        {
            var file = source.Identity;
            if (source.InfoHash == null)
                using (var sha = SHA256.Create())
                    file = Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(file)));
            return video + "|" + language + "|" + file;
        }

        public static string AudioKey(bool anime, string preference) =>
            TrackRules.DefaultAudioLanguage(anime) + "/" + TrackRules.Normalize(preference);

        public void AudioChecked(string video, StreamCandidate source, string language, bool mismatch)
        {
            lock (gate)
            {
                if (!mismatch && data.Mismatches.Count == 0) return;
                var key = FileKey(video, source, language);
                if (mismatch)
                {
                    data.Mismatches[key] = clock.UtcNow.AddHours(24);
                    if (data.Mismatches.Count > 256)
                        data.Mismatches.Remove(data.Mismatches.OrderBy(p => p.Value).First().Key);
                }
                else if (!data.Mismatches.Remove(key)) return;
                Save();
            }
        }

        public bool HasMismatches { get { lock (gate) return data.Mismatches.Count > 0; } }

        public HashSet<string> Mismatches(string video, IEnumerable<StreamCandidate> sources, string language)
        {
            var result = new HashSet<string>(StringComparer.Ordinal);
            lock (gate)
            {
                if (data.Mismatches.Count == 0) return result;
                var now = clock.UtcNow;
                foreach (var c in sources)
                    if (data.Mismatches.TryGetValue(FileKey(video, c, language), out var until) && until > now)
                        result.Add(c.Identity);
            }
            return result;
        }

        public static string Group(StreamCandidate source) =>
            ReleaseInfo.Parse(source?.Filename ?? source?.Title?.Split('\n')[0]).Group;

        public void Worked(string show, string video, string group)
        {
            if (string.IsNullOrEmpty(group) || show == null) return;
            lock (gate)
            {
                data.Releases[show] = new Release { Video = video, Group = group, At = clock.UtcNow };
                if (data.Releases.Count > 128)
                    data.Releases.Remove(data.Releases.OrderBy(p => p.Value?.At).First().Key);
                Save();
            }
        }

        public string OtherEpisodeGroup(string show, string video)
        {
            lock (gate)
                return show != null && data.Releases.TryGetValue(show, out var last) && last?.Video != video ? last?.Group : null;
        }

        // Queue snapshots in order. No flash writes on the remote or decoder thread.
        private void Save()
        {
            if (store == null) return;
            writer = writer.ContinueWith(_ =>
            {
                Data snapshot;
                lock (gate) snapshot = new Data
                {
                    Hidden = new HashSet<string>(data.Hidden),
                    Mismatches = new Dictionary<string, DateTimeOffset>(data.Mismatches),
                    Releases = new Dictionary<string, Release>(data.Releases)
                };
                return JsonStore.WriteAsync(store, Key, snapshot, CancellationToken.None);
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
            TaskHelpers.Observe(writer);
        }

        public Task Flushed { get { lock (gate) return writer; } }
    }
}
