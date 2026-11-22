using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Ru7100.Core;
using Ru7100Probe;

/// Rolling-cache integrity check: plays one torrent through the TV's cache settings at a paced read rate (a player
/// that is much slower than the swarm), and compares (a) every piece served to the player and (b) every piece the
/// cache holds, with the torrent's piece hashes. It also reports how long the player waited for data beyond its own
/// pacing, and the media server's read misses. Exit code 1 when any byte differs.
/// Usage: [CACHE_MB=160] [DISK_CACHE_MB=8] [RU7100_PORT=29317] [SEEK_EVERY_S=20 [SEEK_BACK_MB=16]] dotnet run --project desktop/TransportCheck.csproj -- --integrity-check
///        <infohash> [fileIndex] [minutes] [startMB] [readKiBPerSecond]
internal static class IntegrityCheck
{
    public static async Task<int> RunAsync(string infoHash, int fileIndex, double minutes, long startMb, int readKiBPerSecond)
    {
        var root = Directory.CreateTempSubdirectory("ru7100-integrity-").FullName;
        var sw = Stopwatch.StartNew();
        void Say(string line) => Console.WriteLine($"[{sw.Elapsed.TotalSeconds,7:0.0}] {line}");
        var settings = new TorrentSourceSettings
        {
            RootDirectory = root,
            Log = line => { if (line.Contains("cache") || line.Contains("buffer") || line.Contains("hash")) Say(line); },
        };
        if (long.TryParse(Environment.GetEnvironmentVariable("CACHE_MB"), out var cacheMb))
            settings.StreamCacheBytes = cacheMb * 1024 * 1024;
        // 0 turns MonoTorrent's own block cache off, so every block of a present piece is in the rolling cache.
        if (int.TryParse(Environment.GetEnvironmentVariable("DISK_CACHE_MB"), out var diskCacheMb))
            settings.DiskCacheBytes = diskCacheMb * 1024 * 1024;
        if (int.TryParse(Environment.GetEnvironmentVariable("RU7100_PORT"), out var port))
            settings.ListenPorts = new[] { port };   // when a TV on this network holds the default port on the router
        using var opener = new TorrentSourceOpener(settings);
        var candidate = new StreamCandidate { InfoHash = infoHash, FileIndex = fileIndex };
        using var source = await opener.OpenAsync(candidate, new CancellationTokenSource(TimeSpan.FromMinutes(3)).Token);
        var first = opener.AuditCache(infoHash) ?? throw new InvalidOperationException("no rolling cache for this torrent");
        var pieceLength = first.PieceLength;
        Say($"opened: {source.LengthBytes / (1024 * 1024)} MB, piece {pieceLength / 1024} KiB, {first.Pieces} pieces, cache {first.Cache}");

        var cacheCorrupt = new SortedSet<int>();
        var servedCorrupt = new SortedSet<int>();
        var servedPieces = 0;
        var longestWait = TimeSpan.Zero;
        var waitsOverOneSecond = 0;
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(minutes));
        var auditing = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                try { await Task.Delay(15000, stop.Token); } catch (OperationCanceledException) { break; }
                var audit = opener.AuditCache(infoHash);
                if (audit == null) continue;
                foreach (var piece in audit.Corrupt)
                    if (cacheCorrupt.Add(piece))
                        Say($"CACHE CORRUPT: piece {piece} is marked present but its bytes do not match its hash");
                var stats = opener.StatsOf(infoHash);
                Say($"audit: {audit.Checked} present pieces checked ({audit.Incomplete} not whole in the cache), {audit.Corrupt.Count} corrupt now ({cacheCorrupt.Count} so far); served {servedPieces} pieces, {servedCorrupt.Count} corrupt, longest wait {longestWait.TotalSeconds:0.0} s; peers {stats?.OpenConnections}, {source.DownloadBytesPerSecond / 1024:0} KiB/s; cache {audit.Cache}");
            }
        });

        // One long range from a piece boundary, read at a fixed rate like a player: single-file offsets are torrent
        // offsets when the file starts the torrent (checked below through the first served piece's hash).
        var start = startMb * 1024 * 1024 / pieceLength * pieceLength;
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        HttpResponseMessage response = null;
        Stream body = null;
        async Task OpenRangeAsync(long from)
        {
            body?.Dispose();
            response?.Dispose();
            using var request = new HttpRequestMessage(HttpMethod.Get, source.PlayerUrl);
            request.Headers.Range = new RangeHeaderValue(from, null);
            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            body = await response.Content.ReadAsStreamAsync();
        }
        await OpenRangeAsync(start);
        // SEEK_EVERY_S / SEEK_BACK_MB: every so often the player jumps back and plays on from there (a new range, as
        // AVPlay's seek opens), so pieces that were arriving at the old position meet evictions for the new one.
        var seekEvery = double.TryParse(Environment.GetEnvironmentVariable("SEEK_EVERY_S"), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var everySeconds) && everySeconds > 0 ? TimeSpan.FromSeconds(everySeconds) : (TimeSpan?)null;
        var seekBackPieces = (int)Math.Max(1, (long.TryParse(Environment.GetEnvironmentVariable("SEEK_BACK_MB"), out var backMb) ? backMb : 16) * 1024 * 1024 / pieceLength);
        var sinceSeek = Stopwatch.StartNew();
        var seeks = 0;
        var piece = (int)(start / pieceLength);
        var buffer = new byte[pieceLength];
        var bytesPerSecond = readKiBPerSecond * 1024L;
        var paced = Stopwatch.StartNew();
        long served = 0;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var length = (int)Math.Min(pieceLength, source.LengthBytes - (long)piece * pieceLength);
                if (length <= 0) break;
                var got = 0;
                while (got < length)
                {
                    var want = (int)Math.Min(length - got, 64 * 1024);
                    var waiting = Stopwatch.StartNew();
                    var read = await body.ReadAsync(buffer.AsMemory(got, want), stop.Token);
                    if (waiting.Elapsed > longestWait) longestWait = waiting.Elapsed;
                    if (waiting.Elapsed > TimeSpan.FromSeconds(1)) { waitsOverOneSecond++; Say($"WAIT: {waiting.Elapsed.TotalSeconds:0.0} s for data in piece {piece}"); }
                    if (read == 0) throw new IOException($"the stream ended inside piece {piece} at byte {got}");
                    got += read;
                    served += read;
                    var due = TimeSpan.FromSeconds((double)served / bytesPerSecond) - paced.Elapsed;
                    if (due > TimeSpan.Zero)
                        await Task.Delay(due, stop.Token);
                }
                servedPieces++;
                if (!SHA1.HashData(buffer.AsSpan(0, length)).AsSpan().SequenceEqual(opener.PieceHashOf(infoHash, piece)))
                {
                    servedCorrupt.Add(piece);
                    Say($"SERVED CORRUPT: piece {piece} (file offset {(long)piece * pieceLength / (1024 * 1024)} MB) reached the player with wrong bytes");
                }
                piece++;
                if (seekEvery.HasValue && sinceSeek.Elapsed >= seekEvery.Value && piece > seekBackPieces)
                {
                    piece -= seekBackPieces;
                    seeks++;
                    Say($"SEEK: back {seekBackPieces} pieces to piece {piece}");
                    await OpenRangeAsync((long)piece * pieceLength);
                    sinceSeek.Restart();
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException error) { Say("stream: " + error.Message); }
        finally
        {
            body?.Dispose();
            response?.Dispose();
        }
        stop.Cancel();
        await auditing;
        var misses = Ru7100.Core.Playback.PlaybackTimeline.Shared.Lines(600, "http").Where(line => line.Contains("read miss")).ToList();
        foreach (var miss in misses.Take(20))
            Say("MISS: " + miss);
        Say($"RESULT: served {servedPieces} pieces ({served / (1024 * 1024)} MB) at {readKiBPerSecond} KiB/s; seeks: {seeks}; waits over 1 s: {waitsOverOneSecond}, longest {longestWait.TotalSeconds:0.0} s; read misses: {misses.Count}; corrupt served: {servedCorrupt.Count} [{string.Join(",", servedCorrupt)}]; corrupt in cache: {cacheCorrupt.Count} [{string.Join(",", cacheCorrupt.Take(40))}]");
        try { Directory.Delete(root, true); } catch (Exception) { }
        return servedCorrupt.Count + cacheCorrupt.Count > 0 ? 1 : 0;
    }
}
