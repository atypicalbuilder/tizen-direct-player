using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using MonoTorrent.Client;
using Ru7100.Core.Playback;

namespace Ru7100Probe
{
    /// What our code is doing on one of MonoTorrent's loop threads right now (set only on that thread): the main loop
    /// (peers, requests) or the "Disk IO" loop (every block write and read, and the hash checks). A stalled loop can then
    /// be pinned to a call of ours or to MonoTorrent itself.
    internal sealed class LoopProbe
    {
        public static readonly LoopProbe Main = new LoopProbe();
        public static readonly LoopProbe Disk = new LoopProbe();

        public int ThreadId = -1;
        private volatile string step = "";
        private long since;

        public bool OnLoop => Environment.CurrentManagedThreadId == Volatile.Read(ref ThreadId);

        public string Enter(string what)
        {
            if (!OnLoop)
                return null;
            var previous = step;
            step = what;
            Volatile.Write(ref since, Stopwatch.GetTimestamp());
            return previous;
        }

        public void Leave(string previous)
        {
            if (previous == null)
                return;
            step = previous;
            Volatile.Write(ref since, Stopwatch.GetTimestamp());
        }

        public string Describe()
        {
            var s = step;
            var ms = (Stopwatch.GetTimestamp() - Volatile.Read(ref since)) * 1000 / Stopwatch.Frequency;
            return string.IsNullOrEmpty(s) ? "outside our code (MonoTorrent's own work)" : $"in our '{s}' for {ms / 1000.0:0.0} s";
        }

        /// " (main loop)" or " (disk loop)" when the calling thread is one of them.
        public static string Where() => Main.OnLoop ? " (main loop)" : Disk.OnLoop ? " (disk loop)" : "";
    }

    /// Synchronous calls that can hold a thread for long (the native player's getters, sync-over-async wrappers), counted
    /// while in flight, so that a starved thread pool can be pinned to what its threads are parked in.
    internal static class BlockingCalls
    {
        private static readonly object gate = new object();
        private static readonly Dictionary<long, (string Site, long Since)> active = new Dictionary<long, (string, long)>();
        private static long next;

        public static Scope Enter(string site)
        {
            var id = Interlocked.Increment(ref next);
            lock (gate)
                active[id] = (site, NowMs);
            return new Scope(id);
        }

        private static void Leave(long id)
        {
            lock (gate)
                active.Remove(id);
        }

        /// "player position x37 (oldest 95 s), ..." for the calls in flight for at least <paramref name="minMs"/>; "" when none.
        public static string Describe(long minMs = 1000)
        {
            var now = NowMs;
            List<(string Site, long Since)> calls;
            lock (gate)
                calls = active.Values.Where(c => now - c.Since >= minMs).ToList();
            return string.Join(", ", calls.GroupBy(c => c.Site).OrderByDescending(g => g.Count())
                .Select(g => $"{g.Key} x{g.Count()} (oldest {(now - g.Min(c => c.Since)) / 1000} s)"));
        }

        private static long NowMs => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;

        public readonly struct Scope : IDisposable
        {
            private readonly long id;
            public Scope(long id) { this.id = id; }
            public void Dispose()
            {
                if (id != 0)
                    Leave(id);
            }
        }
    }

    /// Stall watch for the torrent engine. A dedicated thread (so a starved thread pool cannot silence it) checks once a
    /// second and logs "watch: ..." lines, also kept in the playback timeline, when something has been stuck for 10 s or
    /// more (then every 30 s while it lasts): MonoTorrent's main loop or its disk loop not answering a posted ping, the
    /// thread pool not running a queued item, block writes backed up past the 4 MiB at which MonoTorrent stops reading
    /// from every peer, the engine gate held (by whom, and who waits), the throttle gate held, or a playing torrent's
    /// cache monitor not completing its once-a-second tick (and the step it is in). Late answers (2 s or more) and failed
    /// piece hashes are logged too. Each line ends with the thread pool's busy threads, the pending disk bytes and the
    /// tracked blocking calls in flight. Costs one sleep-mostly thread.
    public sealed partial class TorrentSourceOpener
    {
        private const long StallMs = 10_000;
        /// MonoTorrent 3.0.2's DiskWriterLimiter: past this many bytes waiting to be written, no peer's socket is read.
        private const int WriteBacklogLimit = 4 * 1024 * 1024;
        private readonly object watchGate = new object();
        private readonly List<OpenedTorrent> watchedStreams = new List<OpenedTorrent>();
        private readonly Dictionary<string, long> reportedAt = new Dictionary<string, long>();   // watch thread only
        private Thread watchThread;
        private int gateWaiters;
        private string gateWaiter = "";
        private long hashFailLoggedAt = long.MinValue / 2;
        private int hashFailsUnlogged;

        private static long NowMs => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;

        private void Watch(OpenedTorrent stream)
        {
            lock (watchGate)
            {
                watchedStreams.Add(stream);
                if (watchThread != null)
                    return;
                watchThread = new Thread(WatchLoop) { IsBackground = true, Name = "torrent-stall-watch" };
                watchThread.Start();
            }
        }

        private void Unwatch(OpenedTorrent stream)
        {
            lock (watchGate)
                watchedStreams.Remove(stream);
        }

        /// A ping posted to a loop (or queued on the thread pool): answered, or waiting since when.
        private sealed class Ping
        {
            private readonly string name;
            private readonly Action<Action> post;
            private readonly Action<string> report;
            private long sentMs;
            private int answered = 1;

            public Ping(string name, Action<Action> post, Action<string> report)
            {
                this.name = name;
                this.post = post;
                this.report = report;
            }

            /// Sends a new ping when the last one was answered (0), else how long the outstanding one has waited.
            public long Check(long now)
            {
                if (Volatile.Read(ref answered) == 0)
                    return now - Volatile.Read(ref sentMs);
                Volatile.Write(ref answered, 0);
                Volatile.Write(ref sentMs, now);
                var sent = now;
                post(() =>
                {
                    Volatile.Write(ref answered, 1);
                    var late = NowMs - sent;
                    if (late >= 2000)
                        report($"{name} answered after {late / 1000.0:0.0} s");
                });
                return 0;
            }
        }

        private Ping LoopPing(string name, Type owner, string field, LoopProbe probe)
        {
            SynchronizationContext loop = null;
            try
            {
                loop = owner.GetField(field, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(null) as SynchronizationContext;
            }
            catch (Exception error) { Log($"watch: {name} not reachable: " + error.Message); }
            if (loop == null)
                return null;
            loop.Post(_ => Volatile.Write(ref probe.ThreadId, Environment.CurrentManagedThreadId), null);
            return new Ping(name, action => loop.Post(_ => action(), null), WatchReport);
        }

        private void WatchLoop()
        {
            var main = LoopPing("main loop", typeof(ClientEngine), "MainLoop", LoopProbe.Main);
            var disk = LoopPing("disk loop", typeof(DiskManager), "IOLoop", LoopProbe.Disk);
            var pool = new Ping("thread pool", action => ThreadPool.QueueUserWorkItem(_ => action()), WatchReport);
            long backlogSince = 0;
            while (!lifetime.IsCancellationRequested)
            {
                try
                {
                    Thread.Sleep(1000);
                    var now = NowMs;
                    var waited = main?.Check(now) ?? 0;
                    if (Due("main", waited))
                        WatchReport($"main loop not answering for {waited / 1000} s; it is {LoopProbe.Main.Describe()}; {CacheLocks()}");
                    waited = disk?.Check(now) ?? 0;
                    if (Due("disk", waited))
                        WatchReport($"disk loop not answering for {waited / 1000} s; it is {LoopProbe.Disk.Describe()}; {CacheLocks()}");
                    waited = pool.Check(now);
                    if (Due("pool", waited))
                        WatchReport($"thread pool has not run a queued item for {waited / 1000} s");

                    var pending = engine?.DiskManager.PendingWriteBytes ?? 0;
                    if (pending < WriteBacklogLimit)
                        backlogSince = 0;
                    else if (backlogSince == 0)
                        backlogSince = now;
                    if (Due("backlog", backlogSince == 0 ? 0 : now - backlogSince))
                        WatchReport($"disk writes backed up for {(now - backlogSince) / 1000} s ({pending / 1024} KiB): MonoTorrent reads from no peer past {WriteBacklogLimit / 1024} KiB");

                    var holder = gateHolder;
                    var gateHeld = string.IsNullOrEmpty(holder) ? 0 : (long)(DateTime.UtcNow - gateSince).TotalMilliseconds;
                    if (Due("gate", gateHeld))
                        WatchReport($"engine gate held {gateHeld / 1000} s by {holder}; {Volatile.Read(ref gateWaiters)} waiting (latest {gateWaiter})");

                    OpenedTorrent[] streams;
                    lock (watchGate)
                        streams = watchedStreams.ToArray();
                    foreach (var stream in streams)
                    {
                        var beat = now - Volatile.Read(ref stream.MonitorBeatMs);
                        if (Due("monitor " + stream.Entry.Hash, beat))
                            WatchReport($"cache monitor {stream.Entry.Hash} has not finished a tick for {beat / 1000} s (step: {stream.MonitorStep})");
                        var throttleSince = Volatile.Read(ref stream.Entry.ThrottleHeldSinceMs);
                        if (Due("throttle " + stream.Entry.Hash, throttleSince > 0 ? now - throttleSince : 0))
                            WatchReport($"throttle gate of {stream.Entry.Hash} held {(now - throttleSince) / 1000} s (step: {stream.Entry.ThrottleStep})");
                    }
                }
                catch (ThreadInterruptedException) { break; }
                catch (Exception error) { Log("watch: " + error.Message); }
            }
        }

        private string CacheLocks()
        {
            OpenedTorrent[] busy;
            lock (watchGate)
                busy = watchedStreams.ToArray();
            return string.Join(", ", busy.Select(s => s.Entry.Hash.Substring(0, 8) + " cache lock " + (s.Entry.Cache == null ? "n/a" : s.Entry.Cache.GateFree() ? "free" : "HELD by " + s.Entry.Cache.GateHolder)));
        }

        /// A stall of <paramref name="key"/> is reported when it first reaches 10 s, then every 30 s while it lasts.
        private bool Due(string key, long stuckMs)
        {
            if (stuckMs < StallMs)
            {
                reportedAt.Remove(key);
                return false;
            }
            var now = NowMs;
            if (reportedAt.TryGetValue(key, out var at) && now - at < 30_000)
                return false;
            reportedAt[key] = now;
            return true;
        }

        /// A piece failed its hash check: ban the peers that keep sending bad data (BadPeerBan), and log it, naming the
        /// connected peers that have sent failed pieces. Lines are at most one per 2 s, except when a peer is banned.
        private async Task PieceFailedAsync(TorrentManager manager, string hash, int piece)
        {
            string peers;
            try { peers = settings.BanBadPeers ? await bans.CheckAsync(engine, manager).ConfigureAwait(false) : "bans off"; }
            catch (Exception error) { peers = "peers: " + error.Message; }
            var now = NowMs;
            int more;
            lock (watchGate)
            {
                if (now - hashFailLoggedAt < 2000 && !peers.Contains(", banned "))
                {
                    hashFailsUnlogged++;
                    return;
                }
                hashFailLoggedAt = now;
                more = hashFailsUnlogged;
                hashFailsUnlogged = 0;
            }
            var head = EdgeStreamingPieceRequester.Of(manager)?.HighPriorityPieceIndex;
            WatchReport($"hash failed: piece {piece} of {hash.Substring(0, 8)} (playhead piece {head?.ToString() ?? "?"}; {more} more since the last such line, {manager.HashFails} in all); {peers}");
        }

        private void WatchReport(string message)
        {
            ThreadPool.GetAvailableThreads(out var workers, out var io);
            ThreadPool.GetMaxThreads(out var maxWorkers, out var maxIo);
            ThreadPool.GetMinThreads(out var minWorkers, out _);
            var disk = engine?.DiskManager;
            var blocking = BlockingCalls.Describe();
            var line = $"{message} [pool busy {maxWorkers - workers} (min {minWorkers}), io {maxIo - io}; disk pending writes {(disk?.PendingWriteBytes ?? 0) / 1024} KiB, reads {(disk?.PendingReadBytes ?? 0) / 1024} KiB" +
                (blocking.Length == 0 ? "" : "; blocking: " + blocking) + "]";
            Log("watch: " + line);
            PlaybackTimeline.Shared.Add("watch", line);
        }
    }
}
