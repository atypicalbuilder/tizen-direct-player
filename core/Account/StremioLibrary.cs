using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Ru7100.Core.Account
{
    public sealed class NewEpisode
    {
        public string SeriesId { get; set; }
        public string SeriesName { get; set; }
        public VideoInfo Video { get; set; }
    }

    /// Stremio library on api.strem.io (C1-C9, D1-D5).
    ///
    /// Every write (library edits and playback progress) goes through one ordered, persisted outbox
    /// (E5). Reads come from the server when reachable and fall back to the last cached copy; queued
    /// writes that have not reached the server yet are overlaid on what is returned, so the TV shows
    /// its own changes while offline. Raw libraryItem JSON is kept, so fields Stremio adds survive.
    public sealed class StremioLibrary : ILibrary
    {
        public const int NewEpisodeConcurrency = 4;
        public const int DefaultNewEpisodeLimit = 20;

        readonly StremioApiClient api;
        readonly IStremioAuthKeyProvider auth;
        readonly IKeyValueStore store;
        readonly ICatalog catalog;
        readonly Func<DateTimeOffset> now;
        readonly OutboxQueue outbox;
        readonly object cacheSync = new object();
        readonly SemaphoreSlim cacheWriteGate = new SemaphoreSlim(1, 1);
        Dictionary<string, JObject> cache = new Dictionary<string, JObject>(StringComparer.Ordinal);
        List<string> cacheOrder = new List<string>();
        bool loaded;
        string lastPersistedJson;

        public StremioLibrary(StremioApiClient api, IStremioAuthKeyProvider auth, IKeyValueStore store, ICatalog catalog, Func<DateTimeOffset> now = null)
        {
            this.api = api ?? throw new ArgumentNullException(nameof(api));
            this.auth = auth ?? throw new ArgumentNullException(nameof(auth));
            this.store = store ?? throw new ArgumentNullException(nameof(store));
            this.catalog = catalog;
            this.now = now ?? (() => DateTimeOffset.UtcNow);
            outbox = new OutboxQueue(store, AccountKeys.StremioOutbox, ApplyRemoteAsync, LibraryOps.CanReplace);
            if (auth is StremioAccount account)
            {
                // Signing out keeps the library: it is the TV's own (Stremio is optional sync).
                // Just linked: the next read waits for the account's library instead of serving the TV's own copy, so
                // Home shows the account's rows as soon as the sign-in screen closes.
                account.SignedIn += (sender, args) =>
                {
                    lock (cacheSync)
                    {
                        lastFetchedAt = null;
                        fetchBeforeServing = true;
                        fetchAllInFlight = null;   // a fetch begun before the link would answer "not signed in"
                    }
                };
            }
        }

        /// Drops the cached library and every queued write (memory and store).
        public async Task ResetAsync(CancellationToken token)
        {
            ResetMemory();
            await outbox.ClearAsync(token).ConfigureAwait(false);
            await PersistCacheAsync(token).ConfigureAwait(false);
        }

        void ResetMemory()
        {
            lock (cacheSync)
            {
                cache = new Dictionary<string, JObject>(StringComparer.Ordinal);
                cacheOrder = new List<string>();
                loaded = true;
                lastPersistedJson = null;
            }
            outbox.ClearInMemory();
        }

        /// Latest sync failure (E5 historyError). Writes stay queued while this is a transient error.
        public string LastSyncError => outbox.LastError;
        public int PendingWrites => outbox.Count;
        public IReadOnlyList<JObject> PendingOperations => outbox.Snapshot();

        public async Task InitializeAsync(CancellationToken token)
        {
            await outbox.LoadAsync(token).ConfigureAwait(false);
            await LoadCacheAsync(token).ConfigureAwait(false);
        }

        /// Replays queued writes. Call on startup, when the network returns, and periodically.
        /// Returns true when everything has been written.
        public async Task<bool> FlushAsync(CancellationToken token)
        {
            await EnsureLoadedAsync(token).ConfigureAwait(false);
            return await outbox.DrainAsync(token).ConfigureAwait(false);
        }

        /// Queues a write and tries to send it (and anything before it). Never throws for sync errors.
        public async Task<bool> EnqueueAsync(JObject operation, CancellationToken token)
        {
            await EnsureLoadedAsync(token).ConfigureAwait(false);
            await SaveLocallyAsync(operation, token).ConfigureAwait(false);
            return await outbox.EnqueueAsync(operation, token).ConfigureAwait(false);
        }

        /// The saved copy is the TV's library (Stremio is optional sync): every change lands in it at once, so nothing
        /// depends on the send queue, which keeps only its newest OutboxQueue.DefaultMaxEntries writes while no account
        /// takes them.
        async Task SaveLocallyAsync(JObject op, CancellationToken token)
        {
            var id = LibraryOps.MetaId(op);
            if (id == null) return;
            JObject existing;
            lock (cacheSync) existing = cache.TryGetValue(id, out var cached) ? (JObject)cached.DeepClone() : null;
            JObject updated;
            try { updated = LibraryOps.ApplyTo(existing, op, now()); }
            catch (Exception) { return; }   // the send queue reports a bad write
            if (updated != null) await UpdateCacheAsync(id, updated, token).ConfigureAwait(false);
        }

        // ---- reads ----

        /// C1: all movie/series items that are not removed, plus temp items (continue-watching only). stremio-core's
        /// Continue watching takes items with "!removed || temp", which suggests a title watched without being added is
        /// stored as removed and temp; dropping every removed item here would hide those from Home. Callers that mean
        /// "in the library" check !Removed && !Temp.
        public async Task<IReadOnlyList<LibraryEntry>> GetAllAsync(CancellationToken token)
        {
            var items = await GetAllRawAsync(token).ConfigureAwait(false);
            return items.Select(LibraryRules.ToEntry).Where(e => e != null && (!e.Removed || e.Temp)).ToList();
        }

        /// How long a fetched copy of the account's library answers reads before the next read refreshes it.
        public static readonly TimeSpan FreshFor = TimeSpan.FromSeconds(60);

        // Guarded by cacheSync.
        private DateTimeOffset? lastFetchedAt;   // last full fetch that succeeded
        private bool fetchAttempted;
        private bool fetchBeforeServing;
        private Task fetchAllInFlight;

        /// Raw libraryItem objects (removed ones included), with pending writes overlaid.
        ///
        /// The saved library answers at once (Continue watching shows without waiting for Stremio). When the last fetch
        /// is older than FreshFor, the read starts a refresh behind it and later reads see the refreshed copy; a refresh
        /// that failed (offline, or not signed in yet) is tried again behind the next read, so the library catches up
        /// without a restart. A read waits for the account only on the very first fetch with nothing saved, and once
        /// right after linking an account.
        public async Task<IReadOnlyList<JObject>> GetAllRawAsync(CancellationToken token)
        {
            await EnsureLoadedAsync(token).ConfigureAwait(false);
            bool waitForAccount, fresh, attempted;
            var at = now();
            lock (cacheSync)
            {
                waitForAccount = fetchBeforeServing;
                fetchBeforeServing = false;   // one wait only: if this fetch fails, later reads serve the saved copy again
                fresh = lastFetchedAt.HasValue && at >= lastFetchedAt.Value && at - lastFetchedAt.Value < FreshFor;
                attempted = fetchAttempted;
            }
            if (!waitForAccount)
            {
                var cached = Overlay(null);
                if (fresh) return cached;
                if (cached.Count > 0 || attempted)
                {
                    RefreshBehind();
                    return cached;
                }
            }
            await FetchAllSharedAsync(token).ConfigureAwait(false);
            return Overlay(null);
        }

        void RefreshBehind()
        {
            FetchAllSharedAsync(CancellationToken.None).ContinueWith(t => { var ignored = t.Exception; },
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        /// One full-library fetch at a time: Home, Search and the recommendations asking together share it (each
        /// used to send its own datastoreGet and rewrite the whole cache). A caller's cancel only stops its wait.
        private Task FetchAllSharedAsync(CancellationToken token)
        {
            Task task;
            lock (cacheSync)
            {
                if (fetchAllInFlight == null || fetchAllInFlight.IsCompleted)
                    fetchAllInFlight = Task.Run(() => FetchAllAsync(CancellationToken.None));
                task = fetchAllInFlight;
            }
            return Ru7100.Core.Addons.TaskUtil.WithCancellation(task, token);
        }

        private async Task FetchAllAsync(CancellationToken token)
        {
            lock (cacheSync) fetchAttempted = true;
            try
            {
                var key = await auth.GetAuthKeyAsync(token).ConfigureAwait(false);
                var result = await api.PostAsync("datastoreGet", new JObject
                {
                    ["authKey"] = key,
                    ["collection"] = "libraryItem",
                    ["ids"] = new JArray(),
                    ["all"] = true,
                }, token).ConfigureAwait(false);
                var items = (result as JArray ?? new JArray()).OfType<JObject>().ToList();
                await ReplaceCacheAsync(items, token).ConfigureAwait(false);
                lock (cacheSync) lastFetchedAt = now();
            }
            catch (Exception error) when (OutboxQueue.IsTransient(error) && !token.IsCancellationRequested)
            {
                // Offline: serve the cached copy.
            }
        }

        public async Task<LibraryEntry> GetAsync(string id, CancellationToken token)
        {
            var raw = await GetRawAsync(id, token).ConfigureAwait(false);
            return LibraryRules.ToEntry(raw);
        }

        public async Task<JObject> GetRawAsync(string id, CancellationToken token)
        {
            await EnsureLoadedAsync(token).ConfigureAwait(false);
            try
            {
                var item = await FetchRemoteAsync(id, token).ConfigureAwait(false);
                await MergeRemoteAsync(id, item, false, null, token).ConfigureAwait(false);
            }
            catch (Exception error) when (OutboxQueue.IsTransient(error) && !token.IsCancellationRequested)
            {
            }
            return Overlay(id).FirstOrDefault();
        }

        // ---- edits (D3-D5) ----

        public Task AddAsync(MetaDetail meta, CancellationToken token)
        {
            RequireMeta(meta);
            return EnqueueAsync(LibraryOps.Create(LibraryOps.Add, meta, false, now()), token);
        }

        public async Task RemoveAsync(string id, CancellationToken token)
        {
            await EnsureLoadedAsync(token).ConfigureAwait(false);
            var known = Overlay(id).FirstOrDefault();
            var op = known != null
                ? LibraryOps.CreateFromItem(LibraryOps.Remove, known, now())
                : LibraryOps.CreateForId(LibraryOps.Remove, id, now());
            await EnqueueAsync(op, token).ConfigureAwait(false);
        }

        /// D3: noNotif = !enabled. Like the original, this also (re)adds the item to the library.
        public async Task SetNotificationsAsync(string id, bool enabled, CancellationToken token)
        {
            await EnsureLoadedAsync(token).ConfigureAwait(false);
            var known = Overlay(id).FirstOrDefault();
            MetaDetail meta = null;
            if (known == null && catalog != null)
            {
                try { meta = await catalog.GetMetaAsync(MediaType.Series, id, token).ConfigureAwait(false); }
                catch (Exception) when (!token.IsCancellationRequested) { }
            }
            var op = known != null ? LibraryOps.CreateFromItem(LibraryOps.Notifications, known, now())
                : meta != null ? LibraryOps.Create(LibraryOps.Notifications, meta, false, now())
                : LibraryOps.CreateForId(LibraryOps.Notifications, id, now());
            op["enabled"] = enabled;
            await EnqueueAsync(op, token).ConfigureAwait(false);
        }

        /// D4/D5. For series, videoId must be one of meta.Videos.
        public Task MarkWatchedAsync(MetaDetail meta, string videoId, bool watched, CancellationToken token)
        {
            RequireMeta(meta);
            var op = LibraryOps.Create(LibraryOps.Watched, meta, meta.Summary.Type == MediaType.Series, now());
            if (meta.Summary.Type == MediaType.Series)
            {
                var video = LibraryRules.FindVideo(meta, videoId);
                if (video == null) throw new ArgumentException("Episode not found: " + videoId, nameof(videoId));
                op["videoId"] = video.Id;
                op["season"] = video.Season;
                op["episode"] = video.Episode;
                op["released"] = video.Released.HasValue ? IsoTime.Format(video.Released.Value) : null;
            }
            else
            {
                op["videoId"] = meta.Summary.Id;
            }
            op["watched"] = watched;
            return EnqueueAsync(op, token);
        }

        // ---- rules ----

        public bool IsWatched(LibraryEntry entry, MetaDetail meta, string videoId)
        {
            if (entry == null) return false;
            if (entry.Type == MediaType.Series)
                return WatchedIds(meta, entry.State?.Watched).Contains(videoId ?? "");
            return (entry.State?.FlaggedWatched ?? 0) > 0 || (entry.State?.TimesWatched ?? 0) > 0;
        }

        /// The watched episode ids of one series, decoded once per (metadata, watched string) instead of once per
        /// episode row: every IsWatched call used to sort the whole series and inflate its bitfield again.
        sealed class WatchedMemo
        {
            public MetaDetail Meta;
            public int VideoCount;
            public string Watched;
            public HashSet<string> Ids;
        }

        WatchedMemo watchedMemo;

        HashSet<string> WatchedIds(MetaDetail meta, string watched)
        {
            var count = meta?.Videos?.Count ?? 0;
            var memo = Volatile.Read(ref watchedMemo);
            if (memo != null && ReferenceEquals(memo.Meta, meta) && memo.VideoCount == count && string.Equals(memo.Watched, watched, StringComparison.Ordinal))
                return memo.Ids;
            var state = LibraryRules.EpisodeState(meta, watched);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var all = state.VideoIds;
            for (var i = 0; i < all.Count; i++)
            {
                var id = all[i] ?? "";
                if (seen.Add(id) && state.Get(i))   // GetVideo reads the first index of an id
                    ids.Add(id);
            }
            Volatile.Write(ref watchedMemo, new WatchedMemo { Meta = meta, VideoCount = count, Watched = watched, Ids = ids });
            return ids;
        }

        /// C5. Null for movies and when the series has nothing left to watch.
        public VideoInfo NextVideo(LibraryEntry entry, MetaDetail meta)
        {
            if (meta?.Summary?.Type != MediaType.Series) return null;
            return LibraryRules.NextLibraryVideo(meta, entry?.State?.VideoId, entry?.State?.Watched, now());
        }

        /// C4. meta may be null for movies (and yields Library for series whose metadata failed).
        public LibraryStatus GetStatus(LibraryEntry entry, MetaDetail meta) => LibraryRules.Status(entry, meta, now());

        public static double ProgressPercent(LibraryEntry entry) => LibraryRules.ProgressPercent(entry?.State);

        public static bool NotificationsEnabled(LibraryEntry entry) => !(entry?.State?.NoNotif ?? false);

        /// C9.
        public bool IsNewEpisode(VideoInfo video, LibraryEntry entry) => LibraryRules.IsNewEpisode(video, entry);

        // ---- new episodes (C8) ----

        /// C8. isAvailable must return true only when streams exist and at least one survives ranking
        /// (episodic, anime check from F11). Results are sorted newest first. With acknowledge, the
        /// reported ids are stored as announced so sinceLastCheck skips them next time.
        public async Task<IReadOnlyList<NewEpisode>> GetNewEpisodesAsync(
            Func<MetaDetail, VideoInfo, CancellationToken, Task<bool>> isAvailable,
            CancellationToken token,
            string query = null,
            bool sinceLastCheck = false,
            bool acknowledge = false,
            int limit = DefaultNewEpisodeLimit)
        {
            if (isAvailable == null) throw new ArgumentNullException(nameof(isAvailable));
            if (catalog == null) throw new InvalidOperationException("A catalog is required for new episodes.");
            var announced = (JObject)(await StremioAlerts.ReadAsync(store, token).ConfigureAwait(false))["announced"];
            var newlyAnnounced = new Dictionary<string, string>(StringComparer.Ordinal);
            var entries = (await GetAllAsync(token).ConfigureAwait(false))
                .Where(e => e.Type == MediaType.Series && (!e.Removed || e.Temp) && !(e.State?.NoNotif ?? false)
                    && (query == null || (e.Name ?? "").IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0))
                .ToList();
            var found = new List<NewEpisode>();
            var foundSync = new object();
            bool exhausted = false;
            var current = now();

            using (var gate = new SemaphoreSlim(NewEpisodeConcurrency, NewEpisodeConcurrency))
            {
                var tasks = entries.Select(async entry =>
                {
                    await gate.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        if (Volatile.Read(ref exhausted)) return;
                        MetaDetail meta;
                        try { meta = await catalog.GetMetaAsync(MediaType.Series, entry.Id, token).ConfigureAwait(false); }
                        catch (Exception) when (!token.IsCancellationRequested) { return; }
                        if (meta == null) return;
                        var watched = LibraryRules.EpisodeState(meta, entry.State?.Watched);
                        var baseline = entry.State?.LastWatched ?? entry.Created;
                        foreach (var video in LibraryRules.ReleasedVideos(meta, current))
                        {
                            lock (foundSync)
                            {
                                if (found.Count >= limit) { exhausted = true; return; }
                            }
                            if (watched.GetVideo(video.Id) || (video.Released.HasValue && video.Released.Value <= baseline)) continue;
                            if (sinceLastCheck) { lock (foundSync) { if (announced[video.Id] != null) continue; } }
                            bool available;
                            try { available = await isAvailable(meta, video, token).ConfigureAwait(false); }
                            catch (Exception) when (!token.IsCancellationRequested) { available = false; }
                            if (!available) continue;
                            lock (foundSync)
                            {
                                found.Add(new NewEpisode { SeriesId = meta.Summary?.Id ?? entry.Id, SeriesName = meta.Summary?.Name ?? entry.Name, Video = video });
                                if (acknowledge) newlyAnnounced[video.Id] = IsoTime.Format(now());
                            }
                        }
                    }
                    finally
                    {
                        gate.Release();
                    }
                }).ToList();
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }

            var sorted = found.OrderByDescending(f => f.Video.Released?.ToUnixTimeMilliseconds() ?? 0).ToList();
            if (acknowledge && newlyAnnounced.Count > 0) await StremioAlerts.AnnounceAsync(store, newlyAnnounced, token).ConfigureAwait(false);
            return sorted;
        }

        /// Marks video ids as announced (stremio-alerts.json equivalent).
        public Task AcknowledgeAsync(IEnumerable<string> videoIds, CancellationToken token)
        {
            var at = IsoTime.Format(now());
            return StremioAlerts.AnnounceAsync(store, (videoIds ?? Enumerable.Empty<string>()).Select(id => new KeyValuePair<string, string>(id, at)).ToList(), token);
        }

        public async Task<IReadOnlyCollection<string>> GetAnnouncedAsync(CancellationToken token)
        {
            var alerts = await StremioAlerts.ReadAsync(store, token).ConfigureAwait(false);
            return ((JObject)alerts["announced"]).Properties().Select(p => p.Name).ToList();
        }

        // ---- remote writes (D1, D2) ----

        async Task<JObject> FetchRemoteAsync(string id, CancellationToken token)
        {
            var key = await auth.GetAuthKeyAsync(token).ConfigureAwait(false);
            var result = await api.PostAsync("datastoreGet", new JObject
            {
                ["authKey"] = key,
                ["collection"] = "libraryItem",
                ["ids"] = new JArray(id),
                ["all"] = false,
            }, token).ConfigureAwait(false);
            return (result as JArray)?.OfType<JObject>().FirstOrDefault();
        }

        async Task ApplyRemoteAsync(JObject op, CancellationToken token)
        {
            string id = LibraryOps.MetaId(op);
            JObject existing;
            try
            {
                existing = await FetchRemoteAsync(id, token).ConfigureAwait(false);
            }
            catch (StremioApiException error) when (!error.IsTransient)
            {
                // datastoreGet depends only on the auth key, never on the op: a rejected session must
                // not use up the op's attempts. Keep it queued until the account works again.
                throw new StremioApiException(error.Message, true, error.HttpStatus, error);
            }
            var merged = LibraryOps.ApplyTo(existing, op, now());
            if (merged == null)
            {
                await MergeRemoteAsync(id, existing, false, op, token).ConfigureAwait(false);
                return;
            }
            var key = await auth.GetAuthKeyAsync(token).ConfigureAwait(false);
            await api.PostAsync("datastorePut", new JObject
            {
                ["authKey"] = key,
                ["collection"] = "libraryItem",
                ["changes"] = new JArray(merged),
            }, token).ConfigureAwait(false);
            await MergeRemoteAsync(id, merged, true, op, token).ConfigureAwait(false);
        }

        // ---- cache + overlay ----

        async Task EnsureLoadedAsync(CancellationToken token)
        {
            if (loaded) return;
            await InitializeAsync(token).ConfigureAwait(false);
        }

        async Task LoadCacheAsync(CancellationToken token)
        {
            var saved = await StoreJson.ReadAsync(store, AccountKeys.StremioLibraryCache, token).ConfigureAwait(false) as JArray;
            lock (cacheSync)
            {
                if (loaded) return;
                if (saved != null) SetCache(saved.OfType<JObject>());
                loaded = true;
            }
        }

        void SetCache(IEnumerable<JObject> items)
        {
            cache = new Dictionary<string, JObject>(StringComparer.Ordinal);
            cacheOrder = new List<string>();
            foreach (var item in items)
            {
                var id = LibraryRules.StringOrNull(item["_id"]);
                if (id == null) continue;
                if (!cache.ContainsKey(id)) cacheOrder.Add(id);
                cache[id] = item;
            }
        }

        /// Takes in the account's library: per title the newer copy wins, and titles only the TV has stay (the TV's
        /// library is the source of truth; the account may not have them yet).
        async Task ReplaceCacheAsync(IReadOnlyList<JObject> items, CancellationToken token)
        {
            var pending = outbox.Snapshot();
            lock (cacheSync)
            {
                var merged = new List<JObject>();
                var fromAccount = new HashSet<string>(StringComparer.Ordinal);
                foreach (var remote in items)
                {
                    var id = LibraryRules.StringOrNull(remote["_id"]);
                    if (id == null) { merged.Add(remote); continue; }
                    if (!fromAccount.Add(id)) continue;
                    cache.TryGetValue(id, out var local);
                    merged.Add(Newer(id, local, remote, false, pending, null) ?? local);
                }
                merged.AddRange(cacheOrder.Where(id => !fromAccount.Contains(id)).Select(id => cache[id]));
                SetCache(merged);
            }
            await PersistCacheAsync(token).ConfigureAwait(false);
        }

        /// Takes the account's copy of one title when it is newer than the TV's. remoteWinsTie: the copy the TV just
        /// wrote (it holds the TV's change). A title the account lacks (remote null) is never dropped.
        async Task MergeRemoteAsync(string id, JObject remote, bool remoteWinsTie, JObject sending, CancellationToken token)
        {
            if (id == null || remote == null) return;
            var pending = outbox.Snapshot();
            lock (cacheSync)
            {
                cache.TryGetValue(id, out var local);
                var chosen = Newer(id, local, remote, remoteWinsTie, pending, sending);
                if (chosen == null) return;
                if (local == null) cacheOrder.Add(id);
                cache[id] = chosen;
            }
            await PersistCacheAsync(token).ConfigureAwait(false);
        }

        /// The account's copy (with the TV's queued writes folded in) when it wins over the TV's, else null. Newer wins by
        /// _mtime; a tie keeps the TV's copy, whose writes already sit in it. Folding keeps every change the TV made in its
        /// own library: against a newer copy only watched marks still apply (LibraryOps.ApplyTo). sending is the write
        /// that remote already holds.
        JObject Newer(string id, JObject local, JObject remote, bool remoteWinsTie, IReadOnlyList<JObject> pending, JObject sending)
        {
            if (local != null)
            {
                long localMs = IsoTime.EpochMs(local["_mtime"]), remoteMs = IsoTime.EpochMs(remote["_mtime"]);
                if (remoteMs < localMs || (remoteMs == localMs && !remoteWinsTie)) return null;
            }
            var item = (JObject)remote.DeepClone();
            var skipped = sending == null;
            var at = now();
            foreach (var op in pending)
            {
                if (LibraryOps.MetaId(op) != id) continue;
                if (!skipped && JToken.DeepEquals(op, sending)) { skipped = true; continue; }
                try { item = LibraryOps.ApplyTo(item, op, at) ?? item; }
                catch (Exception) { }
            }
            return item;
        }

        /// Saves the TV's own change to one title. Titles are never dropped from the TV's library.
        async Task UpdateCacheAsync(string id, JObject item, CancellationToken token)
        {
            if (item == null) return;
            lock (cacheSync)
            {
                if (!cache.ContainsKey(id)) cacheOrder.Add(id);
                cache[id] = (JObject)item.DeepClone();
            }
            await PersistCacheAsync(token).ConfigureAwait(false);
        }

        async Task PersistCacheAsync(CancellationToken token)
        {
            await cacheWriteGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                // Cached JObjects are never mutated in-place, so snapshotting references avoids DeepClone() over the
                // entire library and skips the flash fsync write completely when the serialized JSON is unchanged.
                List<JObject> snapshot;
                lock (cacheSync)
                {
                    snapshot = new List<JObject>(cacheOrder.Count);
                    for (var i = 0; i < cacheOrder.Count; i++)
                        snapshot.Add(cache[cacheOrder[i]]);
                }
                string json;
                using (var sw = new StringWriter(CultureInfo.InvariantCulture))
                using (var jw = new JsonTextWriter(sw) { Formatting = Formatting.None })
                {
                    jw.WriteStartArray();
                    for (var i = 0; i < snapshot.Count; i++)
                        snapshot[i].WriteTo(jw);
                    jw.WriteEndArray();
                    json = sw.ToString();
                }
                if (string.Equals(json, lastPersistedJson, StringComparison.Ordinal))
                    return;
                await store.WriteAsync(AccountKeys.StremioLibraryCache, json, CancellationToken.None).ConfigureAwait(false);
                lastPersistedJson = json;
            }
            finally
            {
                cacheWriteGate.Release();
            }
        }

        /// Cached items (all, or just onlyId) with queued operations applied in order. Every write is saved into the
        /// cache when it is queued, so a write is replayed only onto a copy older than it (one saved before the write, or
        /// an earlier run's); replaying it onto the copy that already holds it would count a watched mark twice.
        List<JObject> Overlay(string onlyId)
        {
            // Fast path when no outbox writes are pending: cached JObjects are read-only, so skip DeepClone().
            if (outbox.Count == 0)
            {
                lock (cacheSync)
                {
                    if (onlyId != null)
                        return cache.TryGetValue(onlyId, out var one) ? new List<JObject>(1) { one } : new List<JObject>(0);
                    var direct = new List<JObject>(cacheOrder.Count);
                    for (var i = 0; i < cacheOrder.Count; i++)
                        direct.Add(cache[cacheOrder[i]]);
                    return direct;
                }
            }
            var pending = outbox.Snapshot();
            if (pending.Count == 0)
            {
                lock (cacheSync)
                {
                    if (onlyId != null)
                        return cache.TryGetValue(onlyId, out var one) ? new List<JObject>(1) { one } : new List<JObject>(0);
                    var direct = new List<JObject>(cacheOrder.Count);
                    for (var i = 0; i < cacheOrder.Count; i++)
                        direct.Add(cache[cacheOrder[i]]);
                    return direct;
                }
            }
            var items = new Dictionary<string, JObject>(StringComparer.Ordinal);
            var order = new List<string>();
            lock (cacheSync)
            {
                if (onlyId != null)
                {
                    if (cache.TryGetValue(onlyId, out var one))
                    {
                        items[onlyId] = (JObject)one.DeepClone();
                        order.Add(onlyId);
                    }
                }
                else
                {
                    var touchedIds = new HashSet<string>(StringComparer.Ordinal);
                    for (var i = 0; i < pending.Count; i++)
                    {
                        var pid = LibraryOps.MetaId(pending[i]);
                        if (pid != null) touchedIds.Add(pid);
                    }
                    for (var i = 0; i < cacheOrder.Count; i++)
                    {
                        var id = cacheOrder[i];
                        var entry = cache[id];
                        items[id] = touchedIds.Contains(id) ? (JObject)entry.DeepClone() : entry;
                        order.Add(id);
                    }
                }
            }
            var at = now();
            foreach (var op in pending)
            {
                var id = LibraryOps.MetaId(op);
                if (id == null || (onlyId != null && id != onlyId)) continue;
                items.TryGetValue(id, out var existing);
                var opAt = IsoTime.Parse(op["at"]);
                if (existing != null && opAt.HasValue && IsoTime.EpochMs(existing["_mtime"]) >= opAt.Value.ToUnixTimeMilliseconds()) continue;
                JObject updated;
                try { updated = LibraryOps.ApplyTo(existing, op, at); }
                catch (Exception) { continue; }
                if (updated == null) continue;
                if (existing == null) order.Add(id);
                items[id] = updated;
            }
            var result = new List<JObject>(order.Count);
            for (var i = 0; i < order.Count; i++)
                result.Add(items[order[i]]);
            return result;
        }

        static void RequireMeta(MetaDetail meta)
        {
            if (meta?.Summary?.Id == null) throw new ArgumentException("meta.Summary.Id is required", nameof(meta));
        }
    }
}
