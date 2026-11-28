// Artwork loading off the UI thread: memory cache, disk cache, download, and a decode sampled down to the size the
// view needs. The view gets its picture on the main thread with a short fade, and only if it still wants that URL.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Util;
using Android.Widget;

namespace Direct.Phone.Ui
{
    public static class Images
    {
        private static readonly HttpClient Http = new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(8), UseProxy = false })
        { Timeout = TimeSpan.FromSeconds(20) };
        private static readonly SemaphoreSlim Downloads = new SemaphoreSlim(4);
        private static readonly Handler Main = new Handler(Looper.MainLooper);
        private static readonly Dictionary<string, Task<Bitmap>> Pending = new Dictionary<string, Task<Bitmap>>();
        private static BitmapCache memory;
        private static string diskDir;

        public static void Init(Context context)
        {
            var max = (int)(Java.Lang.Runtime.GetRuntime().MaxMemory() / 8);
            memory = new BitmapCache(Math.Max(16 * 1024 * 1024, max));
            diskDir = System.IO.Path.Combine(context.CacheDir.AbsolutePath, "images");
            Directory.CreateDirectory(diskDir);
        }

        private static readonly HashSet<string> Missing = new HashSet<string>();

        /// Shows the picture at `url` in the view, decoded to about widthPx x heightPx. Null or empty clears it.
        public static void Load(ImageView view, string url, int widthPx, int heightPx, Action<Bitmap> loaded = null) =>
            Load(view, new[] { url }, widthPx, heightPx, loaded);

        /// Shows the first of `urls` that loads (an episode still Cinemeta lacks falls back to the show's backdrop).
        public static void Load(ImageView view, IReadOnlyList<string> urls, int widthPx, int heightPx, Action<Bitmap> loaded = null)
        {
            if (view == null) return;
            var key = Key(urls == null ? null : string.Join("\n", urls), widthPx, heightPx);
            view.Tag = key == null ? null : new Java.Lang.String(key);
            if (key == null) { view.SetImageDrawable(null); return; }
            var cached = memory?.Get(key) as Bitmap;
            if (cached == null) foreach (var url in urls) { cached = string.IsNullOrEmpty(url) ? null : memory?.Get(Key(url, widthPx, heightPx)) as Bitmap; if (cached != null || !IsMissing(url)) break; }
            if (cached != null && !cached.IsRecycled)
            {
                view.SetImageBitmap(cached);
                view.Alpha = 1;
                loaded?.Invoke(cached);
                return;
            }
            view.SetImageDrawable(null);
            GetFirstAsync(urls, widthPx, heightPx).ContinueWith(t =>
            {
                var bitmap = t.Status == TaskStatus.RanToCompletion ? t.Result : null;
                if (bitmap == null) return;
                Main.Post(() =>
                {
                    if (view.Handle == IntPtr.Zero || view.Tag?.ToString() != key) return;
                    view.SetImageBitmap(bitmap);
                    view.Alpha = 0;
                    view.Animate().Alpha(1).SetDuration(160).SetInterpolator(Theme.FadeIn).Start();
                    loaded?.Invoke(bitmap);
                });
            }, TaskScheduler.Default);
        }

        /// The first of `urls` that loads, or null.
        public static async Task<Bitmap> GetFirstAsync(IReadOnlyList<string> urls, int widthPx, int heightPx)
        {
            if (urls == null) return null;
            foreach (var url in urls)
            {
                var bitmap = await GetAsync(url, widthPx, heightPx).ConfigureAwait(false);
                if (bitmap != null) return bitmap;
            }
            return null;
        }

        private static bool IsMissing(string url) { lock (Missing) return Missing.Contains(url); }

        /// The decoded picture, or null when it can't be had. Never runs on the caller's thread.
        public static Task<Bitmap> GetAsync(string url, int widthPx, int heightPx)
        {
            var key = Key(url, widthPx, heightPx);
            if (key == null || IsMissing(url)) return Task.FromResult<Bitmap>(null);
            var cached = memory?.Get(key) as Bitmap;
            if (cached != null && !cached.IsRecycled) return Task.FromResult(cached);
            lock (Pending)
            {
                Task<Bitmap> running;
                if (Pending.TryGetValue(key, out running)) return running;
                running = Task.Run(() => FetchAsync(url, key, widthPx, heightPx));
                Pending[key] = running;
                running.ContinueWith(_ => { lock (Pending) Pending.Remove(key); }, TaskScheduler.Default);
                return running;
            }
        }

        private static async Task<Bitmap> FetchAsync(string url, string key, int widthPx, int heightPx)
        {
            try
            {
                var file = diskDir == null ? null : System.IO.Path.Combine(diskDir, Hash(url));
                byte[] bytes = null;
                if (file != null && File.Exists(file)) bytes = File.ReadAllBytes(file);
                if (bytes == null)
                {
                    await Downloads.WaitAsync().ConfigureAwait(false);
                    try { bytes = await Http.GetByteArrayAsync(url).ConfigureAwait(false); }
                    finally { Downloads.Release(); }
                    if (file != null && bytes.Length > 0)
                    {
                        var temp = file + ".part";
                        File.WriteAllBytes(temp, bytes);
                        File.Move(temp, file, true);
                    }
                }
                var bitmap = Decode(bytes, widthPx, heightPx);
                if (bitmap != null) memory?.Put(key, bitmap);
                return bitmap;
            }
            catch (HttpRequestException error) when (error.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                lock (Missing) Missing.Add(url);   // Cinemeta has no still for many episodes; don't ask again this run
                return null;
            }
            catch (Exception error)
            {
                Log.Warn("DirectPhone", "image " + url + ": " + error.Message);
                return null;
            }
        }

        private static Bitmap Decode(byte[] bytes, int widthPx, int heightPx)
        {
            if (bytes == null || bytes.Length == 0) return null;
            var bounds = new BitmapFactory.Options { InJustDecodeBounds = true };
            BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length, bounds);
            if (bounds.OutWidth <= 0 || bounds.OutHeight <= 0) return null;
            var sample = 1;
            while (bounds.OutWidth / (sample * 2) >= widthPx && bounds.OutHeight / (sample * 2) >= heightPx) sample *= 2;
            return BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length, new BitmapFactory.Options { InSampleSize = sample });
        }

        /// Average brightness (0..1) of a logo's visible pixels: a dark logo vanishes on the dark foot of the art.
        public static double Brightness(Bitmap bitmap)
        {
            if (bitmap == null || bitmap.IsRecycled) return 1;
            double sum = 0, weight = 0;
            var stepX = Math.Max(1, bitmap.Width / 48);
            var stepY = Math.Max(1, bitmap.Height / 24);
            for (var y = 0; y < bitmap.Height; y += stepY)
                for (var x = 0; x < bitmap.Width; x += stepX)
                {
                    var c = new Color(bitmap.GetPixel(x, y));
                    if (c.A < 128) continue;
                    sum += (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;
                    weight++;
                }
            return weight == 0 ? 1 : sum / weight;
        }

        private static string Key(string url, int w, int h) => string.IsNullOrEmpty(url) ? null : url + "|" + w + "x" + h;

        private static string Hash(string url)
        {
            using (var sha = SHA1.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(url))).Replace("-", "").ToLowerInvariant();
        }

        private sealed class BitmapCache : LruCache
        {
            public BitmapCache(int maxBytes) : base(maxBytes) { }
            protected override int SizeOf(Java.Lang.Object key, Java.Lang.Object value) => (value as Bitmap)?.ByteCount ?? 1;
        }
    }

    /// object-fit: cover with a focal point (the mocks' object-position), e.g. 0.64, 0 for the hero.
    public class CoverImageView : ImageView
    {
        public CoverImageView(Context context, float focusX = 0.5f, float focusY = 0.5f) : base(context)
        {
            FocusX = focusX;
            FocusY = focusY;
            SetScaleType(ScaleType.Matrix);
        }

        public float FocusX { get; set; }
        public float FocusY { get; set; }

        protected override bool SetFrame(int l, int t, int r, int b)
        {
            var changed = base.SetFrame(l, t, r, b);
            Fit();
            return changed;
        }

        public override void SetImageBitmap(Bitmap bm)
        {
            base.SetImageBitmap(bm);
            Fit();
        }

        private void Fit()
        {
            var d = Drawable;
            var w = Width - PaddingLeft - PaddingRight;
            var h = Height - PaddingTop - PaddingBottom;
            if (d == null || w <= 0 || h <= 0 || d.IntrinsicWidth <= 0 || d.IntrinsicHeight <= 0) return;
            var scale = Math.Max(w / (float)d.IntrinsicWidth, h / (float)d.IntrinsicHeight);
            var m = new Matrix();
            m.SetScale(scale, scale);
            m.PostTranslate((w - d.IntrinsicWidth * scale) * FocusX, (h - d.IntrinsicHeight * scale) * FocusY);
            ImageMatrix = m;
        }
    }
}
