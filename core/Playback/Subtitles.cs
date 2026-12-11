using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Ru7100.Core.Playback
{
    // ---- Companion interfaces for IPlayerBackend (the shared contract lacks these; see report). ----

    /// A backend that can select embedded subtitle tracks and surface their cues to the app subtitle layer
    /// instead of rendering them natively.
    public interface ISubtitleCapablePlayer
    {
        /// null turns embedded subtitles off.
        void SelectEmbeddedSubtitle(int? index);
        /// Applies a timing offset to embedded cues (positive = later). Clamped to ±30 s.
        void SetEmbeddedSubtitleOffset(int offsetMs);
        event EventHandler<SubtitleCue> SubtitleCue;
        int? SelectedAudio { get; }
    }

    /// A backend that can report the platform interrupting playback (the TV taking the decoder or audio for another app).
    public interface IInterruptiblePlayer
    {
        /// The reason of an interruption since the last call (and clears it), or null.
        string TakeInterruption();
    }

    /// A backend with a configurable video area (fullscreen or a region of interest).
    public interface IVideoAreaPlayer
    {
        void SetFullscreen();
        void SetVideoArea(int x, int y, int width, int height);
    }

    public interface ISubtitleLoader
    {
        Task<string> LoadTextAsync(string url, CancellationToken token);
    }

    public sealed class HttpSubtitleLoader : ISubtitleLoader, IDisposable
    {
        public const int MaxBytes = 4 * 1024 * 1024;
        private readonly HttpClient http;
        private readonly TimeSpan total;

        /// total: the whole download, headers and body (HttpClient.Timeout alone stops at the headers here).
        public HttpSubtitleLoader(HttpMessageHandler handler = null, TimeSpan? total = null)
        {
            http = handler == null ? new HttpClient() : new HttpClient(handler);
            this.total = total ?? TimeSpan.FromSeconds(20);
            http.Timeout = this.total;
        }

        public async Task<string> LoadTextAsync(string url, CancellationToken token)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                throw new InvalidDataException("Subtitles must use HTTP.");
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                deadline.CancelAfter(total);
                try
                {
                    using (var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false))
                    // Older runtimes ignore tokens on an in-flight body read: disposing the response ends it.
                    using (deadline.Token.Register(() => { try { response.Dispose(); } catch (Exception) { } }))
                    {
                        response.EnsureSuccessStatusCode();
                        if (response.Content.Headers.ContentLength > MaxBytes)
                            throw new InvalidDataException("The subtitle file is too large.");
                        using (var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        using (var body = new MemoryStream())
                        {
                            var chunk = new byte[16 * 1024];
                            int read;
                            while ((read = await stream.ReadAsync(chunk, 0, chunk.Length, deadline.Token).ConfigureAwait(false)) > 0)
                            {
                                if (body.Length + read > MaxBytes)
                                    throw new InvalidDataException("The subtitle file is too large.");
                                body.Write(chunk, 0, read);
                            }
                            deadline.Token.ThrowIfCancellationRequested();
                            return DecodeText(body.ToArray());
                        }
                    }
                }
                catch (Exception error) when (deadline.IsCancellationRequested && !token.IsCancellationRequested && !(error is InvalidDataException))
                {
                    throw new TimeoutException($"The subtitle download did not finish within {total.TotalSeconds:0} s.");
                }
            }
        }

        /// UTF-8 when valid, otherwise Latin-1.
        public static string DecodeText(byte[] body)
        {
            body = body ?? Array.Empty<byte>();
            try { return new UTF8Encoding(false, true).GetString(body).TrimStart('\uFEFF'); }
            catch (DecoderFallbackException) { }
            return Encoding.GetEncoding("ISO-8859-1").GetString(body);
        }

        public void Dispose() => http.Dispose();
    }

    /// External cue list. Styled files keep their script and share the timeline used for alignment.
    public sealed class SubtitleText
    {
        // "-->" with or without spaces; 1-3 fraction digits ("00:00:01,5" is 1.5 s).
        private static readonly Regex Timing = new Regex(
            @"^(?<start>(?:\d+:)?\d{1,2}:\d{2}[,.]\d{1,3})\s*-->\s*(?<end>(?:\d+:)?\d{1,2}:\d{2}[,.]\d{1,3})(?:\s|$)");
        private static readonly Regex Tags = new Regex(@"<[^>]+>|\{\\[^}]*\}");
        private static readonly Regex TagBlock = new Regex(@"\{\\[^}]*(?:\}|$)");   // a block cut short runs to the end
        private static readonly Regex Drawing = new Regex(@"\\p([0-9]+)");
        private static readonly Regex Html = new Regex(@"<[^>]+>");
        /// CRLF, CR CR LF (files converted twice) and bare CR are all one line break.
        private static readonly Regex Newlines = new Regex(@"\r*\n|\r");
        /// Overlaps shorter than this are timing-tool slop: the earlier cue ends where the next starts. Longer ones are
        /// real (two speakers, a sign over dialogue) and both cues show, stacked.
        public const long StackOverlapMs = 1000;

        private readonly long[] starts;
        // Display segments: what is on screen from segmentStart[i] until segmentEnd[i]. A segment showing one cue
        // reuses that cue's object, so the pump (which compares references) emits once per change, not per tick.
        private readonly long[] segmentStart;
        private readonly long[] segmentEnd;
        private readonly SubtitleCue[] segmentCue;

        internal Ass.AssScript Script { get; }
        private readonly Ass.AssEvent[] events;
        private readonly long[] latestEnd;

        public SubtitleText(string content)
        {
            // Add-on URLs often have no extension. Index overlapping events once at load time so
            // playback and arbitrary seeks never scan or sort the whole script on the UI thread.
            if (content != null && content.IndexOf("[Events]", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                var script = Ass.AssScript.Parse(content);
                if (script.Events.Count > 0)
                {
                    Script = script;
                    events = script.Events.OrderBy(e => e.StartMs).ToArray();
                    starts = events.Select(e => e.StartMs).ToArray();
                    latestEnd = new long[events.Length];
                    for (int i = 0; i < events.Length; i++)
                        latestEnd[i] = Math.Max(i == 0 ? 0 : latestEnd[i - 1], events[i].EndMs);
                    segmentStart = segmentEnd = Array.Empty<long>();
                    segmentCue = Array.Empty<SubtitleCue>();
                    return;
                }
            }
            var normalized = Newlines.Replace((content ?? "").TrimStart('\uFEFF'), "\n");
            var parsed = new List<SubtitleCue>();
            var text = new List<string>();
            long start = 0, end = 0;
            var open = false;
            void Close()
            {
                if (open)
                {
                    var cleaned = CleanCue(string.Join("\n", text));
                    if (cleaned.Length > 0)
                        parsed.Add(new SubtitleCue { StartMs = start, DurationMs = end - start, Text = cleaned });
                }
                open = false;
                text.Clear();
            }
            foreach (var raw in normalized.Split('\n'))
            {
                var line = raw.Trim();
                var match = line.IndexOf("-->", StringComparison.Ordinal) >= 0 ? Timing.Match(line) : Match.Empty;
                if (match.Success)
                {
                    // Files without blank lines between cues: the number right above a timing line is its index, not text.
                    if (open && text.Count > 0 && IsIndex(text[text.Count - 1]))
                        text.RemoveAt(text.Count - 1);
                    Close();
                    if (TryTimestamp(match.Groups["start"].Value, out var s) && TryTimestamp(match.Groups["end"].Value, out var e) && s < e)
                    {
                        open = true;
                        start = s;
                        end = e;
                    }
                    continue;
                }
                if (line.Length == 0)
                    Close();
                else if (open)
                    text.Add(raw);
            }
            Close();
            SubtitleRtl.NormalizeLegacyPunctuation(parsed);
            var cues = parsed.OrderBy(cue => cue.StartMs).ToArray();
            starts = cues.Select(cue => cue.StartMs).ToArray();
            Segments(cues, out segmentStart, out segmentEnd, out segmentCue);
        }

        public int Count => starts.Length;

        /// Cue start times in order (for alignment).
        public IReadOnlyList<long> Starts => starts;

        internal IEnumerable<Ass.AssEvent> StyledEventsAt(long positionMs)
        {
            if (events == null)
                yield break;
            int low = 0, high = starts.Length;
            while (low < high)
            {
                int mid = (low + high) / 2;
                if (starts[mid] <= positionMs) low = mid + 1;
                else high = mid;
            }
            for (int i = low - 1; i >= 0 && latestEnd[i] > positionMs; i--)
                if (events[i].EndMs > positionMs)
                    yield return events[i];
        }

        /// What is on screen at a media position (overlapping plain cues stacked into one), or null.
        public SubtitleCue At(long positionMs)
        {
            int low = 0, high = segmentStart.Length - 1, found = -1;
            while (low <= high)
            {
                var mid = (low + high) / 2;
                if (segmentStart[mid] <= positionMs) { found = mid; low = mid + 1; }
                else high = mid - 1;
            }
            return found >= 0 && positionMs < segmentEnd[found] ? segmentCue[found] : null;
        }

        /// Cleans one cue for the subtitle layer (external files and the player's embedded cues alike): markup and
        /// ASS override tags removed, ASS line breaks (\N) and hard spaces (\h) applied, HTML entities decoded, and
        /// characters the TV's text engine would draw as a replacement box removed (control characters, a stray CR,
        /// zero-width space, BOM, bidi isolates). The bidi marks EFL treats as invisible (U+200E/U+200F, U+202A-202E)
        /// stay: they carry the file's own direction. Lines are trimmed and empty ones dropped.
        public static string CleanCue(string text)
        {
            if (string.IsNullOrEmpty(text))
                return "";
            // Strip ASS override blocks (including truncated ones at end-of-cue) and vector drawings ({\p1}…{\p0}).
            var stripped = new StringBuilder(text.Length);
            var drawing = false;
            var at = 0;
            foreach (Match block in TagBlock.Matches(text))
            {
                if (!drawing)
                    stripped.Append(text, at, block.Index - at);
                var modes = Drawing.Matches(block.Value);
                if (modes.Count > 0)
                    drawing = modes[modes.Count - 1].Groups[1].Value.TrimStart('0').Length > 0;
                at = block.Index + block.Length;
            }
            if (!drawing)
                stripped.Append(text, at, text.Length - at);
            var s = Html.Replace(stripped.ToString(), "");
            if (s.IndexOf('\\') >= 0)
                s = s.Replace("\\N", "\n").Replace("\\n", "\n").Replace("\\h", " ");
            if (s.IndexOf('&') >= 0)
                s = WebUtility.HtmlDecode(s);   // after the tags: "&lt;3" stays text
            var b = new StringBuilder(s.Length);
            for (var i = 0; i < s.Length; i++)
            {
                var c = s[i];
                switch (c)
                {
                    case '\r':
                        if (i + 1 < s.Length && s[i + 1] == '\n')
                            continue;
                        b.Append('\n');
                        continue;
                    case '\n':
                    case '\u2028':
                    case '\u2029':
                        b.Append('\n');
                        continue;
                    case '\t':
                    case '\u00A0':
                        b.Append(' ');
                        continue;
                    case '\u200B':   // zero-width space
                    case '\u2060':   // word joiner
                    case '\uFEFF':   // BOM / zero-width no-break space
                    case '\u061C':   // Arabic letter mark
                    case '\u2066':   // bidi isolates (not invisible to EFL 1.20)
                    case '\u2067':
                    case '\u2068':
                    case '\u2069':
                    case '\uFFFE':
                    case '\uFFFF':
                    case '\u007F':
                        continue;
                }
                if (c < ' ')
                    continue;   // other C0 control characters
                b.Append(c);
            }
            var lines = b.ToString().Split('\n');
            var kept = new List<string>(lines.Length);
            foreach (var line in lines)
            {
                var trimmed = line.Trim();
                if (trimmed.Length > 0)
                    kept.Add(trimmed);
            }
            return string.Join("\n", kept);
        }

        private static bool IsIndex(string line)
        {
            var t = line.Trim();
            if (t.Length == 0)
                return false;
            foreach (var c in t)
                if (c < '0' || c > '9')
                    return false;
            return true;
        }

        private static void Segments(SubtitleCue[] cues, out long[] starts, out long[] ends, out SubtitleCue[] shown)
        {
            // Where each cue stops showing: at its end, or where the next one starts after a small overlap.
            var until = new long[cues.Length];
            for (var i = 0; i < cues.Length; i++)
            {
                until[i] = cues[i].StartMs + cues[i].DurationMs;
                var j = i + 1;
                while (j < cues.Length && cues[j].StartMs == cues[i].StartMs)
                    j++;   // cues starting together stack; the hand-over is to the first that starts later
                if (j < cues.Length)
                {
                    var next = cues[j].StartMs;
                    if (next < until[i] && until[i] - next < StackOverlapMs)
                        until[i] = next;
                }
            }
            var points = cues.Select(c => c.StartMs).Concat(until).Distinct().OrderBy(p => p).ToArray();
            var s = new List<long>();
            var e = new List<long>();
            var c2 = new List<SubtitleCue>();
            var active = new List<int>();
            var nextCue = 0;
            for (var k = 0; k + 1 < points.Length; k++)
            {
                var at = points[k];
                active.RemoveAll(i => until[i] <= at);
                while (nextCue < cues.Length && cues[nextCue].StartMs <= at)
                {
                    if (until[nextCue] > at)
                        active.Add(nextCue);
                    nextCue++;
                }
                if (active.Count == 0)
                    continue;
                var to = points[k + 1];
                // One cue reuses its own object; a stack is a new cue (duplicate entries of the same line show once).
                var texts = active.Select(i => cues[i].Text).Distinct().ToList();
                var cue = texts.Count == 1 ? cues[active[0]] : new SubtitleCue { StartMs = at, DurationMs = to - at, Text = string.Join("\n", texts) };
                if (c2.Count > 0 && ReferenceEquals(c2[c2.Count - 1], cue) && e[e.Count - 1] == at)
                {
                    e[e.Count - 1] = to;
                    continue;
                }
                s.Add(at);
                e.Add(to);
                c2.Add(cue);
            }
            starts = s.ToArray();
            ends = e.ToArray();
            shown = c2.ToArray();
        }

        private static bool TryTimestamp(string value, out long milliseconds)
        {
            milliseconds = 0;
            var parts = value.Replace(',', '.').Split(':');
            if (parts.Length < 2 || parts.Length > 3)
                return false;
            if (!double.TryParse(parts[parts.Length - 1], NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
                return false;
            if (!int.TryParse(parts[parts.Length - 2], NumberStyles.None, CultureInfo.InvariantCulture, out var minutes))
                return false;
            var hours = 0;
            if (parts.Length == 3 && !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out hours))
                return false;
            milliseconds = (long)Math.Round(((hours * 60 + minutes) * 60 + seconds) * 1000);
            return true;
        }
    }

    /// Position-driven pump for external cues. The offset is applied here (app-side), so both directions work.
    /// Embedded cues arrive from the player at presentation time; their offset is applied by the backend
    /// (Tizen Player.SetSubtitleOffset), since an app-side offset could only delay them.
    public sealed class SubtitleCuePump
    {
        private Func<long, SubtitleCue> lookup;
        private SubtitleCue current;

        public event EventHandler<SubtitleCue> CueChanged;

        public int OffsetMs { get; set; }

        /// The subtitle's clock against the file's (a release shift or speed fix); the viewer's OffsetMs shifts on top.
        public SubtitleTiming Timing { get; set; } = SubtitleTiming.Identity;

        public void SetSource(Func<long, SubtitleCue> source)
        {
            lookup = source;
            Emit(null);
        }

        public void SetSource(SubtitleText text) => SetSource(text == null ? (Func<long, SubtitleCue>)null : text.At);

        public void Update(long positionMs)
        {
            var source = lookup;
            if (source == null)
                return;
            Emit(source(Timing.ToSubtitle(positionMs - OffsetMs)));
        }

        private void Emit(SubtitleCue cue)
        {
            if (ReferenceEquals(cue, current))
                return;
            current = cue;
            CueChanged?.Invoke(this, cue ?? SubtitleCue.Clear);
        }
    }
}
