using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Ru7100.Core.Playback.Ass;

namespace Ru7100.Core.Ui
{
    /// One drawable piece of a styled-subtitle frame, in screen pixels: a text block with styled runs, or a filled box
    /// (a rectangle drawn with \p).
    public sealed class AssLine
    {
        public string Key { get; set; }
        public bool IsBox { get; set; }
        public int X { get; set; }
        public int Y { get; set; }
        public int W { get; set; }
        public int H { get; set; }
        public UiAlign Align { get; set; } = UiAlign.Center;
        /// Text: an opaque box behind the glyphs (BorderStyle 3). Box: its colour.
        public string Fill { get; set; }
        public double Opacity { get; set; } = 1;
        public List<UiTextRun> Runs { get; set; }
        public string Text { get; set; }
        public int Layer { get; set; }
        public int ReadOrder { get; set; }
        /// Fading, moving, karaoke or \t: the line changes between frames.
        public bool Animated { get; set; }
        /// Unpositioned bottom dialogue: moves up with the player's overlay, as plain subtitles do.
        public bool RaisesWithOverlay { get; set; }
        /// Line advance as a multiple of the first run's font size: ASS lines step by the authored font's full height.
        public double LineHeight { get; set; } = UiFormat.LineHeight;
    }

    /// Lays out the ASS events showing at one moment as positioned, styled text for the subtitle layer. What it draws:
    /// styles, \pos and \move, \an and margins, collisions between unpositioned lines, colours and alphas (\c \1c-\4c
    /// \alpha \1a-\4a), \fs \fscx \fscy \fn \b \i \u \s \bord \shad \blur \be \r, \fad and \fade, \t (sizes, colours,
    /// widths), karaoke (\k \kf \ko), \N \n \h, \q, rectangle \clip (a line clipped away is hidden) and rectangular \p
    /// drawings (as boxes). What it can't draw on a TV text painter: rotation (\frz and friends draw unrotated),
    /// shearing (a rightward \fax is drawn italic), vector clips, curved drawings (skipped), per-glyph spacing and embedded fonts (the device's font is used).
    public static class AssLayout
    {
        /// More lines than this in one frame (typesetting built from many slices): positioned ones beyond it are dropped.
        public const int MaxLines = 64;
        /// ASS sizes are a font's full Windows height (ascent + descent), which is this many ems for that font. The
        /// painter draws in the device's font, so the em size is taken from the font the author chose: the glyphs then
        /// come out about the size libass draws them.
        public static double EmFactor(string font)
        {
            var name = (font ?? "").Trim().TrimStart('@').ToLowerInvariant();
            foreach (var entry in FontHeights)
                if (name.StartsWith(entry.Key, StringComparison.Ordinal))
                    return entry.Value;
            return 1.2;
        }

        // Most specific first (Arial Black before Arial). Values: (usWinAscent + usWinDescent) / unitsPerEm.
        private static readonly KeyValuePair<string, double>[] FontHeights =
        {
            new KeyValuePair<string, double>("arial black", 1.41),
            new KeyValuePair<string, double>("arial", 1.117),
            new KeyValuePair<string, double>("roboto", 1.319),
            new KeyValuePair<string, double>("trebuchet", 1.161),
            new KeyValuePair<string, double>("comic sans", 1.394),
            new KeyValuePair<string, double>("times", 1.107),
            new KeyValuePair<string, double>("verdana", 1.215),
            new KeyValuePair<string, double>("consolas", 1.171),
            new KeyValuePair<string, double>("tahoma", 1.207),
            new KeyValuePair<string, double>("georgia", 1.136),
            new KeyValuePair<string, double>("impact", 1.219),
            new KeyValuePair<string, double>("open sans", 1.362),
            new KeyValuePair<string, double>("noto sans", 1.362),
            new KeyValuePair<string, double>("segoe ui", 1.33),
            new KeyValuePair<string, double>("calibri", 1.22),
            new KeyValuePair<string, double>("helvetica", 1.15),
        };

        public static List<AssLine> Render(AssScript script, IEnumerable<AssEvent> active, long timeMs, int width = UiFrame.Width, int height = UiFrame.Height)
        {
            var lines = new List<AssLine>();
            if (script == null || active == null)
                return lines;
            var sx = width / (double)script.PlayResX;
            var sy = height / (double)script.PlayResY;
            var placed = new List<AssLine>();
            var events = new List<AssEvent>(active);
            // Collisions are settled in the order lines appeared, then by layer: the earlier line keeps its place.
            events.Sort((a, b) => a.StartMs != b.StartMs ? a.StartMs.CompareTo(b.StartMs) : a.Layer != b.Layer ? a.Layer.CompareTo(b.Layer) : a.ReadOrder.CompareTo(b.ReadOrder));
            foreach (var e in events)
            {
                if (e == null || timeMs < e.StartMs || timeMs >= e.EndMs || string.IsNullOrEmpty(e.Text))
                    continue;
                try { RenderEvent(script, e, timeMs, sx, sy, width, height, placed, lines); }
                catch (Exception) { /* one malformed line never takes the others down */ }
            }
            if (lines.Count > MaxLines)
            {
                var kept = new List<AssLine>(MaxLines);
                foreach (var l in lines) if (!l.Key.EndsWith(":p", StringComparison.Ordinal) && kept.Count < MaxLines) kept.Add(l);
                foreach (var l in lines) if (l.Key.EndsWith(":p", StringComparison.Ordinal) && kept.Count < MaxLines) kept.Add(l);
                lines = kept;
            }
            lines.Sort((a, b) => a.Layer != b.Layer ? a.Layer.CompareTo(b.Layer) : a.ReadOrder.CompareTo(b.ReadOrder));
            return lines;
        }

        /// A hash of what the lines draw, so a frame is rebuilt only when it changes.
        public static long Signature(IReadOnlyList<AssLine> lines)
        {
            unchecked
            {
                long h = 1469598103934665603;
                void Mix(long v) { h = (h ^ v) * 1099511628211; }
                void MixS(string s) { Mix(s == null ? 0 : s.GetHashCode()); }
                if (lines == null) return 0;
                foreach (var l in lines)
                {
                    MixS(l.Key); Mix(l.X); Mix(l.Y); Mix(l.W); Mix(l.H); Mix((long)Math.Round(l.Opacity * 100)); MixS(l.Fill);
                    if (l.Runs != null)
                        foreach (var r in l.Runs) { MixS(r.Text); MixS(r.Color); MixS(r.OutlineColor); MixS(r.ShadowColor); Mix(r.FontSize); }
                }
                return h;
            }
        }

        // ---------------- one event ----------------

        private sealed class RunState
        {
            public string Font;
            public double Size, ScaleX, ScaleY, Spacing, BordX, BordY, ShadX, ShadY, Blur, Be, Fax;
            public bool Bold, Italic, Underline, Strike;
            public uint Primary, Secondary, Outline, Back;
            public long KStart = -1, KDur;
            public char KKind;
            public int Drawing;

            public static RunState From(AssStyle s) => new RunState().Reset(s);

            public RunState Reset(AssStyle s)
            {
                Font = s.FontName; Size = s.FontSize; ScaleX = s.ScaleX; ScaleY = s.ScaleY; Spacing = s.Spacing;
                BordX = BordY = s.OutlineWidth; ShadX = ShadY = s.Shadow; Blur = 0; Be = 0; Fax = 0;
                Bold = s.Bold; Italic = s.Italic; Underline = s.Underline; Strike = s.Strike;
                Primary = s.Primary; Secondary = s.Secondary; Outline = s.Outline; Back = s.Back;
                return this;
            }

            public RunState Clone() => (RunState)MemberwiseClone();

            /// \t: move the animatable values part of the way to `to`.
            public void Toward(RunState to, double p)
            {
                double L(double a, double b) => a + (b - a) * p;
                Size = L(Size, to.Size); ScaleX = L(ScaleX, to.ScaleX); ScaleY = L(ScaleY, to.ScaleY); Spacing = L(Spacing, to.Spacing);
                BordX = L(BordX, to.BordX); BordY = L(BordY, to.BordY); ShadX = L(ShadX, to.ShadX); ShadY = L(ShadY, to.ShadY);
                Blur = L(Blur, to.Blur); Be = L(Be, to.Be);
                Primary = Mix(Primary, to.Primary, p); Secondary = Mix(Secondary, to.Secondary, p);
                Outline = Mix(Outline, to.Outline, p); Back = Mix(Back, to.Back, p);
            }

            private static uint Mix(uint a, uint b, double p)
            {
                uint result = 0;
                for (var shift = 0; shift < 32; shift += 8)
                {
                    var ca = (double)((a >> shift) & 0xFF);
                    var cb = (double)((b >> shift) & 0xFF);
                    var c = (uint)Math.Max(0, Math.Min(255, Math.Round(ca + (cb - ca) * p)));
                    result |= c << shift;
                }
                return result;
            }
        }

        private sealed class LineState
        {
            public int Align;
            public bool AlignSet, PosSet, Animated, Rotated;
            public double PosX, PosY;
            public double[] Move, Fad, Fade, Clip;
            public bool InverseClip;
            public int WrapStyle;
        }

        private struct Segment
        {
            public RunState State;
            public string Text;
        }

        private static void RenderEvent(AssScript script, AssEvent e, long timeMs, double sx, double sy, int width, int height, List<AssLine> placed, List<AssLine> output)
        {
            var style = script.StyleFor(e.Style);
            var t = timeMs - e.StartMs;
            var duration = e.EndMs - e.StartMs;
            var state = RunState.From(style);
            var line = new LineState { Align = style.Alignment, WrapStyle = script.WrapStyle };
            var segments = new List<Segment>();
            var text = new StringBuilder();
            long karaoke = 0;
            var raw = e.Text;

            void Flush()
            {
                if (text.Length == 0) return;
                segments.Add(new Segment { State = state.Clone(), Text = text.ToString() });
                text.Clear();
            }

            for (var i = 0; i < raw.Length; i++)
            {
                var c = raw[i];
                if (c == '{')
                {
                    var close = raw.IndexOf('}', i + 1);
                    if (close > i)
                    {
                        Flush();
                        ApplyBlock(raw.Substring(i + 1, close - i - 1), state, line, script, style, t, duration, ref karaoke, false);
                        i = close;
                        continue;
                    }
                }
                if (c == '\\' && i + 1 < raw.Length)
                {
                    var n = raw[i + 1];
                    if (n == 'N') { text.Append('\n'); i++; continue; }
                    if (n == 'n') { text.Append(line.WrapStyle == 2 ? '\n' : ' '); i++; continue; }
                    if (n == 'h') { text.Append(' '); i++; continue; }
                }
                if (c == '\r') continue;
                text.Append(c == '\n' ? ' ' : c);
            }
            Flush();
            if (segments.Count == 0)
                return;

            var opacity = Opacity(line, t, duration);
            if (opacity <= 0.01)
                return;
            if (line.Fad != null || line.Fade != null || line.Move != null)
                line.Animated = true;

            double ax = 0, ay = 0;
            if (line.Move != null)
            {
                var m = line.Move;
                double t1 = m.Length >= 6 ? m[4] : 0, t2 = m.Length >= 6 ? m[5] : duration;
                if (t2 <= t1) { t1 = 0; t2 = duration; }
                var p = t <= t1 ? 0 : t >= t2 ? 1 : (t - t1) / (t2 - t1);
                ax = (m[0] + (m[2] - m[0]) * p) * sx;
                ay = (m[1] + (m[3] - m[1]) * p) * sy;
            }
            else if (line.PosSet)
            {
                ax = line.PosX * sx;
                ay = line.PosY * sy;
            }
            var positioned = line.PosSet;
            var column = (line.Align - 1) % 3;   // 0 left, 1 centre, 2 right
            var row = (line.Align - 1) / 3;      // 0 bottom, 1 middle, 2 top
            var key = "ass:" + e.StartMs.ToString(CultureInfo.InvariantCulture) + ":" + e.ReadOrder.ToString(CultureInfo.InvariantCulture)
                + ":" + e.Layer.ToString(CultureInfo.InvariantCulture) + (positioned ? ":p" : "");

            // Drawings: an event that is only a rectangle becomes a box; other shapes are skipped.
            var drawn = false;
            foreach (var s in segments)
            {
                if (s.State.Drawing <= 0) continue;
                drawn = true;
                if (segments.Count != 1 || !TryRect(s.Text, out var minX, out var minY, out var maxX, out var maxY))
                    continue;
                var scale = 1.0 / Math.Pow(2, s.State.Drawing - 1);
                var w = (int)Math.Round((maxX - minX) * scale * sx * s.State.ScaleX / 100);
                var h = (int)Math.Round((maxY - minY) * scale * sy * s.State.ScaleY / 100);
                if (w <= 0 || h <= 0) continue;
                var bx = positioned ? ax - (column == 0 ? 0 : column == 1 ? w / 2.0 : w) : (width - w) / 2.0;
                var by = positioned ? ay - (row == 2 ? 0 : row == 1 ? h / 2.0 : h) : height - script.StyleFor(e.Style).MarginV * sy - h;
                bx += minX * scale * sx;
                by += minY * scale * sy;
                var box = new AssLine
                {
                    Key = key + ":box", IsBox = true, X = (int)Math.Round(bx), Y = (int)Math.Round(by), W = w, H = h,
                    Fill = AssColor.ToRgba(s.State.Primary), Opacity = opacity, Layer = e.Layer, ReadOrder = e.ReadOrder, Animated = line.Animated,
                };
                if (Clipped(line, box, sx, sy)) continue;
                output.Add(box);
            }
            if (drawn)
                segments.RemoveAll(s => s.State.Drawing > 0);

            // Text runs.
            var borderScale = script.ScaledBorderAndShadow ? sy : height / 1080.0;
            var runs = new List<UiTextRun>();
            var plain = new StringBuilder();
            foreach (var s in segments)
            {
                var st = s.State;
                var colour = st.Primary;
                var outline = st.Outline;
                if (st.KStart >= 0)
                {
                    line.Animated = true;
                    var started = t >= st.KStart;
                    if (st.KKind == 'f')
                        started = st.KDur <= 0 ? started : t >= st.KStart + st.KDur / 2;
                    if (!started)
                    {
                        colour = st.Secondary;
                        if (st.KKind == 'o') outline |= 0xFF000000;
                    }
                }
                var run = new UiTextRun
                {
                    Text = s.Text,
                    FontSize = Math.Max(8, (int)Math.Round(st.Size * sy * st.ScaleY / 100 / EmFactor(st.Font))),
                    Color = AssColor.ToRgba(colour),
                    Bold = st.Bold, Italic = st.Italic || st.Fax <= -0.1, Underline = st.Underline, Strike = st.Strike,
                    Font = st.Font,
                    Blur = Round1(Math.Max(st.Blur, st.Be) * borderScale),
                };
                if (style.BorderStyle != 3)
                {
                    var bw = Math.Max(st.BordX, st.BordY) * borderScale;
                    if (bw > 0.05 && (outline >> 24) < 0xFF) { run.OutlineColor = AssColor.ToRgba(outline); run.OutlineWidth = Round1(bw); }
                }
                var sd = Math.Max(st.ShadX, st.ShadY) * borderScale;
                if (sd > 0.05 && (st.Back >> 24) < 0xFF) { run.ShadowColor = AssColor.ToRgba(st.Back); run.ShadowDepth = Round1(sd); }
                runs.Add(run);
                plain.Append(s.Text);
            }
            var words = plain.ToString();
            if (words.Trim().Length == 0)
                return;
            TrimRuns(runs);

            // Size estimate (the painter wraps and draws; this places the block).
            var ml = (e.MarginL > 0 ? e.MarginL : style.MarginL) * sx;
            var mr = (e.MarginR > 0 ? e.MarginR : style.MarginR) * sx;
            var mv = (e.MarginV > 0 ? e.MarginV : style.MarginV) * sy;
            var maxW = Math.Max(120, width - ml - mr);
            var lineHeight = EmFactor(runs[0].Font);
            Measure(runs, maxW, line.WrapStyle, lineHeight, out var textW, out var textH);
            var pad = 0.0;
            foreach (var r in runs) pad = Math.Max(pad, r.OutlineWidth + r.ShadowDepth);
            textH += pad * 2;
            if (style.BorderStyle == 3)
                textH += Math.Max(style.OutlineWidth, 0) * borderScale * 2;

            double x, y, boxW;
            if (positioned)
            {
                boxW = Math.Min(maxW, Math.Max(textW * 1.25, textW + 80));
                x = column == 0 ? ax : column == 1 ? ax - boxW / 2 : ax - boxW;
                y = row == 2 ? ay : row == 1 ? ay - textH / 2 : ay - textH;
            }
            else
            {
                boxW = maxW;
                x = ml;
                y = row == 2 ? mv : row == 1 ? (height - textH) / 2 : height - mv - textH;
            }
            var result = new AssLine
            {
                Key = key, X = (int)Math.Round(x), Y = (int)Math.Round(y), W = (int)Math.Round(boxW),
                H = Math.Max(1, (int)Math.Round(y + textH) - (int)Math.Round(y)),
                Align = column == 0 ? UiAlign.Start : column == 1 ? UiAlign.Center : UiAlign.End,
                Fill = style.BorderStyle == 3 ? AssColor.ToRgba(style.Outline) : null,
                Opacity = opacity, Runs = runs, Text = words, Layer = e.Layer, ReadOrder = e.ReadOrder, Animated = line.Animated,
                LineHeight = lineHeight,
            };
            if (Clipped(line, result, sx, sy))
                return;
            if (!positioned && row != 1)
                Unstack(result, row == 2, placed, height);
            result.RaisesWithOverlay = !positioned && row == 0;
            output.Add(result);
        }

        /// Unpositioned lines with the same vertical alignment don't overlap: a new bottom line moves up above the
        /// earlier ones, a new top line moves down below them.
        private static void Unstack(AssLine line, bool top, List<AssLine> placed, int height)
        {
            for (var guard = 0; guard < 32; guard++)
            {
                AssLine hit = null;
                foreach (var p in placed)
                    if (p.X < line.X + line.W && line.X < p.X + p.W && p.Y < line.Y + line.H && line.Y < p.Y + p.H) { hit = p; break; }
                if (hit == null) break;
                line.Y = top ? hit.Y + hit.H : hit.Y - line.H;
                if (line.Y < -line.H || line.Y > height) break;
            }
            placed.Add(line);
        }

        private static bool Clipped(LineState line, AssLine box, double sx, double sy)
        {
            if (line.Clip == null)
                return false;
            double cx1 = Math.Min(line.Clip[0], line.Clip[2]) * sx, cy1 = Math.Min(line.Clip[1], line.Clip[3]) * sy;
            double cx2 = Math.Max(line.Clip[0], line.Clip[2]) * sx, cy2 = Math.Max(line.Clip[1], line.Clip[3]) * sy;
            var overlaps = cx1 < box.X + box.W && box.X < cx2 && cy1 < box.Y + box.H && box.Y < cy2;
            if (!line.InverseClip)
                return !overlaps;
            return cx1 <= box.X && cy1 <= box.Y && cx2 >= box.X + box.W && cy2 >= box.Y + box.H;
        }

        private static double Opacity(LineState line, long t, long duration)
        {
            if (line.Fad != null)
            {
                double o = 1, t1 = line.Fad[0], t2 = line.Fad[1];
                if (t1 > 0 && t < t1) o = Math.Min(o, t / t1);
                if (t2 > 0 && t > duration - t2) o = Math.Min(o, (duration - t) / t2);
                return Math.Max(0, Math.Min(1, o));
            }
            if (line.Fade != null && line.Fade.Length >= 7)
            {
                var f = line.Fade;
                double a;
                if (t < f[3]) a = f[0];
                else if (t < f[4]) a = f[0] + (f[1] - f[0]) * (t - f[3]) / Math.Max(1, f[4] - f[3]);
                else if (t < f[5]) a = f[1];
                else if (t < f[6]) a = f[1] + (f[2] - f[1]) * (t - f[5]) / Math.Max(1, f[6] - f[5]);
                else a = f[2];
                return Math.Max(0, Math.Min(1, 1 - a / 255));
            }
            return 1;
        }

        /// Width of the widest visual line and the block height, at the given line advance.
        private static void Measure(List<UiTextRun> runs, double maxW, int wrapStyle, double lineHeight, out double width, out double height)
        {
            double widest = 0, total = 0, lineW = 0, lineSize = 0;
            void EndLine()
            {
                if (lineSize <= 0) lineSize = runs.Count > 0 ? runs[runs.Count - 1].FontSize : 32;
                var visual = wrapStyle == 2 || lineW <= maxW ? 1 : (int)Math.Ceiling(lineW / maxW);
                widest = Math.Max(widest, Math.Min(lineW, maxW));
                total += visual * lineSize * lineHeight;
                lineW = 0;
                lineSize = 0;
            }
            foreach (var r in runs)
            {
                var em = r.FontSize * (r.Bold ? 0.53 : 0.5);
                foreach (var ch in r.Text ?? "")
                {
                    if (ch == '\n') { EndLine(); continue; }
                    lineSize = Math.Max(lineSize, r.FontSize);
                    lineW += ch >= 0x2E80 ? r.FontSize : em;
                }
            }
            EndLine();
            width = widest;
            height = total;
        }

        /// Spaces at the start and end of each visual line don't count (authors leave them around \N).
        private static void TrimRuns(List<UiTextRun> runs)
        {
            if (runs.Count == 0) return;
            for (var i = 0; i < runs.Count; i++)
            {
                var parts = runs[i].Text.Split('\n');
                for (var j = 0; j < parts.Length; j++)
                {
                    if (j > 0) parts[j] = parts[j].TrimStart(' ');
                    if (j < parts.Length - 1) parts[j] = parts[j].TrimEnd(' ');
                }
                runs[i].Text = string.Join("\n", parts);
            }
            runs[0].Text = runs[0].Text.TrimStart(' ');
            runs[runs.Count - 1].Text = runs[runs.Count - 1].Text.TrimEnd(' ');
        }

        private static double Round1(double v) => Math.Round(v, 1);

        // ---------------- override tags ----------------

        // Longest first, so \fscx is not read as \fs and \blur not as \b.
        private static readonly string[] TagNames =
        {
            "iclip", "alpha", "xbord", "ybord", "xshad", "yshad",
            "clip", "blur", "bord", "shad", "fscx", "fscy", "move", "fade", "pbo",
            "fad", "fax", "fay", "frx", "fry", "frz", "fsp", "org", "pos",
            "1c", "2c", "3c", "4c", "1a", "2a", "3a", "4a", "an", "be", "fn", "fs", "fe", "fr", "kf", "ko",
            "a", "b", "c", "i", "k", "K", "p", "q", "r", "s", "t", "u",
        };

        private static void ApplyBlock(string block, RunState s, LineState line, AssScript script, AssStyle style, long t, long duration, ref long karaoke, bool insideTransform)
        {
            var i = 0;
            while (i < block.Length)
            {
                var slash = block.IndexOf('\\', i);
                if (slash < 0) break;
                i = slash + 1;
                string name = null;
                foreach (var candidate in TagNames)
                    if (string.CompareOrdinal(block, i, candidate, 0, candidate.Length) == 0) { name = candidate; break; }
                if (name != null) i += name.Length;
                string arg;
                var parens = i < block.Length && block[i] == '(';
                if (parens)
                    arg = ReadParens(block, ref i);
                else
                {
                    var next = block.IndexOf('\\', i);
                    if (next < 0) next = block.Length;
                    arg = block.Substring(i, next - i).Trim();
                    i = next;
                }
                if (name == null)
                    continue;
                Apply(name, arg, s, line, script, style, t, duration, ref karaoke, insideTransform);
            }
        }

        private static string ReadParens(string block, ref int i)
        {
            var depth = 0;
            var start = i + 1;
            for (var j = i; j < block.Length; j++)
            {
                if (block[j] == '(') depth++;
                else if (block[j] == ')' && --depth == 0)
                {
                    i = j + 1;
                    return block.Substring(start, j - start);
                }
            }
            i = block.Length;
            return block.Substring(Math.Min(start, block.Length));
        }

        private static void Apply(string name, string arg, RunState s, LineState line, AssScript script, AssStyle style, long t, long duration, ref long karaoke, bool insideTransform)
        {
            var empty = arg.Length == 0;
            double Num(double fallback) => AssScript.Num(arg, fallback);
            switch (name)
            {
                case "b": s.Bold = empty ? style.Bold : Bold(arg); break;
                case "i": s.Italic = empty ? style.Italic : AssScript.Int(arg, 0) != 0; break;
                case "u": s.Underline = empty ? style.Underline : AssScript.Int(arg, 0) != 0; break;
                case "s": s.Strike = empty ? style.Strike : AssScript.Int(arg, 0) != 0; break;
                case "fn": s.Font = empty ? style.FontName : arg; break;
                case "fs":
                    if (empty) s.Size = style.FontSize;
                    else if (arg[0] == '+' || arg[0] == '-') s.Size *= 1 + Num(0) / 10;
                    else { var v = Num(0); s.Size = v > 0 ? v : style.FontSize; }
                    break;
                case "fscx": s.ScaleX = empty ? style.ScaleX : Math.Max(0, Num(100)); break;
                case "fscy": s.ScaleY = empty ? style.ScaleY : Math.Max(0, Num(100)); break;
                case "fsp": s.Spacing = empty ? style.Spacing : Num(0); break;
                case "c":
                case "1c": s.Primary = empty ? (s.Primary & 0xFF000000) | (style.Primary & 0xFFFFFF) : AssColor.WithRgb(s.Primary, arg); break;
                case "2c": s.Secondary = empty ? (s.Secondary & 0xFF000000) | (style.Secondary & 0xFFFFFF) : AssColor.WithRgb(s.Secondary, arg); break;
                case "3c": s.Outline = empty ? (s.Outline & 0xFF000000) | (style.Outline & 0xFFFFFF) : AssColor.WithRgb(s.Outline, arg); break;
                case "4c": s.Back = empty ? (s.Back & 0xFF000000) | (style.Back & 0xFFFFFF) : AssColor.WithRgb(s.Back, arg); break;
                case "alpha":
                    if (empty)
                    {
                        s.Primary = Alpha(s.Primary, style.Primary); s.Secondary = Alpha(s.Secondary, style.Secondary);
                        s.Outline = Alpha(s.Outline, style.Outline); s.Back = Alpha(s.Back, style.Back);
                    }
                    else
                    {
                        s.Primary = AssColor.WithAlpha(s.Primary, arg); s.Secondary = AssColor.WithAlpha(s.Secondary, arg);
                        s.Outline = AssColor.WithAlpha(s.Outline, arg); s.Back = AssColor.WithAlpha(s.Back, arg);
                    }
                    break;
                case "1a": s.Primary = empty ? Alpha(s.Primary, style.Primary) : AssColor.WithAlpha(s.Primary, arg); break;
                case "2a": s.Secondary = empty ? Alpha(s.Secondary, style.Secondary) : AssColor.WithAlpha(s.Secondary, arg); break;
                case "3a": s.Outline = empty ? Alpha(s.Outline, style.Outline) : AssColor.WithAlpha(s.Outline, arg); break;
                case "4a": s.Back = empty ? Alpha(s.Back, style.Back) : AssColor.WithAlpha(s.Back, arg); break;
                case "bord": s.BordX = s.BordY = empty ? style.OutlineWidth : Math.Max(0, Num(0)); break;
                case "xbord": s.BordX = empty ? style.OutlineWidth : Math.Max(0, Num(0)); break;
                case "ybord": s.BordY = empty ? style.OutlineWidth : Math.Max(0, Num(0)); break;
                case "shad": s.ShadX = s.ShadY = empty ? style.Shadow : Math.Max(0, Num(0)); break;
                case "xshad": s.ShadX = empty ? style.Shadow : Math.Abs(Num(0)); break;
                case "yshad": s.ShadY = empty ? style.Shadow : Math.Abs(Num(0)); break;
                case "blur": s.Blur = Math.Max(0, Num(0)); break;
                case "be": s.Be = Math.Max(0, Num(0)); break;
                case "fr":
                case "frz":
                    var angle = Num(0) % 360;
                    if (Math.Abs(angle) > 0.5 && Math.Abs(Math.Abs(angle) - 360) > 0.5) line.Rotated = true;
                    break;
                case "r":
                    var keepDrawing = s.Drawing;
                    s.Reset(empty ? style : script.StyleFor(arg));
                    s.Drawing = keepDrawing;
                    break;
                case "k":
                case "K":
                case "kf":
                case "ko":
                    if (insideTransform) break;
                    var cs = (long)Math.Round(Math.Max(0, Num(0)) * 10);
                    s.KStart = karaoke;
                    s.KDur = cs;
                    s.KKind = name == "k" ? 'k' : name == "ko" ? 'o' : 'f';
                    karaoke += cs;
                    break;
                case "p": s.Drawing = Math.Max(0, AssScript.Int(arg, 0)); break;
                case "q": line.WrapStyle = Math.Max(0, Math.Min(3, AssScript.Int(arg, line.WrapStyle))); break;
                case "an":
                    var an = AssScript.Int(arg, 0);
                    if (!line.AlignSet && an >= 1 && an <= 9) { line.Align = an; line.AlignSet = true; }
                    break;
                case "a":
                    var a = AssScript.Int(arg, 0);
                    if (!line.AlignSet && a >= 1 && a <= 11) { line.Align = AssScript.FromLegacyAlignment(a); line.AlignSet = true; }
                    break;
                case "pos":
                    if (!line.PosSet && Numbers(arg, 2) is double[] pos) { line.PosX = pos[0]; line.PosY = pos[1]; line.PosSet = true; }
                    break;
                case "move":
                    if (!line.PosSet && Numbers(arg, 4) is double[] move) { line.Move = move; line.PosSet = true; }
                    break;
                case "fad":
                    if (line.Fad == null && line.Fade == null && Numbers(arg, 2) is double[] fad) line.Fad = fad;
                    break;
                case "fade":
                    if (line.Fad == null && line.Fade == null && Numbers(arg, 7) is double[] fade) line.Fade = fade;
                    break;
                case "clip":
                case "iclip":
                    if (!insideTransform && Numbers(arg, 4) is double[] clip && clip.Length == 4) { line.Clip = clip; line.InverseClip = name == "iclip"; }
                    break;
                case "t":
                    if (!insideTransform) Transform(arg, s, line, script, style, t, duration, ref karaoke);
                    break;
                case "fax": s.Fax = Num(0); break;   // shear: a lean to the right is drawn as italic
                // \fay \frx \fry \fe \org \pbo: not drawn by a text painter.
            }
        }

        /// \t([t1,t2,][accel,]tags): the tags' values reached by now.
        private static void Transform(string arg, RunState s, LineState line, AssScript script, AssStyle style, long t, long duration, ref long karaoke)
        {
            var tags = arg.IndexOf('\\');
            if (tags < 0) return;
            var numbers = new List<double>();
            foreach (var part in arg.Substring(0, tags).Split(','))
                if (part.Trim().Length > 0) numbers.Add(AssScript.Num(part, 0));
            double t1 = 0, t2 = duration, accel = 1;
            if (numbers.Count == 1) accel = numbers[0];
            else if (numbers.Count >= 2) { t1 = numbers[0]; t2 = numbers[1]; if (numbers.Count >= 3) accel = numbers[2]; }
            if (t2 <= t1) t2 = t1 + 1;
            var p = t <= t1 ? 0 : t >= t2 ? 1 : Math.Pow((t - t1) / (t2 - t1), accel <= 0 ? 1 : accel);
            if (t < t2) line.Animated = true;
            var to = s.Clone();
            var scratch = new LineState { AlignSet = true, PosSet = true, Fad = new double[0], WrapStyle = line.WrapStyle };
            ApplyBlock(arg.Substring(tags), to, scratch, script, style, t, duration, ref karaoke, true);
            s.Toward(to, p);
        }

        private static double[] Numbers(string arg, int min)
        {
            var parts = arg.Split(',');
            if (parts.Length < min) return null;
            var result = new double[parts.Length];
            for (var i = 0; i < parts.Length; i++)
                if (!double.TryParse(parts[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out result[i]))
                    return null;
            return result;
        }

        private static bool Bold(string arg)
        {
            var v = AssScript.Int(arg, 0);
            return v == 1 || v == -1 || v >= 600;
        }

        private static uint Alpha(uint current, uint style) => (current & 0xFFFFFF) | (style & 0xFF000000);

        /// An axis-aligned rectangle path ("m 0 0 l 100 0 100 50 0 50"), as most typesetting boxes are drawn.
        internal static bool TryRect(string path, out double minX, out double minY, out double maxX, out double maxY)
        {
            minX = minY = double.MaxValue;
            maxX = maxY = double.MinValue;
            var xs = new HashSet<double>();
            var ys = new HashSet<double>();
            var numbers = new List<double>();
            foreach (var token in path.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (token == "m" || token == "l" || token == "n") continue;
                if (token.Length == 1 && char.IsLetter(token[0])) return false;   // b, s, p, c: curves
                if (!double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) return false;
                numbers.Add(v);
            }
            if (numbers.Count < 8 || numbers.Count % 2 != 0) return false;
            for (var i = 0; i < numbers.Count; i += 2)
            {
                xs.Add(numbers[i]); ys.Add(numbers[i + 1]);
                minX = Math.Min(minX, numbers[i]); maxX = Math.Max(maxX, numbers[i]);
                minY = Math.Min(minY, numbers[i + 1]); maxY = Math.Max(maxY, numbers[i + 1]);
            }
            return xs.Count == 2 && ys.Count == 2;
        }
    }
}
