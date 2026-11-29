using System.Diagnostics;
using System.Net.Http.Headers;
using System.Reflection;
using MonoTorrent.Client;
using Ru7100.Core;
using Ru7100.Core.Playback;
using Ru7100Probe;
using Ru7100Probe.Utp;

/// Playback-like soak of one torrent file through the TV's TorrentSourceOpener (160 MB RAM cache, defaults as on the
/// TV): a single open-ended range read with backpressure at a fixed rate, like AVPlay. Every second it pings the
/// MonoTorrent main loop and samples the bytes ready at the cursor. RED (exit 1) when the main loop stops answering
/// for 10 s, the thread pool leaves a queued item waiting 3 s (exit 3), or the reader starves for 30 s; GREEN (exit 0)
/// after the given minutes. The thread pool is set up as on the TV (12 minimum threads); run with
/// DOTNET_PROCESSOR_COUNT=4 for the TV's cores. STALL_SILENCE_AT=<seconds> makes every peer go silent at that point, as
/// when the TV loses its network: the starving reader is then expected and only the main loop and the thread pool count.
///   dotnet run --project desktop/TransportCheck.csproj -- --stall-check <hash> <fileIdx> <startFraction> <rateKBps> <minutes> [prefetch]
internal static class StallCheck
{
    public static async Task<int> RunAsync(string hash, int fileIndex, double startFraction, int rateKBps, double minutes, bool prefetch)
    {
        ThreadPool.SetMinThreads(12, 12);   // as probe/Program.cs on the TV
        var silenceAt = double.TryParse(Environment.GetEnvironmentVariable("STALL_SILENCE_AT"), out var at) ? at : -1;
        var sw = Stopwatch.StartNew();
        string T() => $"[{sw.Elapsed.TotalSeconds,7:0.0}]";
        var root = Directory.CreateTempSubdirectory("ru7100-stall-check-").FullName;
        using var opener = new TorrentSourceOpener(new TorrentSourceSettings
        {
            RootDirectory = root,
            Log = line => Console.WriteLine($"{T()} torrent: {line}"),
            EnableUtp = Environment.GetEnvironmentVariable("STALL_NO_UTP") != "1",
            BanBadPeers = Environment.GetEnvironmentVariable("STALL_NO_BAN") != "1",
        });
        var candidate = new StreamCandidate { InfoHash = hash, FileIndex = fileIndex };
        if (prefetch)
            Console.WriteLine($"{T()} prefetch: " + await opener.PrefetchAsync(candidate, new CancellationTokenSource(TimeSpan.FromMinutes(3)).Token));
        using var source = await opener.OpenAsync(candidate, new CancellationTokenSource(TimeSpan.FromMinutes(3)).Token);
        Console.WriteLine($"{T()} opened, length {source.LengthBytes / (1024 * 1024)} MB");
        var playhead = source as IPlayheadSource;

        var loopField = typeof(ClientEngine).GetField("MainLoop", BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        var loop = (SynchronizationContext)loopField!.GetValue(null)!;

        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var start = (long)(source.LengthBytes * startFraction);
        using var req = new HttpRequestMessage(HttpMethod.Get, source.PlayerUrl);
        req.Headers.Range = new RangeHeaderValue(start, null);
        using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        var body = await res.Content.ReadAsStreamAsync();
        long read = 0;
        long lastProgressMs = sw.ElapsedMilliseconds;
        var done = new CancellationTokenSource();
        var reader = Task.Run(async () =>
        {
            var buffer = new byte[64 * 1024];
            var paced = Stopwatch.StartNew();
            while (!done.IsCancellationRequested)
            {
                var n = await body.ReadAsync(buffer, done.Token);
                if (n <= 0) break;
                read += n;
                Volatile.Write(ref lastProgressMs, sw.ElapsedMilliseconds);
                var due = read * 1000.0 / (rateKBps * 1024.0) - paced.ElapsedMilliseconds;
                if (due > 0) await Task.Delay((int)due, done.Token);
            }
        });

        var deadline = TimeSpan.FromMinutes(minutes);
        var verdict = 0;
        long poolSent = 0;
        var poolAnswered = new[] { 1 };
        var poolWorst = 0L;
        while (sw.Elapsed < deadline)
        {
            await Task.Delay(1000);
            if (silenceAt >= 0 && sw.Elapsed.TotalSeconds >= silenceAt && !MeteredPeerConnection.SilencedForTests)
            {
                MeteredPeerConnection.SilencedForTests = true;
                Console.WriteLine($"{T()} SILENCE: every peer goes quiet now");
            }
            // The thread pool: a queued item must run within 3 s (the TV's freeze starved it for minutes).
            var nowMs = sw.ElapsedMilliseconds;
            if (Volatile.Read(ref poolAnswered[0]) == 1)
            {
                Volatile.Write(ref poolAnswered[0], 0);
                var sent = poolSent = nowMs;
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    Volatile.Write(ref poolAnswered[0], 1);
                    var late = sw.ElapsedMilliseconds - sent;
                    if (late > Interlocked.Read(ref poolWorst))
                        Interlocked.Exchange(ref poolWorst, late);
                });
            }
            else if (nowMs - poolSent > 3000)
            {
                ThreadPool.GetAvailableThreads(out var free, out _);
                ThreadPool.GetMaxThreads(out var max, out _);
                Console.WriteLine($"{T()} RED: thread pool left a queued item waiting {(nowMs - poolSent) / 1000.0:0.0} s, {max - free} busy (pid {Environment.ProcessId})");
                verdict = 3;
                break;
            }
            var ping = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pinged = Stopwatch.StartNew();
            loop.Post(_ => ping.TrySetResult(true), null);
            var answered = await Task.WhenAny(ping.Task, Task.Delay(10_000)) == ping.Task;
            var starved = (sw.ElapsedMilliseconds - Volatile.Read(ref lastProgressMs)) / 1000.0;
            if ((int)sw.Elapsed.TotalSeconds % 5 == 0 || !answered)
            {
                ThreadPool.GetAvailableThreads(out var free, out _);
                ThreadPool.GetMaxThreads(out var max, out _);
                Console.WriteLine($"{T()} read {(start + read) / (1024 * 1024)} MB  ahead {playhead?.ContiguousBytesAhead / 1024 ?? -1} KiB  firstMissing {playhead?.FirstMissingPiece}  rate {source.DownloadBytesPerSecond / 1024:0} KiB/s  peers {source.Peers}  ping {pinged.ElapsedMilliseconds} ms  starved {starved:0} s  pool busy {max - free} worst lag {Interlocked.Exchange(ref poolWorst, 0)} ms");
            }
            if (!answered)
            {
                Console.WriteLine($"{T()} RED: MonoTorrent main loop did not answer for 10 s (pid {Environment.ProcessId})");
                verdict = 1;
                break;
            }
            if (starved > 30 && silenceAt < 0)
            {
                Console.WriteLine($"{T()} RED: reader starved {starved:0} s with the main loop answering (pid {Environment.ProcessId})");
                verdict = 2;
                break;
            }
        }
        if (verdict == 0)
            Console.WriteLine($"{T()} GREEN: {minutes} min without a stall");
        else if (Environment.GetEnvironmentVariable("STALL_HOLD") == "1")
        {
            Console.WriteLine("holding the process for inspection (Ctrl+C to quit)");
            await Task.Delay(Timeout.Infinite);
        }
        done.Cancel();
        Environment.Exit(verdict);
        return verdict;
    }
}
