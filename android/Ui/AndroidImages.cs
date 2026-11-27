using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Org.Dudi.Direct.UI;
using Ru7100.Core.Ui;

namespace Ru7100.Droid.Ui
{
    /// Pictures for the stage. Downloads go through the shared PosterCache; decoding runs on worker threads at the
    /// node's size (BitmapFactory inSampleSize, HARDWARE bitmaps where the device allows, so the upload happens on the
    /// worker too), never on the UI thread. Decoded pictures reach the stage through ImageHandoff with the TV's budgets
    /// (350k pixels per pump while navigating, 2.3M at rest), visible nodes first by their target geometry. A bitmap
    /// LRU replaces the TV's parked objects: a card scrolled out and back is shown again without a decode.
    internal sealed class AndroidImages : IDisposable
    {
        private const int PumpMs = 33;
        private const long CacheBytes = 64L * 1024 * 1024;
        private const int MaxConcurrentDecodes = 2;

        private sealed class Decoded
        {
            public Bitmap Bitmap;
            public int Sample;
            public int OpaqueX, OpaqueY, OpaqueW, OpaqueH;
            public long Bytes;
            public string Path;
        }

        private sealed class Ready
        {
            public int KeyId;
            public string Key, Url;
            public Decoded Image;
        }

        private readonly Context context;
        private readonly PosterCache posters;
        private readonly MotionStage stage;
        private readonly Handler main;
        private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        private readonly ImageHandoff<Ready> handoff = new ImageHandoff<Ready>();
        private readonly Dictionary<int, string> wanted = new Dictionary<int, string>();
        private readonly SemaphoreSlim decodeGate = new SemaphoreSlim(MaxConcurrentDecodes);
        private readonly object inflightGate = new object();
        private readonly Dictionary<string, Task<Decoded>> inflight = new Dictionary<string, Task<Decoded>>(StringComparer.Ordinal);
        private readonly Dictionary<string, LinkedListNode<KeyValuePair<string, Decoded>>> cache = new Dictionary<string, LinkedListNode<KeyValuePair<string, Decoded>>>(StringComparer.Ordinal);
        private readonly LinkedList<KeyValuePair<string, Decoded>> lru = new LinkedList<KeyValuePair<string, Decoded>>();
        private long cachedBytes;
        private int pending;
        private bool pumpScheduled;
        private readonly List<string> handedOver = new List<string>();

        /// True while the viewer navigates (smaller hand-over budget).
        public Func<bool> Navigating;
        /// The target node for a key id (visible-first ordering).
        public Func<int, UiNode> TargetOf;
        /// Main-thread work that took a while (launch hand-off quiet test).
        public Action<double> Heavy;

        public AndroidImages(Context context, PosterCache posters, MotionStage stage, Handler main)
        {
            this.context = context;
            this.posters = posters;
            this.stage = stage;
            this.main = main;
        }

        /// Requested and not yet handed to the stage (download, decode, queue). The launch hand-off waits for 0.
        public int PendingImages => Volatile.Read(ref pending);
        public int QueuedImages => handoff.Count;
        public int CachedBitmaps => cache.Count;
        public long CachedBytes => cachedBytes;

        public static bool Loadable(string url) =>
            url != null && (url.StartsWith("http://", StringComparison.Ordinal) || url.StartsWith("https://", StringComparison.Ordinal)
                || url.StartsWith("file://", StringComparison.Ordinal) || url.StartsWith("asset://", StringComparison.Ordinal));

        /// Pictures handed over since the last call ("key WxH"), for heartbeat notes.
        public string TakeHandedOver()
        {
            if (handedOver.Count == 0)
                return null;
            var text = string.Join(", ", handedOver);
            handedOver.Clear();
            return text;
        }

        /// UI thread: the image view for `keyId` was just bound to `node`'s picture.
        public void Want(int keyId, UiNode node, float stageScale)
        {
            var url = node.ImageUrl;
            if (!Loadable(url))
            {
                wanted.Remove(keyId);
                return;
            }
            wanted[keyId] = url;
            var scale = Math.Max(0.5f, Math.Min(2f, stageScale));
            var needW = Math.Max(1, (int)Math.Ceiling(node.W * scale));
            var needH = Math.Max(1, (int)Math.Ceiling(node.H * scale));
            var contain = node.Contain;
            if (cache.TryGetValue(url, out var hit) && hit.Value.Value.Bitmap != null)
            {
                var d = hit.Value.Value;
                if (d.Sample <= SampleFor(d.Bitmap.Width * d.Sample, d.Bitmap.Height * d.Sample, needW, needH, contain))
                {
                    lru.Remove(hit);
                    lru.AddLast(hit);
                    AndroidUiDiagnostics.CacheHit();
                    stage.SetBitmap(keyId, d.Bitmap, url, d.OpaqueX, d.OpaqueY, d.OpaqueW, d.OpaqueH);
                    return;
                }
            }
            Interlocked.Increment(ref pending);
            var key = node.Key;
            var token = lifetime.Token;
            DecodeAsync(url, needW, needH, contain, key, token).ContinueWith(done =>
            {
                var queued = false;
                try
                {
                    if (done.Status != TaskStatus.RanToCompletion || done.Result == null || token.IsCancellationRequested)
                        return;
                    var ready = new Ready { KeyId = keyId, Key = key, Url = url, Image = done.Result };
                    queued = true;
                    if (handoff.Add(ready))
                        main.Post(Pump);
                }
                finally
                {
                    if (!queued)
                        Interlocked.Decrement(ref pending);   // exactly once per request
                }
            }, TaskScheduler.Default);
        }

        /// UI thread: the host freed this key id (it may be handed to another key); a picture still on its way for it
        /// is dropped at hand-over (and counted off pending there).
        public void Forget(int keyId) => wanted.Remove(keyId);

        /// The player took the screen: drop cached pictures (memory for the torrent cache), as the TV does.
        public void ReleaseCache()
        {
            cache.Clear();
            lru.Clear();
            cachedBytes = 0;
        }

        private Task<Decoded> DecodeAsync(string url, int needW, int needH, bool contain, string key, CancellationToken token)
        {
            var id = url + "#" + needW + "x" + needH + (contain ? "c" : "");
            lock (inflightGate)
            {
                if (inflight.TryGetValue(id, out var running))
                    return running;
                var task = Task.Run(() => LoadAsync(url, needW, needH, contain, key, token), token);
                inflight[id] = task;
                task.ContinueWith(_ => { lock (inflightGate) inflight.Remove(id); }, TaskScheduler.Default);
                return task;
            }
        }

        private async Task<Decoded> LoadAsync(string url, int needW, int needH, bool contain, string key, CancellationToken token)
        {
            string path = null;
            string asset = null;
            if (url.StartsWith("http", StringComparison.Ordinal))
            {
                path = await posters.GetAsync(url, token).ConfigureAwait(false);
                if (path == null)
                    return null;   // failed: counted and traced by PosterCache.OnError
            }
            else if (url.StartsWith("file://", StringComparison.Ordinal))
                path = url.Substring("file://".Length);
            else
                asset = url.Substring("asset://".Length).TrimStart('/');
            await decodeGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                long bytes = -1;
                try { if (path != null) bytes = new FileInfo(path).Length; }
                catch (Exception) { }
                var bounds = new BitmapFactory.Options { InJustDecodeBounds = true };
                if (path != null)
                    BitmapFactory.DecodeFile(path, bounds);
                else
                    using (var s = context.Assets.Open(asset))
                        BitmapFactory.DecodeStream(s, null, bounds);
                if (bounds.OutWidth <= 0 || bounds.OutHeight <= 0)
                {
                    Failed(url, key, path ?? asset, bytes, "not an image");
                    return null;
                }
                var sample = SampleFor(bounds.OutWidth, bounds.OutHeight, needW, needH, contain);
                // HARDWARE first (uploaded on this thread); a picture the GPU path refuses (too large, odd format)
                // is decoded again as a plain bitmap.
                var bitmap = DecodeAt(path, asset, sample, true) ?? DecodeAt(path, asset, sample, false);
                if (bitmap == null)
                {
                    Failed(url, key, path ?? asset, bytes, "decoder returned nothing");
                    return null;
                }
                var decoded = new Decoded { Bitmap = bitmap, Sample = sample, Bytes = bytes, Path = path ?? asset };
                if (contain)
                {
                    // Logos: fit their opaque part (ImageTrim), in decoded pixels.
                    PixelRect? opaque = null;
                    if (path != null)
                        opaque = ImageTrim.OpaqueBounds(path);
                    else
                        using (var s = context.Assets.Open(asset))
                            opaque = ImageTrim.OpaqueBounds(s);
                    if (opaque.HasValue)
                    {
                        var o = opaque.Value;
                        decoded.OpaqueX = o.X / sample;
                        decoded.OpaqueY = o.Y / sample;
                        decoded.OpaqueW = Math.Max(1, (o.W + sample - 1) / sample);
                        decoded.OpaqueH = Math.Max(1, (o.H + sample - 1) / sample);
                    }
                    else if (!IsPng(path, asset) && bitmap.HasAlpha)
                    {
                        // ImageTrim reads PNG only; a logo in another format with transparency (WebP, which this
                        // device decodes and PosterCache keeps) is scanned from a plain decode at the same sample,
                        // with ImageTrim's rules. The bounds are already in decoded pixels.
                        var scanned = OpaqueBoundsOf(bitmap.GetConfig() == Bitmap.Config.Hardware ? DecodeAt(path, asset, sample, false) : bitmap, bitmap);
                        if (scanned.HasValue)
                        {
                            var o = scanned.Value;
                            decoded.OpaqueX = o.X;
                            decoded.OpaqueY = o.Y;
                            decoded.OpaqueW = o.W;
                            decoded.OpaqueH = o.H;
                        }
                    }
                }
                AndroidUiDiagnostics.ImageLoaded(key, path ?? asset, bitmap.Width, bitmap.Height, bytes, sample);
                return decoded;
            }
            catch (System.OperationCanceledException)
            {
                return null;
            }
            catch (Exception error)
            {
                Failed(url, key, path ?? asset, -1, error.GetType().Name + ": " + error.Message);
                return null;
            }
            finally
            {
                decodeGate.Release();
            }
        }

        private void Failed(string url, string key, string path, long bytes, string why)
        {
            AndroidUiDiagnostics.ImageLoadFailed(key, path, bytes, why);
            if (url.StartsWith("http", StringComparison.Ordinal))
                posters.Invalidate(url);   // a missing or broken file: the next request downloads it again
        }

        private Bitmap DecodeAt(string path, string asset, int sample, bool hardware)
        {
            var options = new BitmapFactory.Options
            {
                InSampleSize = sample,
                InPreferredConfig = hardware && Build.VERSION.SdkInt >= BuildVersionCodes.O ? Bitmap.Config.Hardware : Bitmap.Config.Argb8888,
            };
            try
            {
                if (path != null)
                    return BitmapFactory.DecodeFile(path, options);
                using (var s = context.Assets.Open(asset))
                    return BitmapFactory.DecodeStream(s, null, options);
            }
            catch (Java.Lang.Throwable)
            {
                return null;
            }
        }

        private bool IsPng(string path, string asset)
        {
            try
            {
                var head = new byte[8];
                int read;
                if (path != null)
                    using (var f = File.OpenRead(path))
                        read = f.Read(head, 0, 8);
                else
                    using (var a = context.Assets.Open(asset))
                        read = a.Read(head, 0, 8);
                return read == 8 && head[0] == 0x89 && head[1] == (byte)'P' && head[2] == (byte)'N' && head[3] == (byte)'G';
            }
            catch (Exception)
            {
                return true;   // unreadable: leave it to ImageTrim's answer (untrimmed)
            }
        }

        /// ImageTrim.OpaqueBounds on decoded pixels: alpha at or below ImageTrim.AlphaThreshold is transparent; null
        /// when nothing trims or nothing is opaque. `pixels` is a software bitmap of the same size as `shown`; a copy
        /// made for the scan is recycled.
        internal static PixelRect? OpaqueBoundsOf(Bitmap pixels, Bitmap shown)
        {
            if (pixels == null)
                return null;
            try
            {
                int width = pixels.Width, height = pixels.Height;
                if (width != shown.Width || height != shown.Height)
                    return null;
                var row = new int[width];
                int minX = width, minY = -1, maxX = -1, maxY = -1;
                for (var y = 0; y < height; y++)
                {
                    pixels.GetPixels(row, 0, width, 0, y, width, 1);
                    for (var x = 0; x < width; x++)
                    {
                        if (((row[x] >> 24) & 0xFF) <= ImageTrim.AlphaThreshold)
                            continue;
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (minY < 0) minY = y;
                        maxY = y;
                    }
                }
                if (maxX < 0)
                    return null;   // fully transparent: nothing sensible to fit
                var bounds = new PixelRect(minX, minY, maxX - minX + 1, maxY - minY + 1);
                return bounds.W == width && bounds.H == height ? (PixelRect?)null : bounds;
            }
            catch (Java.Lang.Throwable)
            {
                return null;
            }
            finally
            {
                if (pixels != shown)
                    pixels.Recycle();
            }
        }

        /// Largest power-of-two subsample that keeps the picture at least as large as it is drawn (cover: the larger
        /// scale; contain: the smaller one, with headroom for a logo's trimmed margins).
        internal static int SampleFor(int imageW, int imageH, int needW, int needH, bool contain)
        {
            if (imageW <= 0 || imageH <= 0)
                return 1;
            var scale = contain ? Math.Min((double)needW / imageW, (double)needH / imageH) * 2 : Math.Max((double)needW / imageW, (double)needH / imageH);
            var sample = 1;
            while (sample * 2 * scale <= 1.0 && sample < 64)
                sample *= 2;
            return sample;
        }

        // ---- hand-over (UI thread) ----

        private void Pump()
        {
            pumpScheduled = false;
            if (lifetime.IsCancellationRequested)
                return;
            var started = Android.OS.SystemClock.UptimeMillis();
            var navigating = Navigating?.Invoke() ?? false;
            var more = handoff.Pump(
                r => !wanted.TryGetValue(r.KeyId, out var url) || url != r.Url,
                r => OnScreen(TargetOf?.Invoke(r.KeyId)),
                HandOver,
                navigating ? ImageHandoff<Ready>.NavigatingPixels : ImageHandoff<Ready>.RestingPixels,
                r =>
                {
                    Remember(r.Url, r.Image);
                    Interlocked.Decrement(ref pending);
                });
            var spent = Android.OS.SystemClock.UptimeMillis() - started;
            if (spent >= 15)
                Heavy?.Invoke(spent);
            if (more && !pumpScheduled)
            {
                pumpScheduled = true;
                main.PostDelayed(Pump, PumpMs);
            }
        }

        private static bool OnScreen(UiNode n) =>
            n != null && n.Opacity > 0 && n.X < UiFrame.Width && n.X + n.W > 0 && n.Y < UiFrame.Height && n.Y + n.H > 0;

        private long HandOver(Ready r)
        {
            Interlocked.Decrement(ref pending);
            Remember(r.Url, r.Image);
            var d = r.Image;
            if (!stage.SetBitmap(r.KeyId, d.Bitmap, r.Url, d.OpaqueX, d.OpaqueY, d.OpaqueW, d.OpaqueH))
                return 1;
            if (handedOver.Count < 16)
                handedOver.Add(r.Key + " " + d.Bitmap.Width + "x" + d.Bitmap.Height);
            return (long)d.Bitmap.Width * d.Bitmap.Height;
        }

        private void Remember(string url, Decoded decoded)
        {
            if (decoded?.Bitmap == null)
                return;
            if (cache.TryGetValue(url, out var known))
            {
                if (known.Value.Value.Sample <= decoded.Sample && known.Value.Value.Bitmap != null)
                {
                    lru.Remove(known);
                    lru.AddLast(known);
                    return;
                }
                cachedBytes -= SizeOf(known.Value.Value);
                lru.Remove(known);
                cache.Remove(url);
            }
            var node = lru.AddLast(new KeyValuePair<string, Decoded>(url, decoded));
            cache[url] = node;
            cachedBytes += SizeOf(decoded);
            while (cachedBytes > CacheBytes && lru.First != null && lru.First != node)
            {
                var victim = lru.First;
                lru.RemoveFirst();
                cache.Remove(victim.Value.Key);
                cachedBytes -= SizeOf(victim.Value.Value);
                // Views still showing it keep their own reference; dropping ours is enough.
            }
        }

        private static long SizeOf(Decoded d) => d.Bitmap == null ? 0 : (long)d.Bitmap.Width * d.Bitmap.Height * 4;

        public void Dispose()
        {
            lifetime.Cancel();
            ReleaseCache();
        }
    }
}
