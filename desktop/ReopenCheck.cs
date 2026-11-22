using System.Diagnostics;
using Ru7100.Core;
using Ru7100Probe;

/// Re-open check: a start that is abandoned (cancelled after <cancelAfterSeconds>, like Back during "starting") and
/// asked for again at once must start. Each round uses a fresh opener and data directory, so the torrent is one that
/// was never played. Exit code 1 when a second open fails.
/// Usage: [RU7100_PORT=29317] dotnet run --project desktop/TransportCheck.csproj -- --reopen-check <infohash> [fileIndex] [rounds] [cancelAfterSeconds]
internal static class ReopenCheck
{
    public static async Task<int> RunAsync(string infoHash, int fileIndex, int rounds, double cancelAfterSeconds)
    {
        var failures = 0;
        var verbose = Environment.GetEnvironmentVariable("RU7100_VERBOSE") == "1";
        for (var round = 1; round <= rounds; round++)
        {
            var root = Directory.CreateTempSubdirectory("ru7100-reopen-").FullName;
            var sw = Stopwatch.StartNew();
            void Say(string line) => Console.WriteLine($"[{round}:{sw.Elapsed.TotalSeconds,6:0.0}] {line}");
            var settings = new TorrentSourceSettings { RootDirectory = root, Log = line => { if (verbose || line.Contains("stopped unplayed") || line.Contains("resume")) Say(line); } };
            if (int.TryParse(Environment.GetEnvironmentVariable("RU7100_PORT"), out var port))
                settings.ListenPorts = new[] { port };
            using (var opener = new TorrentSourceOpener(settings))
            {
                var candidate = new StreamCandidate { InfoHash = infoHash, FileIndex = fileIndex };
                try
                {
                    using var abandoned = new CancellationTokenSource(TimeSpan.FromSeconds(cancelAfterSeconds));
                    using var first = await opener.OpenAsync(candidate, abandoned.Token);
                    Say("first open finished before it could be abandoned (round not counted)");
                    continue;
                }
                catch (Exception error) { Say("first open abandoned: " + error.GetType().Name); }
                try
                {
                    using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(90));
                    using var second = await opener.OpenAsync(candidate, budget.Token);
                    Say($"second open ok: {second.LengthBytes / (1024 * 1024)} MB, {second.Peers} peers");
                }
                catch (Exception error)
                {
                    failures++;
                    Say("SECOND OPEN FAILED: " + error.GetType().Name + ": " + error.Message);
                }
            }
            try { Directory.Delete(root, true); } catch (Exception) { }
        }
        Console.WriteLine($"RESULT: {failures} of {rounds} re-opens failed");
        return failures > 0 ? 1 : 0;
    }
}
