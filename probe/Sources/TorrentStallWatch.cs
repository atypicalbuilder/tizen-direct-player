using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using MonoTorrent.Client;
using Ru7100.Core.Playback;

namespace Ru7100Probe
{
    /// What our code is doing on MonoTorrent's main loop right now (set only on that thread), so a stalled loop can be
    /// pinned to a call of ours or to MonoTorrent itself.
    internal static class MainLoopProbe
    {
        public static int ThreadId = -1;
        private static volatile string step = "";
        private static long since;

        public static string Enter(string what)
        {
            if (Environment.CurrentManagedThreadId != Volatile.Read(ref ThreadId))
                return null;
            var previous = step;
            step = what;
            Volatile.Write(ref since, Stopwatch.GetTimestamp());
            return previous;
        }

        public static void Leave(string previous)
        {
            if (previous == null)
                return;
            step = previous;
            Volatile.Write(ref since, Stopwatch.GetTimestamp());
        }

        public static string Describe()
        {
            var s = step;
            var ms = (Stopwatch.GetTimestamp() - Volatile.Read(ref since)) * 1000 / Stopwatch.Frequency;
            return string.IsNullOrEmpty(s) ? "outside our code (MonoTorrent's own work)" : $"in our '{s}' for {ms / 1000.0:0.0} s";
        }
    }

    /// Stall watch for the torrent engine. A dedicated thread (so a starved thread pool cannot silence it) checks every
    /// 5 s and logs "watch: ..." lines, also kept in the playback timeline, when something has been stuck for 10 s or
    /// more: the MonoTorrent main loop not answering a posted ping, the engine gate held (by whom, and who waits), the
    /// throttle gate held, or a playing torrent's cache monitor not completing its once-a-second tick (and the step it
    /// is in). Each report carries the thread pool's free worker and I/O threads. Costs one sleep-mostly thread.
    public sealed partial class TorrentSourceOpener
    {
        private const long StallMs = 10_000;
        private readonly object watchGate = new object();
        private readonly List<OpenedTorrent> watchedStreams = new List<OpenedTorrent>();
        private Thread watchThread;
        private int gateWaiters;
        private string gateWaiter = "";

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

        private void WatchLoop()
        {
            SynchronizationContext mainLoop = null;
            try
            {
                mainLoop = typeof(ClientEngine).GetField("MainLoop", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                    ?.GetValue(null) as SynchronizationContext;
            }
            catch (Exception error) { Log("watch: main loop not reachable: " + error.Message); }
            long pingSent = 0;
            var pingAnswered = 1;
            mainLoop?.Post(_ => Volatile.Write(ref MainLoopProbe.ThreadId, Environment.CurrentManagedThreadId), null);
            while (!lifetime.IsCancellationRequested)
            {
                try
                {
                    Thread.Sleep(Volatile.Read(ref pingAnswered) == 1 ? 5000 : 1000);
                    var now = NowMs;
                    if (mainLoop != null)
                    {
                        if (Volatile.Read(ref pingAnswered) == 1)
                        {
                            Volatile.Write(ref pingAnswered, 0);
                            var sent = pingSent = now;
                            mainLoop.Post(_ =>
                            {
                                Volatile.Write(ref pingAnswered, 1);
                                var late = NowMs - sent;
                                if (late >= 2000)
                                    WatchReport($"main loop answered after {late / 1000.0:0.0} s");
                            }, null);
                        }
                        else if (Due(now - pingSent))
                        {
                            OpenedTorrent[] busy;
                            lock (watchGate)
                                busy = watchedStreams.ToArray();
                            var caches = string.Join(", ", busy.Select(s => s.Entry.Hash.Substring(0, 8) + " cache lock " + (s.Entry.Cache == null ? "n/a" : s.Entry.Cache.GateFree() ? "free" : "HELD by " + s.Entry.Cache.GateHolder)));
                            WatchReport($"main loop not answering for {(now - pingSent) / 1000} s; it is {MainLoopProbe.Describe()}; {caches}");
                        }
                    }

                    var holder = gateHolder;
                    var gateHeld = (long)(DateTime.UtcNow - gateSince).TotalMilliseconds;
                    if (!string.IsNullOrEmpty(holder) && Due(gateHeld))
                        WatchReport($"engine gate held {gateHeld / 1000} s by {holder}; {Volatile.Read(ref gateWaiters)} waiting (latest {gateWaiter})");

                    OpenedTorrent[] streams;
                    lock (watchGate)
                        streams = watchedStreams.ToArray();
                    foreach (var stream in streams)
                    {
                        var beat = now - Volatile.Read(ref stream.MonitorBeatMs);
                        if (Due(beat))
                            WatchReport($"cache monitor {stream.Entry.Hash} has not finished a tick for {beat / 1000} s (step: {stream.MonitorStep})");
                        var throttleSince = Volatile.Read(ref stream.Entry.ThrottleHeldSinceMs);
                        if (throttleSince > 0 && Due(now - throttleSince))
                            WatchReport($"throttle gate of {stream.Entry.Hash} held {(now - throttleSince) / 1000} s (step: {stream.Entry.ThrottleStep})");
                    }
                }
                catch (ThreadInterruptedException) { break; }
                catch (Exception error) { Log("watch: " + error.Message); }
            }
        }

        /// Report a stall when it first passes 10 s, then every 30 s while it lasts (the loop runs every 5 s).
        private static bool Due(long stuckMs) =>
            stuckMs >= StallMs && (stuckMs < StallMs + 5000 || (stuckMs - StallMs) % 30_000 < 5000);

        private void WatchReport(string message)
        {
            ThreadPool.GetAvailableThreads(out var workers, out var io);
            ThreadPool.GetMaxThreads(out var maxWorkers, out var maxIo);
            var line = $"{message} [pool free {workers}/{maxWorkers} workers, {io}/{maxIo} io]";
            Log("watch: " + line);
            PlaybackTimeline.Shared.Add("watch", line);
        }
    }
}
