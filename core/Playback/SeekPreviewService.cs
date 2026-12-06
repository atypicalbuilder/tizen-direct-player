using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ru7100.Core.Playback.Matroska;
using Ru7100.Core.Ui;

namespace Ru7100.Core.Playback
{
    /// Platform-specific single-scene decoder: turns a tiny self-contained mini-MKV (~50-150 KB, 4 video frames)
    /// into a cached JPEG image path (or file:// URI) usable by the UI painter.
    public interface ISeekFrameDecoder
    {
        Task<string> DecodeMiniMkvAsync(byte[] miniMkv, string cacheKey, CancellationToken token);
        void Evict(string imagePath);
        void ClearSession();
    }

    /// High-performance seek-bar scene preview service:
    /// - Loads the active MKV's Cues index + Chapters once from pinned head/tail bytes (~2 ms).
    /// - Caches up to 48 decoded thumbnails in an LRU (0 ms on repeat scrubs).
    /// - Interactive scrub requests immediately preempt any background work via a single-flight decode gate.
    /// - Speculatively prefetches the next 2 cached scrub steps in the viewer's scrub direction so consecutive
    ///   Left/Right presses flip scenes at 0 ms.
    /// - Gently pre-warms a handful of already-buffered keyframes around the playhead during idle playback
    ///   (zero extra torrent traffic, yields instantly when the viewer starts scrubbing).
    public sealed class SeekPreviewService : ISeekPreviewService, IDisposable
    {
        private const int MaxCachedThumbnails = 48;
        private const int BackgroundWarmDelayMs = 4500;
        private const int BackgroundWarmIntervalMs = 2500;
        private const int BackgroundWarmSpacingMs = 25_000;
        private const int BackgroundWarmMaxCount = 12;

        private readonly Func<IRandomAccessMedia> getMedia;
        private readonly Func<long> getPlayheadMs;
        private readonly ISeekFrameDecoder decoder;
        private readonly Action<string> log;
        private readonly object gate = new object();
        private readonly SemaphoreSlim decodeGate = new SemaphoreSlim(1, 1);

        // Session state (reset whenever ActiveMedia changes).
        private IRandomAccessMedia activeMedia;
        private MatroskaSeekIndex index;
        private Task<MatroskaSeekIndex> indexTask;
        private IReadOnlyList<SeekChapter> chapters = Array.Empty<SeekChapter>();
        private readonly Dictionary<long, LinkedListNode<CacheItem>> lruMap = new Dictionary<long, LinkedListNode<CacheItem>>();
        private readonly LinkedList<CacheItem> lru = new LinkedList<CacheItem>();
        private CancellationTokenSource sessionCts;
        private CancellationTokenSource bgCts;
        private volatile bool scrubbing;
        private bool disposed;
        private int sessionGeneration;

        private sealed class CacheItem
        {
            public long CueTimeMs;
            public string ImagePath;
        }

        public SeekPreviewService(Func<IRandomAccessMedia> getMedia, Func<long> getPlayheadMs, ISeekFrameDecoder decoder, Action<string> log = null)
        {
            this.getMedia = getMedia ?? throw new ArgumentNullException(nameof(getMedia));
            this.getPlayheadMs = getPlayheadMs ?? (() => 0);
            this.decoder = decoder ?? throw new ArgumentNullException(nameof(decoder));
            this.log = log ?? (_ => { });
        }

        public event Action IndexReady;

        /// Triggered automatically when the UI checks availability or requests a preview.
        public bool Available
        {
            get
            {
                EnsureMedia();
                lock (gate) return index != null && index.Ready;
            }
        }

        public IReadOnlyList<SeekChapter> Chapters
        {
            get
            {
                EnsureMedia();
                lock (gate) return chapters;
            }
        }

        public double BufferedFraction
        {
            get
            {
                var m = EnsureMedia();
                return m?.BufferedFraction ?? -1;
            }
        }

        public string ChapterAt(long positionMs)
        {
            EnsureMedia();
            MatroskaSeekIndex idx;
            lock (gate) idx = index;
            return idx?.ChapterAt(positionMs);
        }

        public void SetScrubbing(bool active)
        {
            scrubbing = active;
            if (active)
                CancelBackground();
        }

        public string TryGetCached(long positionMs, out long actualTimeMs)
        {
            actualTimeMs = positionMs;
            EnsureMedia();
            lock (gate)
            {
                if (index == null || !index.Ready)
                    return null;
                var cue = index.NearestCue(positionMs);
                if (cue == null)
                    return null;
                if (lruMap.TryGetValue(cue.TimeMs, out var node))
                {
                    lru.Remove(node);
                    lru.AddFirst(node);
                    actualTimeMs = cue.TimeMs;
                    return node.Value.ImagePath;
                }
                return null;
            }
        }

        public async Task<SeekPreviewResult> RequestAsync(long positionMs, int scrubDirection, long stepMs, CancellationToken token)
        {
            if (disposed)
                return null;
            var media = EnsureMedia();
            if (media == null)
                return null;

            // Interactive scrub preempts any background pre-warm or neighbor prefetch immediately.
            CancelBackground();

            var idx = await GetIndexAsync(media, token).ConfigureAwait(false);
            if (idx == null || !idx.Ready || token.IsCancellationRequested)
                return null;

            var cue = idx.NearestCue(positionMs);
            if (cue == null)
                return null;

            var chapter = idx.ChapterAt(positionMs);
            if (TryGetCachedCue(cue.TimeMs, out var cachedPath))
            {
                KickNeighborPrefetch(media, idx, cue.TimeMs, scrubDirection, stepMs);
                return new SeekPreviewResult { ImagePath = cachedPath, ActualTimeMs = cue.TimeMs, ChapterTitle = chapter };
            }

            var path = await DecodeCueAsync(media, idx, cue, token).ConfigureAwait(false);
            if (string.IsNullOrEmpty(path) || token.IsCancellationRequested)
                return null;

            KickNeighborPrefetch(media, idx, cue.TimeMs, scrubDirection, stepMs);
            return new SeekPreviewResult { ImagePath = path, ActualTimeMs = cue.TimeMs, ChapterTitle = chapter };
        }

        /// Ensures our session matches the currently active media (resets cache and loads MKV index on change).
        private IRandomAccessMedia EnsureMedia()
        {
            if (disposed)
                return null;
            var current = getMedia();
            CancellationTokenSource oldSession = null;
            CancellationTokenSource newSession = null;
            var changed = false;

            lock (gate)
            {
                if (ReferenceEquals(current, activeMedia))
                    return activeMedia;
                changed = true;
                oldSession = sessionCts;
                sessionCts = current != null ? new CancellationTokenSource() : null;
                newSession = sessionCts;
                activeMedia = current;
                index = null;
                indexTask = null;
                chapters = Array.Empty<SeekChapter>();
                lruMap.Clear();
                lru.Clear();
                sessionGeneration++;
            }

            if (changed)
            {
                CancelBackground();
                try { oldSession?.Cancel(); oldSession?.Dispose(); } catch (Exception) { }
                try { decoder.ClearSession(); } catch (Exception) { }
                if (current != null && newSession != null)
                {
                    var gen = sessionGeneration;
                    var task = LoadIndexAndWarmAsync(current, gen, newSession.Token);
                    lock (gate)
                    {
                        if (ReferenceEquals(activeMedia, current))
                            indexTask = task;
                    }
                }
            }
            return current;
        }

        private async Task<MatroskaSeekIndex> GetIndexAsync(IRandomAccessMedia media, CancellationToken token)
        {
            Task<MatroskaSeekIndex> pending;
            lock (gate)
            {
                if (!ReferenceEquals(activeMedia, media)) return null;
                if (index != null) return index;
                pending = indexTask;
            }
            if (pending == null)
                return null;
            // Respect caller cancellation while waiting for index load.
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (token.Register(() => tcs.TrySetResult(true)))
            {
                var done = await Task.WhenAny(pending, tcs.Task).ConfigureAwait(false);
                if (done != pending)
                    return null;
                return await pending.ConfigureAwait(false);
            }
        }

        private async Task<MatroskaSeekIndex> LoadIndexAndWarmAsync(IRandomAccessMedia media, int gen, CancellationToken token)
        {
            try
            {
                var loaded = await MatroskaSeekIndex.LoadAsync(media, token).ConfigureAwait(false);
                if (loaded == null || !loaded.Ready || token.IsCancellationRequested)
                    return null;

                var mappedChapters = loaded.Chapters.Select(c => new SeekChapter { StartMs = c.StartMs, EndMs = c.EndMs, Title = c.Title }).ToArray();
                lock (gate)
                {
                    if (gen != sessionGeneration || !ReferenceEquals(activeMedia, media))
                        return null;
                    index = loaded;
                    chapters = mappedChapters;
                }
                log($"index ready: {loaded.Cues.Count} cues, {mappedChapters.Length} chapters");
                try { IndexReady?.Invoke(); } catch (Exception) { }

                // Start low-priority idle buffer pre-warmer so nearby scrubs hit RAM at 0 ms.
                _ = WarmBufferedKeyframesAsync(media, loaded, gen, token);
                return loaded;
            }
            catch (OperationCanceledException) { return null; }
            catch (Exception ex)
            {
                log("index load failed: " + ex.Message);
                return null;
            }
        }

        /// Quietly pre-decodes up to BackgroundWarmMaxCount already-buffered keyframes around the playhead while
        /// idle, yielding immediately whenever the viewer starts scrubbing.
        private async Task WarmBufferedKeyframesAsync(IRandomAccessMedia media, MatroskaSeekIndex idx, int gen, CancellationToken sessionToken)
        {
            try
            {
                await Task.Delay(BackgroundWarmDelayMs, sessionToken).ConfigureAwait(false);
                var warmed = 0;
                while (!sessionToken.IsCancellationRequested && warmed < BackgroundWarmMaxCount)
                {
                    if (scrubbing)
                    {
                        await Task.Delay(BackgroundWarmIntervalMs, sessionToken).ConfigureAwait(false);
                        continue;
                    }
                    var playhead = Math.Max(0, getPlayheadMs());
                    // Alternate ahead (+25s, +50s, ...) and behind (-25s, -50s, ...) within the already-in-RAM buffer.
                    MatroskaCuePoint target = null;
                    for (var step = 1; step <= 10 && target == null; step++)
                    {
                        var aheadMs = playhead + (long)step * BackgroundWarmSpacingMs;
                        var aheadCue = idx.NearestCue(aheadMs);
                        if (aheadCue != null && !IsCachedCue(aheadCue.TimeMs) && idx.IsCueCached(media, aheadCue))
                        {
                            target = aheadCue;
                            break;
                        }
                        if (playhead >= step * BackgroundWarmSpacingMs)
                        {
                            var backCue = idx.NearestCue(playhead - (long)step * BackgroundWarmSpacingMs);
                            if (backCue != null && !IsCachedCue(backCue.TimeMs) && idx.IsCueCached(media, backCue))
                            {
                                target = backCue;
                                break;
                            }
                        }
                    }
                    if (target != null && !scrubbing)
                    {
                        var bg = BeginBackground(sessionToken);
                        if (bg != null)
                        {
                            var path = await DecodeCueAsync(media, idx, target, bg.Token).ConfigureAwait(false);
                            if (path != null) warmed++;
                        }
                    }
                    await Task.Delay(BackgroundWarmIntervalMs, sessionToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception) { }
        }

        /// After serving an interactive scrub frame, speculatively decode the next 2 cached scrub steps in the
        /// viewer's direction so the next Left/Right press is an instant 0-ms cache hit.
        private void KickNeighborPrefetch(IRandomAccessMedia media, MatroskaSeekIndex idx, long fromMs, int direction, long stepMs)
        {
            if (direction == 0 || stepMs <= 0 || disposed)
                return;
            CancellationToken sessionToken;
            lock (gate)
            {
                if (sessionCts == null || !ReferenceEquals(activeMedia, media)) return;
                sessionToken = sessionCts.Token;
            }
            var bg = BeginBackground(sessionToken);
            if (bg == null)
                return;
            var token = bg.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    for (var k = 1; k <= 2 && !token.IsCancellationRequested; k++)
                    {
                        var nextMs = Math.Max(0, fromMs + direction * k * stepMs);
                        var nextCue = idx.NearestCue(nextMs);
                        if (nextCue == null || nextCue.TimeMs == fromMs || IsCachedCue(nextCue.TimeMs))
                            continue;
                        // Only speculatively decode already-in-RAM keyframes (never steal torrent bandwidth).
                        if (!idx.IsCueCached(media, nextCue))
                            continue;
                        await DecodeCueAsync(media, idx, nextCue, token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception) { }
            }, token);
        }

        private async Task<string> DecodeCueAsync(IRandomAccessMedia media, MatroskaSeekIndex idx, MatroskaCuePoint cue, CancellationToken token)
        {
            int gen;
            lock (gate) gen = sessionGeneration;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var cachedBefore = idx.IsCueCached(media, cue);
            var miniMkv = await idx.BuildMiniMkvAsync(media, cue, token).ConfigureAwait(false);
            var sliceMs = sw.ElapsedMilliseconds;
            if (miniMkv == null || miniMkv.Length == 0 || token.IsCancellationRequested)
            {
                if (!token.IsCancellationRequested)
                    log($"slice {cue.TimeMs}ms empty (cached={cachedBefore}, {sliceMs}ms)");
                return null;
            }

            await decodeGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (token.IsCancellationRequested)
                    return null;
                if (TryGetCachedCue(cue.TimeMs, out var already))
                    return already;

                var decStart = sw.ElapsedMilliseconds;
                var path = await decoder.DecodeMiniMkvAsync(miniMkv, $"{gen}-{cue.TimeMs}", token).ConfigureAwait(false);
                var decMs = sw.ElapsedMilliseconds - decStart;
                log($"cue {cue.TimeMs}ms: cached={cachedBefore} slice={sliceMs}ms ({miniMkv.Length / 1024}KB) decode={decMs}ms ok={path != null}");
                if (string.IsNullOrEmpty(path))
                    return null;

                string evicted = null;
                lock (gate)
                {
                    if (gen != sessionGeneration || !ReferenceEquals(activeMedia, media))
                    {
                        evicted = path;
                    }
                    else if (!lruMap.ContainsKey(cue.TimeMs))
                    {
                        var node = lru.AddFirst(new CacheItem { CueTimeMs = cue.TimeMs, ImagePath = path });
                        lruMap[cue.TimeMs] = node;
                        while (lru.Count > MaxCachedThumbnails)
                        {
                            var tail = lru.Last;
                            lru.RemoveLast();
                            lruMap.Remove(tail.Value.CueTimeMs);
                            evicted = tail.Value.ImagePath;
                        }
                    }
                }
                if (evicted != null)
                    try { decoder.Evict(evicted); } catch (Exception) { }
                return evicted == path ? null : path;
            }
            catch (OperationCanceledException) { return null; }
            catch (Exception ex)
            {
                log($"decode {cue.TimeMs} ms failed: {ex.Message}");
                return null;
            }
            finally
            {
                decodeGate.Release();
            }
        }

        private bool IsCachedCue(long cueTimeMs)
        {
            lock (gate) return lruMap.ContainsKey(cueTimeMs);
        }

        private bool TryGetCachedCue(long cueTimeMs, out string path)
        {
            lock (gate)
            {
                if (lruMap.TryGetValue(cueTimeMs, out var node))
                {
                    lru.Remove(node);
                    lru.AddFirst(node);
                    path = node.Value.ImagePath;
                    return true;
                }
                path = null;
                return false;
            }
        }

        private CancellationTokenSource BeginBackground(CancellationToken sessionToken)
        {
            lock (gate)
            {
                if (disposed || sessionToken.IsCancellationRequested) return null;
                try { bgCts?.Cancel(); bgCts?.Dispose(); } catch (Exception) { }
                bgCts = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
                return bgCts;
            }
        }

        private void CancelBackground()
        {
            lock (gate)
            {
                try { bgCts?.Cancel(); bgCts?.Dispose(); } catch (Exception) { }
                bgCts = null;
            }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            CancelBackground();
            lock (gate)
            {
                try { sessionCts?.Cancel(); sessionCts?.Dispose(); } catch (Exception) { }
                sessionCts = null;
                lruMap.Clear();
                lru.Clear();
            }
            try { decoder.ClearSession(); } catch (Exception) { }
            decodeGate.Dispose();
        }
    }
}
