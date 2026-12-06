using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Ru7100.Core.Ui;

namespace Ru7100.TvUi
{
    /// DALi TextLabel markup builder for rich text nodes (UiNode.Runs, styled ASS subtitles).
    /// Plain .NET (no Tizen.NUI dependency) so unit tests can link and verify it directly.
    internal static class NuiRichMarkup
    {
        private const char Rlm = '\u200F';

        /// Builds Tizen.NUI (DALi) inline markup for a rich text node whose base properties (FontSize, Color, Bold,
        /// Italic, and all-underlined state) are already applied on the TextLabel from Runs[0].
        /// Only attributes that differ from the base emit inline tags, keeping single-style cues lightweight while
        /// supporting per-run colour, size, bold, italic, underline and strikethrough overrides.
        internal static string Markup(UiNode n, double pointsPerPixel = 0.75)
        {
            if (!UiRichText.Has(n))
                return Escape(n?.Text ?? "");

            var runs = n.Runs;
            var pieces = UiRichText.Pieces(runs);
            if (pieces.Count == 0)
                return "";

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

            var baseRun = runs[0];
            var baseSize = UiRichText.BaseSize(n);
            var baseColor = NormalizeHex(baseRun.Color);
            var baseBold = baseRun.Bold;
            var baseItalic = baseRun.Italic;
            var allUnderlined = AllUnderlined(runs);
            if (pointsPerPixel <= 0)
                pointsPerPixel = 0.75;

            var b = new StringBuilder();
            var open = -1;
            for (var i = 0; i < pieces.Count; i++)
            {
                var p = pieces[i];
                if (p.Run != open)
                {
                    if (open >= 0)
                        CloseRun(b, runs[open], baseSize, baseColor, baseBold, baseItalic, allUnderlined);
                    OpenRun(b, runs[p.Run], baseSize, baseColor, baseBold, baseItalic, allUnderlined, pointsPerPixel);
                    open = p.Run;
                }
                if (i > 0 && p.Line != pieces[i - 1].Line)
                    b.Append('\n');
                if (p.Empty)
                    continue;
                var embed = rtl[p.Line];
                if (embed && first[p.Line] == i)
                    b.Append(Rlm);
                AppendEscaped(b, runs[p.Run].Text, p.Start, p.End);
                if (embed && last[p.Line] == i)
                    b.Append(Rlm);
            }
            if (open >= 0)
                CloseRun(b, runs[open], baseSize, baseColor, baseBold, baseItalic, allUnderlined);
            return b.ToString();
        }

        internal static bool AllUnderlined(IReadOnlyList<UiTextRun> runs)
        {
            if (runs == null || runs.Count == 0)
                return false;
            for (var i = 0; i < runs.Count; i++)
                if (!runs[i].Underline)
                    return false;
            return true;
        }

        /// First run with a visible outline, or null.
        internal static UiTextRun PrimaryOutline(IReadOnlyList<UiTextRun> runs)
        {
            if (runs == null) return null;
            for (var i = 0; i < runs.Count; i++)
                if (UiRichText.HasOutline(runs[i]))
                    return runs[i];
            return null;
        }

        /// First run with a visible shadow, or null.
        internal static UiTextRun PrimaryShadow(IReadOnlyList<UiTextRun> runs)
        {
            if (runs == null) return null;
            for (var i = 0; i < runs.Count; i++)
                if (UiRichText.HasShadow(runs[i]))
                    return runs[i];
            return null;
        }

        private static bool NeedsFontTag(UiTextRun r, int baseSize, bool baseBold, bool baseItalic) =>
            r.FontSize != baseSize || r.Bold != baseBold || r.Italic != baseItalic;

        private static bool NeedsColorTag(UiTextRun r, string baseColor) =>
            !string.Equals(NormalizeHex(r.Color), baseColor, StringComparison.OrdinalIgnoreCase);

        private static void OpenRun(StringBuilder b, UiTextRun r, int baseSize, string baseColor, bool baseBold, bool baseItalic, bool allUnderlined, double pointsPerPixel)
        {
            if (NeedsColorTag(r, baseColor))
                b.Append("<color value='").Append(DaliHex(r.Color)).Append("'>");
            if (NeedsFontTag(r, baseSize, baseBold, baseItalic))
            {
                b.Append("<font");
                if (r.FontSize != baseSize)
                {
                    var pt = Math.Max(1.0, Math.Round(r.FontSize * pointsPerPixel, 1));
                    b.Append(" size='").Append(pt.ToString("0.#", CultureInfo.InvariantCulture)).Append('\'');
                }
                if (r.Bold != baseBold)
                    b.Append(" weight='").Append(r.Bold ? "bold" : "regular").Append('\'');
                if (r.Italic != baseItalic)
                    b.Append(" slant='").Append(r.Italic ? "italic" : "normal").Append('\'');
                b.Append('>');
            }
            if (r.Underline && !allUnderlined)
                b.Append("<u>");
            if (r.Strike)
                b.Append("<s>");
        }

        private static void CloseRun(StringBuilder b, UiTextRun r, int baseSize, string baseColor, bool baseBold, bool baseItalic, bool allUnderlined)
        {
            if (r.Strike)
                b.Append("</s>");
            if (r.Underline && !allUnderlined)
                b.Append("</u>");
            if (NeedsFontTag(r, baseSize, baseBold, baseItalic))
                b.Append("</font>");
            if (NeedsColorTag(r, baseColor))
                b.Append("</color>");
        }

        /// Converts "#RRGGBB" or "#RRGGBBAA" to DALi's 32-bit ARGB markup format ("0xAARRGGBB").
        internal static string DaliHex(string hex)
        {
            var norm = NormalizeHex(hex);
            // norm is "#RRGGBBAA"
            return "0x" + norm.Substring(7, 2) + norm.Substring(1, 6);
        }

        internal static string NormalizeHex(string hex)
        {
            if (string.IsNullOrEmpty(hex) || hex[0] != '#')
                return "#FFFFFFFF";
            if (hex.Length == 7)
                return (hex + "FF").ToUpperInvariant();
            if (hex.Length >= 9)
                return hex.Substring(0, 9).ToUpperInvariant();
            return "#FFFFFFFF";
        }

        internal static string Escape(string text)
        {
            if (string.IsNullOrEmpty(text))
                return "";
            var b = new StringBuilder(text.Length);
            AppendEscaped(b, text, 0, text.Length);
            return b.ToString();
        }

        private static void AppendEscaped(StringBuilder b, string text, int start, int end)
        {
            for (var i = start; i < end; i++)
            {
                var c = text[i];
                switch (c)
                {
                    case '&': b.Append("&amp;"); break;
                    case '<': b.Append("&lt;"); break;
                    case '>': b.Append("&gt;"); break;
                    case '\'': b.Append("&apos;"); break;
                    case '"': b.Append("&quot;"); break;
                    default: b.Append(c); break;
                }
            }
        }
    }
}
