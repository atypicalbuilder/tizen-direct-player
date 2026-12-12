using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace Ru7100.Core.Playback
{
    /// Keeps the playback timeline on disk, so a stall, recovery or crash can be read back after the app or the TV has
    /// restarted (the in-memory ring is lost then). Lines carry the full UTC date and span runs; each run starts with a
    /// "run start" line. Size-bounded: past maxBytes the file becomes the ".previous" file and a new one starts, so at
    /// most two files exist. Writes are batched off the caller's thread (Add only queues), because the TV's flash can
    /// be slow and timeline entries are written from inside playback locks.
    public sealed class TimelineFile : IDisposable
    {
        public const long DefaultMaxBytes = 2 * 1024 * 1024;
        /// Queued lines beyond this are dropped (oldest first) and counted, so a stuck disk never grows memory.
        public const int MaxPending = 5000;

        private readonly string path;
        private readonly string previousPath;
        private readonly long maxBytes;
        private readonly object gate = new object();
        private readonly object fileGate = new object();
        private readonly Queue<string> pending = new Queue<string>();
        private readonly Timer timer;
        private readonly Timer checkpoint;
        private bool scheduled;
        private long dropped;
        private bool disposed;

        /// flushEvery: how often queued lines are written (null: only on Flush, for tests).
        public TimelineFile(string path, long maxBytes = DefaultMaxBytes, TimeSpan? flushEvery = null)
        {
            this.path = path ?? throw new ArgumentNullException(nameof(path));
            previousPath = path + ".previous";
            this.maxBytes = Math.Max(4096, maxBytes);
            if (flushEvery.HasValue)
            {
                timer = new Timer(_ => Flush(), null, flushEvery.Value, flushEvery.Value);
                checkpoint = new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
            }
        }

        public string Path => path;
        public long Dropped { get { lock (gate) return dropped; } }

        public static string Format(PlaybackTimeline.Entry entry) =>
            entry.Utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture) + " " + entry.Kind + " " + entry.Detail;

        public void Add(PlaybackTimeline.Entry entry)
        {
            Enqueue(Format(entry));
            // A native exit skips lifecycle flushes. Coalesce arrow bursts without resetting
            // the deadline on each key, and queue decoder transitions promptly off the UI thread.
            if (checkpoint == null || (entry.Kind != "home" && entry.Kind != "preview")) return;
            lock (gate)
            {
                if (disposed || scheduled) return;
                scheduled = true;
                checkpoint.Change(entry.Kind == "preview" ? 1 : 150, Timeout.Infinite);
            }
        }

        public void Enqueue(string line)
        {
            lock (gate)
            {
                if (disposed)
                    return;
                pending.Enqueue((line ?? "").Replace('\n', ' ').Replace('\r', ' '));
                while (pending.Count > MaxPending)
                {
                    pending.Dequeue();
                    dropped++;
                }
            }
        }

        /// Writes queued lines. Never throws: a failed write keeps nothing and counts the lines as dropped.
        public void Flush()
        {
            lock (fileGate)
            {
                string[] lines;
                lock (gate)
                {
                    scheduled = false;
                    if (pending.Count == 0)
                        return;
                    lines = pending.ToArray();
                    pending.Clear();
                }
                try
                {
                    var text = new StringBuilder();
                    foreach (var line in lines)
                        text.Append(line).Append('\n');
                    var info = new FileInfo(path);
                    if (info.Exists && info.Length + text.Length > maxBytes)
                    {
                        if (File.Exists(previousPath))
                            File.Delete(previousPath);
                        File.Move(path, previousPath);
                    }
                    File.AppendAllText(path, text.ToString());
                }
                catch (Exception)
                {
                    lock (gate) dropped += lines.Length;
                }
            }
        }

        /// The kind of a saved line ("2026-11-21T18:00:00.000Z kind detail"), or null.
        public static string KindOf(string line)
        {
            var parts = (line ?? "").Split(new[] { ' ' }, 3);
            return parts.Length >= 2 ? parts[1] : null;
        }

        /// The newest saved lines across the previous and current file, oldest first (queued lines are flushed first).
        /// kind: only lines of that kind (null: all).
        public IReadOnlyList<string> Tail(int max, string kind = null)
        {
            Flush();
            var lines = new List<string>();
            lock (fileGate)
            {
                foreach (var file in new[] { previousPath, path })
                {
                    try
                    {
                        if (File.Exists(file))
                            lines.AddRange(File.ReadAllLines(file).Where(l => kind == null || KindOf(l) == kind));
                    }
                    catch (Exception) { }
                }
            }
            return lines.Skip(Math.Max(0, lines.Count - Math.Max(1, max))).ToList();
        }

        public void Dispose()
        {
            lock (gate) disposed = true;
            timer?.Dispose();
            checkpoint?.Dispose();
            Flush();
        }
    }
}
