using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace Ru7100.Droid.Ui
{
    /// Image pipeline counters for Android, readable over the agent API (`ui` in the platform diagnostics), the same
    /// fields as Tizen's TvUiDiagnostics where they apply. Recorders are thread safe and never touch the disk.
    internal static class AndroidUiDiagnostics
    {
        private const int RecentLimit = 12;
        private static readonly object Gate = new object();
        private static readonly Queue<object> Recent = new Queue<object>();
        private static int loaded, loadFailed, downloadFailed, cacheHits;
        private static string lastLoadError, lastDownloadError;

        /// Traces (rate limited) go here; the host sets it.
        public static System.Action<string> Trace;

        private static void Remember(object item)
        {
            lock (Gate)
            {
                Recent.Enqueue(item);
                while (Recent.Count > RecentLimit)
                    Recent.Dequeue();
            }
        }

        public static void ImageLoaded(string key, string path, int width, int height, long bytes, int sample)
        {
            Interlocked.Increment(ref loaded);
            Remember(new { key, ok = true, file = path == null ? null : Path.GetFileName(path), bytes, width, height, sample });
        }

        public static void CacheHit() => Interlocked.Increment(ref cacheHits);

        public static void ImageLoadFailed(string key, string path, long bytes, string why)
        {
            var n = Interlocked.Increment(ref loadFailed);
            lastLoadError = "could not decode " + path + " (" + bytes + " bytes, node " + key + "): " + why;
            Remember(new { key, ok = false, file = path == null ? null : Path.GetFileName(path), bytes, width = 0, height = 0, sample = 0 });
            if (n <= 5 || n % 50 == 0)
                Trace?.Invoke("ui: image load failed (" + n + "): " + lastLoadError);
        }

        public static void DownloadFailed(string message)
        {
            var n = Interlocked.Increment(ref downloadFailed);
            lastDownloadError = message;
            if (n <= 5 || n % 50 == 0)
                Trace?.Invoke("ui: poster download failed (" + n + "): " + message);
        }

        internal struct Counters
        {
            public int Loaded, LoadFailures, DownloadFailures, CacheHits;
            public string LastLoadError, LastDownloadError;
            public object[] Recent;
        }

        /// The counters, read once (the host lays them out with the fields of TvUiDiagnostics.Snapshot).
        public static Counters Read()
        {
            object[] recent;
            lock (Gate)
                recent = Recent.ToArray();
            return new Counters
            {
                Loaded = Volatile.Read(ref loaded),
                LoadFailures = Volatile.Read(ref loadFailed),
                LastLoadError = lastLoadError,
                DownloadFailures = Volatile.Read(ref downloadFailed),
                LastDownloadError = lastDownloadError,
                CacheHits = Volatile.Read(ref cacheHits),
                Recent = recent,
            };
        }
    }
}
