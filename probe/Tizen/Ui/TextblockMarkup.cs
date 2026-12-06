using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using Ru7100.Core.Ui;

namespace Ru7100.TvUi
{
    /// Evas textblock markup for text nodes (ElmFramePainter). Plain .NET, no ElmSharp, so the tests link this file.
    internal static class TextblockMarkup
    {
        private const string Rle = "\u200F\u202B", Pdf = "\u202C\u200F";

        /// Evas textblock markup.
        internal static string Markup(UiNode n)
        {
            if (UiRichText.Has(n))
                return RunsMarkup(n);
            var b = new StringBuilder();
            AppendAlign(b, n.Align);
            b.Append("<font_size=").Append(n.FontSize.ToString(CultureInfo.InvariantCulture)).Append('>');
            if (n.Bold)
                b.Append("<font_weight=Bold>");
            b.Append("<color=").Append(TextblockColor(n.Color)).Append('>');
            if (n.Stroke != null)   // EFL has no wide text stroke: a soft outline in the stroke colour around the fill
                b.Append("<style=soft_outline outline_color=").Append(TextblockColor(n.Stroke)).Append('>');
            else if (n.Outline)
                b.Append("<style=outline_soft_shadow outline_color=#000000FF shadow_color=#000000C0>");
            if (n.Fill != null)
                b.Append("<backing=on backing_color=").Append(TextblockColor(n.Fill)).Append('>');
            var lines = (n.Text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            b.Append(string.Join("<br>", lines.Select(line => BidiLine(line ?? "", n))));
            if (n.Fill != null)
                b.Append("</backing>");
            if (n.Outline || n.Stroke != null)
                b.Append("</style>");
            b.Append("</color>");
            if (n.Bold)
                b.Append("</font_weight>");
            b.Append("</font_size></align>");
            return b.ToString();
        }

        /// One encoded line. EFL lays every paragraph out left to right (mirroring is off), so a line that reads right to
        /// left (the node's resolved direction, or each line's own for per-line text) is wrapped RLM RLE … PDF RLM: the
        /// embedding makes even a line that starts with Latin read right to left, and the marks keep neutral punctuation
        /// at its ends. Left-to-right lines are unchanged.
        internal static string BidiLine(string line, UiNode n)
        {
            var encoded = WebUtility.HtmlEncode(line);
            bool rtl;
            if (n.TextDir == UiTextDir.PerLine)
            {
                var strong = UiBidi.FirstStrong(line);
                rtl = strong == 0 ? n.Rtl : strong < 0;
            }
            else
                rtl = n.Rtl;
            if (!rtl || line.Length == 0)
                return encoded;
            return Rle + encoded + Pdf;
        }

        private static void AppendAlign(StringBuilder b, UiAlign align)
        {
            switch (align)
            {
                case UiAlign.Center: b.Append("<align=center>"); break;
                case UiAlign.End: b.Append("<align=right>"); break;
                default: b.Append("<align=left>"); break;
            }
        }

        // ---- rich text (UiNode.Runs; shared rules in UiRichText) ----
        //
        // One span per run, inside the node's alignment and backing, with the first run's size as the base (direction
        // marks); a line break sits inside the run that holds it, so a blank line keeps that run's size. A visual line that reads right to left is embedded as for plain text (RLM RLE ... PDF
        // RLM) from its first to its last character across runs, closed before the <br>. Tags close in exact reverse
        // order. Run.Font is not used: the TV draws everything in its UI font.

        private static string RunsMarkup(UiNode n)
        {
            var runs = n.Runs;
            var pieces = UiRichText.Pieces(runs);
            var rtl = UiRichText.LineRtl(n, pieces);
            var first = new int[rtl.Length];
            var last = new int[rtl.Length];
            for (var l = 0; l < rtl.Length; l++)
                first[l] = last[l] = -1;
            for (var i = 0; i < pieces.Count; i++)
            {
                if (pieces[i].Empty)
                    continue;
                var line = pieces[i].Line;
                if (first[line] < 0)
                    first[line] = i;
                last[line] = i;
            }

            var b = new StringBuilder();
            AppendAlign(b, n.Align);
            b.Append("<font_size=").Append(UiRichText.BaseSize(n).ToString(CultureInfo.InvariantCulture)).Append('>');
            if (n.LineHeight > 0)   // authored line advance in px, instead of the font's natural line height
                b.Append("<linesize=").Append(((int)System.Math.Round(UiRichText.BaseSize(n) * n.LineHeight)).ToString(CultureInfo.InvariantCulture)).Append('>');
            if (n.Fill != null)
                b.Append("<backing=on backing_color=").Append(TextblockColor(n.Fill)).Append('>');
            var open = -1;
            for (var i = 0; i < pieces.Count; i++)
            {
                var p = pieces[i];
                if (p.Run != open)
                {
                    if (open >= 0)
                        CloseRun(b, runs[open]);
                    OpenRun(b, runs[p.Run]);
                    open = p.Run;
                }
                if (i > 0 && p.Line != pieces[i - 1].Line)
                    b.Append("<br>");   // inside the run that holds the break: a blank line keeps that run's size
                if (p.Empty)
                    continue;
                var embed = rtl[p.Line];
                if (embed && first[p.Line] == i)
                    b.Append(Rle);
                b.Append(WebUtility.HtmlEncode(runs[p.Run].Text.Substring(p.Start, p.End - p.Start)));
                if (embed && last[p.Line] == i)
                    b.Append(Pdf);
            }
            if (open >= 0)
                CloseRun(b, runs[open]);
            if (n.Fill != null)
                b.Append("</backing>");
            if (n.LineHeight > 0)
                b.Append("</linesize>");
            b.Append("</font_size></align>");
            return b.ToString();
        }

        private static void OpenRun(StringBuilder b, UiTextRun r)
        {
            var color = TextblockColor(r.Color);
            b.Append("<font_size=").Append(r.FontSize.ToString(CultureInfo.InvariantCulture)).Append('>');
            b.Append("<color=").Append(color).Append('>');
            if (r.Bold)
                b.Append("<font_weight=Bold>");
            if (r.Italic)
                b.Append("<font_style=Italic>");
            if (r.Underline)
                b.Append("<underline=on underline_color=").Append(color).Append('>');
            if (r.Strike)
                b.Append("<strikethrough=on strikethrough_color=").Append(color).Append('>');
            var style = EffectStyle(r);
            if (style != null)
            {
                b.Append("<style=").Append(style);
                if (UiRichText.HasOutline(r))
                    b.Append(" outline_color=").Append(TextblockColor(r.OutlineColor));
                if (UiRichText.HasShadow(r))
                    b.Append(" shadow_color=").Append(TextblockColor(r.ShadowColor));
                b.Append('>');
            }
        }

        private static void CloseRun(StringBuilder b, UiTextRun r)
        {
            if (EffectStyle(r) != null)
                b.Append("</style>");
            if (r.Strike)
                b.Append("</strikethrough>");
            if (r.Underline)
                b.Append("</underline>");
            if (r.Italic)
                b.Append("</font_style>");
            if (r.Bold)
                b.Append("</font_weight>");
            b.Append("</color></font_size>");
        }

        /// The EFL textblock effect closest to a run's outline, shadow and blur, or null for none. EFL offers a fixed menu
        /// of thin effects (a 1 px outline, a soft outline about 2 px wide, 1 px and 2 px shadows, hard or soft), not widths:
        ///   outline only:     width < 2 and no blur: outline; width >= 2 or blur: soft_outline
        ///   shadow only:      depth < 3: shadow (blur: soft_shadow); depth >= 3: far_shadow (blur: far_soft_shadow)
        ///   outline + shadow: width < 2, depth < 2 and no blur: outline_shadow; otherwise outline_soft_shadow (the look
        ///                     plain subtitles already have: the soft shadow thickens the dark edge)
        ///   neither:          none (EFL cannot blur the glyphs themselves)
        /// An outline or shadow with no colour, or a fully transparent one, counts as none.
        internal static string EffectStyle(UiTextRun r)
        {
            var outline = UiRichText.HasOutline(r);
            var shadow = UiRichText.HasShadow(r);
            var soft = r.Blur > 0;
            if (outline && shadow)
                return r.OutlineWidth < 2 && r.ShadowDepth < 2 && !soft ? "outline_shadow" : "outline_soft_shadow";
            if (outline)
                return r.OutlineWidth >= 2 || soft ? "soft_outline" : "outline";
            if (shadow)
                return r.ShadowDepth >= 3 ? (soft ? "far_soft_shadow" : "far_shadow") : soft ? "soft_shadow" : "shadow";
            return null;
        }

        internal static string TextblockColor(string hex) => string.IsNullOrEmpty(hex) ? "#FFFFFFFF" : hex.Length == 7 ? hex + "FF" : hex;
    }
}
