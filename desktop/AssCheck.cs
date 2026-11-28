using System.Diagnostics;
using System.Net.Http.Headers;
using Ru7100.Core;
using Ru7100.Core.Playback.Ass;
using Ru7100.Core.Ui;
using Ru7100Probe;

/// Reads a real torrent's Matroska subtitle tracks the way the TV does: the file is served by the TV's own media server
/// and every byte read passes the subtitle tap. Reads the header, then `megabytes` from `startFraction`, and prints the
/// tracks, the ASS events found and how AssLayout places the ones showing at a few moments.
///   dotnet run --project desktop/TransportCheck.csproj -- --ass-check <hash> <fileIdx> <startFraction> <megabytes>
internal static class AssCheck
{
    public static async Task<int> RunAsync(string hash, int fileIndex, double startFraction, int megabytes)
    {
        var sw = Stopwatch.StartNew();
        var root = Directory.CreateTempSubdirectory("ru7100-ass-check-").FullName;
        using var opener = new TorrentSourceOpener(new TorrentSourceSettings { RootDirectory = root, Log = line => { if (line.Contains("opened")) Console.WriteLine("torrent: " + line); } });
        using var source = await opener.OpenAsync(new StreamCandidate { InfoHash = hash, FileIndex = fileIndex }, new CancellationTokenSource(TimeSpan.FromMinutes(3)).Token);
        var scanner = (source as IEmbeddedSubtitles)?.EmbeddedSubtitles;
        if (scanner == null) { Console.WriteLine("not a Matroska file"); return 2; }
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        async Task Read(long from, long count)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, source.PlayerUrl);
            req.Headers.Range = new RangeHeaderValue(from, from + count - 1);
            using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
            using var body = await res.Content.ReadAsStreamAsync();
            var buffer = new byte[64 * 1024];
            while (await body.ReadAsync(buffer) > 0) { }
        }
        await Read(0, 4L * 1024 * 1024);
        Console.WriteLine($"[{sw.Elapsed.TotalSeconds:0.0}s] header read; tracks known: {scanner.TracksKnown}");
        foreach (var t in scanner.Tracks)
            Console.WriteLine($"  track {t.Number} order {t.Order} {t.CodecId} {t.Language} '{t.Name}' default={t.IsDefault} forced={t.IsForced} header={t.Header?.Length ?? 0} chars");
        var from = (long)(source.LengthBytes * startFraction);
        await Read(from, (long)megabytes * 1024 * 1024);
        Console.WriteLine($"[{sw.Elapsed.TotalSeconds:0.0}s] read {megabytes} MB from {from / (1024 * 1024)} MB");
        var ass = scanner.Tracks.FirstOrDefault(t => t.IsAss);
        if (ass == null) { Console.WriteLine("no ASS track"); return 3; }
        var script = AssScript.Parse(ass.Header);
        Console.WriteLine($"track {ass.Number}: PlayRes {script.PlayResX}x{script.PlayResY}, styles: {string.Join(", ", script.Styles.Select(s => s.Name + " " + s.FontName + " " + s.FontSize))}");
        var blocks = scanner.Blocks(ass.Number, 0, long.MaxValue);
        Console.WriteLine($"{blocks.Count} events");
        foreach (var b in blocks.Take(40))
            Console.WriteLine($"  {b.StartMs / 1000.0,8:0.00} +{b.DurationMs / 1000.0:0.00}  {b.Text}");
        var events = blocks.Select(b => AssScript.ParseMatroskaBlock(b.Text, b.StartMs, b.DurationMs > 0 ? b.DurationMs : 4000)).Where(e => e != null).ToList();
        foreach (var e in events.Take(12))
        {
            var at = e.StartMs + Math.Min(500, (e.EndMs - e.StartMs) / 2);
            Console.WriteLine($"-- at {at / 1000.0:0.00}s");
            foreach (var l in AssLayout.Render(script, events, at))
                Console.WriteLine($"   {(l.IsBox ? "box" : "text")} {l.X},{l.Y} {l.W}x{l.H} {l.Align} op={l.Opacity:0.00} " +
                    (l.IsBox ? l.Fill : string.Join(" | ", l.Runs.Select(r => $"'{r.Text.Replace("\n", "\\n")}' {r.FontSize}px {r.Color} ol={r.OutlineColor}/{r.OutlineWidth} sh={r.ShadowColor}/{r.ShadowDepth}{(r.Italic ? " i" : "")}{(r.Bold ? " b" : "")}"))));
        }
        return 0;
    }
}
