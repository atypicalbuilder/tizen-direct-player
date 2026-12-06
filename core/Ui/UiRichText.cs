using System.Collections.Generic;

namespace Ru7100.Core.Ui
{
    /// Shared rules for rich text nodes (UiNode.Runs, styled subtitles), so every painter reads a node the same way:
    ///   - a node is rich when Runs holds at least one run (null or empty: plain, drawn from Text);
    ///   - rich text is never cut: no ellipsis, no clamping to the lines that fit;
    ///   - the first run's FontSize is the node's base size (the backing box, direction marks, and blank lines in the
    ///     preview; on the TV and Android a blank line keeps the size of the run that holds its line break);
    ///   - a wrapped node sits at the top of its box, an unwrapped one is centred vertically (as plain text);
    ///   - each visual line ("\n" inside any run) takes its direction from the whole line, across runs.
    /// Producers keep Text as the runs' joined text (the mirror pass resolves Rtl from it) and hand over a new list when
    /// any run changes: painters compare runs field by field, but the same list object counts as unchanged.
    public static class UiRichText
    {
        public static bool Has(UiNode n) => n.Runs != null && n.Runs.Count > 0;

        /// The node's base font size: the first run's.
        public static int BaseSize(UiNode n) => Has(n) ? n.Runs[0].FontSize : n.FontSize;

        /// Line advance of a rich node as a multiple of its base size.
        public static double LineHeight(UiNode n) => n.LineHeight > 0 ? n.LineHeight : UiFormat.LineHeight;

        /// One stretch of one run on one visual line: Text[Start, End) of run Run.
        public struct Piece
        {
            public int Run, Start, End, Line;
            public bool Empty => End <= Start;
        }

        /// The runs cut at their line breaks ("\n" or "\r\n"), in reading order. A break inside a run starts a new piece of
        /// the same run (painters put the break inside that run's styling, so a blank line keeps its size); a run with no
        /// text gives no piece.
        public static List<Piece> Pieces(IReadOnlyList<UiTextRun> runs)
        {
            var pieces = new List<Piece>();
            if (runs == null)
                return pieces;
            var line = 0;
            for (var r = 0; r < runs.Count; r++)
            {
                var text = runs[r]?.Text;
                if (string.IsNullOrEmpty(text))
                    continue;
                var start = 0;
                while (true)
                {
                    var brk = text.IndexOf('\n', start);
                    var end = brk < 0 ? text.Length : brk;
                    var cut = brk > start && text[brk - 1] == '\r' ? end - 1 : end;
                    pieces.Add(new Piece { Run = r, Start = start, End = cut, Line = line });
                    if (brk < 0)
                        break;
                    line++;
                    start = brk + 1;
                }
            }
            return pieces;
        }

        /// Number of visual lines the pieces span.
        public static int LineCount(List<Piece> pieces) => pieces.Count == 0 ? 0 : pieces[pieces.Count - 1].Line + 1;

        /// Paragraph direction of each visual line: per-line nodes take the line's first strong character across all its
        /// runs (a line with none: the node's resolved direction); other nodes use the node's resolved direction.
        public static bool[] LineRtl(UiNode n, List<Piece> pieces)
        {
            var rtl = new bool[LineCount(pieces)];
            for (var i = 0; i < rtl.Length; i++)
                rtl[i] = n.Rtl;
            if (n.TextDir != UiTextDir.PerLine)
                return rtl;
            var decided = new bool[rtl.Length];
            foreach (var p in pieces)
            {
                if (decided[p.Line] || p.Empty)
                    continue;
                var strong = UiBidi.FirstStrong(n.Runs[p.Run].Text, p.Start, p.End);
                if (strong == 0)
                    continue;
                rtl[p.Line] = strong < 0;
                decided[p.Line] = true;
            }
            return rtl;
        }

        /// Whether a "#RRGGBB" / "#RRGGBBAA" colour draws anything (null or alpha 00: no).
        public static bool Visible(string color) =>
            !string.IsNullOrEmpty(color) && !(color.Length == 9 && color[7] == '0' && color[8] == '0');

        public static bool HasOutline(UiTextRun r) => r.OutlineWidth > 0 && Visible(r.OutlineColor);

        public static bool HasShadow(UiTextRun r) => r.ShadowDepth > 0 && Visible(r.ShadowColor);
    }
}
