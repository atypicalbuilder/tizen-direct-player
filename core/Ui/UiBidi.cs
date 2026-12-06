using System;
using System.Globalization;
using System.Text;

namespace Ru7100.Core.Ui
{
    /// Text direction helpers shared by layouts and painters. Painters get a resolved paragraph direction per text node
    /// (UiNode.Rtl, from UiDirection); inside a sentence, values of the other direction are wrapped with explicit
    /// embeddings plus a mark (not isolates: older fribidi builds on TVs do not know them).
    public static class UiBidi
    {
        public const char Lrm = '\u200E', Rlm = '\u200F', Alm = '\u061C';
        public const char Lre = '\u202A', Rle = '\u202B', Pdf = '\u202C', Lro = '\u202D', Rlo = '\u202E';
        public const char Lri = '\u2066', Rli = '\u2067', Fsi = '\u2068', Pdi = '\u2069';

        /// Invisible direction controls: marks, embeddings, overrides and isolates. They take no width.
        public static bool IsControl(char c) =>
            c == Lrm || c == Rlm || c == Alm || (c >= Lre && c <= Rlo) || (c >= Lri && c <= Pdi);

        /// Strong right-to-left code points: the Unicode blocks of the right-to-left scripts (U+0590-U+08FF), their
        /// presentation forms (U+FB1D-U+FDFF, U+FE70-U+FEFF) and the supplementary right-to-left ranges.
        public static bool IsStrongRtl(int codePoint) =>
            (codePoint >= 0x0590 && codePoint <= 0x08FF)
            || (codePoint >= 0xFB1D && codePoint <= 0xFDFF)
            || (codePoint >= 0xFE70 && codePoint <= 0xFEFE)
            || (codePoint >= 0x10800 && codePoint <= 0x10FFF)
            || (codePoint >= 0x1E800 && codePoint <= 0x1EFFF);

        /// Direction of the first strong character: 1 left-to-right, -1 right-to-left, 0 none (digits and punctuation
        /// only). As in the Unicode bidi algorithm, LRM and RLM are strong. Unlike it, text inside an explicit embedding
        /// or isolate is skipped, so a sentence that starts with a wrapped value takes the direction of the words around
        /// it (the mark Wrap puts after the value).
        public static int FirstStrong(string text) => FirstStrong(text, 0, text?.Length ?? 0);

        public static int FirstStrong(string text, int start, int end)
        {
            if (text == null)
                return 0;
            var depth = 0;
            for (var i = start; i < end; i++)
            {
                var c = text[i];
                if (c == Lre || c == Rle || c == Lro || c == Rlo || c == Lri || c == Rli || c == Fsi)
                {
                    depth++;
                    continue;
                }
                if (c == Pdf || c == Pdi)
                {
                    if (depth > 0) depth--;
                    continue;
                }
                if (depth > 0)
                    continue;
                if (c == Lrm)
                    return 1;
                if (c == Rlm || c == Alm)
                    return -1;
                int codePoint = c;
                if (char.IsHighSurrogate(c) && i + 1 < end && char.IsLowSurrogate(text[i + 1]))
                {
                    codePoint = char.ConvertToUtf32(c, text[i + 1]);
                    if (IsStrongRtl(codePoint))
                        return -1;
                    if (IsLetter(CharUnicodeInfo.GetUnicodeCategory(text, i)))
                        return 1;
                    i++;
                    continue;
                }
                if (IsStrongRtl(codePoint))
                {
                    if (IsStrongInRtlBlock(c))
                        return -1;
                    continue;   // combining marks, digits and number signs of those blocks
                }
                if (char.IsLetter(c))
                    return 1;
            }
            return 0;
        }

        // The right-to-left blocks also hold combining marks, digits and number signs, which are not strong; their
        // letters and punctuation are.
        private static bool IsStrongInRtlBlock(char c)
        {
            switch (char.GetUnicodeCategory(c))
            {
                case UnicodeCategory.NonSpacingMark:
                case UnicodeCategory.SpacingCombiningMark:
                case UnicodeCategory.EnclosingMark:
                case UnicodeCategory.DecimalDigitNumber:
                case UnicodeCategory.OtherNumber:
                case UnicodeCategory.Format:
                case UnicodeCategory.Control:
                    return false;
                default:
                    return true;
            }
        }

        private static bool IsLetter(UnicodeCategory category) =>
            category == UnicodeCategory.UppercaseLetter || category == UnicodeCategory.LowercaseLetter || category == UnicodeCategory.TitlecaseLetter
            || category == UnicodeCategory.ModifierLetter || category == UnicodeCategory.OtherLetter;

        /// The paragraph direction a painter uses for a text node.
        public static bool Resolve(string text, UiTextDir dir, bool uiRtl)
        {
            switch (dir)
            {
                case UiTextDir.Ltr: return false;
                case UiTextDir.Rtl: return true;
                case UiTextDir.Ui: return uiRtl;
                default:
                    var strong = FirstStrong(text);
                    return strong == 0 ? uiRtl : strong < 0;
            }
        }

        /// True when `text` has no strong character but mixes digits with other characters ("2008–2013", "1:23:45",
        /// "-10", "+0.25 s"): such runs reorder inside a right-to-left sentence unless wrapped left to right.
        private static bool IsNumericRun(string text)
        {
            var digit = false;
            var other = false;
            foreach (var c in text)
            {
                if (char.IsDigit(c)) digit = true;
                else if (!char.IsWhiteSpace(c) && !IsControl(c)) other = true;
            }
            return digit && other;
        }

        /// A value placed inside a sentence of the UI direction keeps its own order: in a right-to-left UI a left-to-right
        /// value (or a numeric run) becomes LRE value PDF RLM; in a left-to-right UI a right-to-left value becomes RLE
        /// value PDF LRM. Anything already in the UI direction comes back as the same instance.
        public static string Wrap(string value, bool uiRtl)
        {
            if (string.IsNullOrEmpty(value))
                return value;
            var strong = FirstStrong(value);
            if (uiRtl)
                return strong > 0 || strong == 0 && IsNumericRun(value) ? Lre + value + Pdf + Rlm : value;
            return strong < 0 ? Rle + value + Pdf + Lrm : value;
        }

        /// Characters a reader sees: the length without direction controls (layouts estimate widths from it).
        public static int VisibleLength(string text)
        {
            if (string.IsNullOrEmpty(text))
                return 0;
            var count = 0;
            foreach (var c in text)
                if (!IsControl(c))
                    count++;
            return count;
        }

        /// The first `visible` visible characters of `text`, keeping the direction controls among them and closing any
        /// embedding or isolate the cut left open, so a mark is never split from its PDF.
        public static string CutVisible(string text, int visible)
        {
            if (string.IsNullOrEmpty(text) || visible <= 0)
                return "";
            var embeddings = 0;
            var isolates = 0;
            var seen = 0;
            var i = 0;
            for (; i < text.Length; i++)
            {
                var c = text[i];
                if (IsControl(c))
                {
                    if (c == Lre || c == Rle || c == Lro || c == Rlo) embeddings++;
                    else if (c == Pdf && embeddings > 0) embeddings--;
                    else if (c == Lri || c == Rli || c == Fsi) isolates++;
                    else if (c == Pdi && isolates > 0) isolates--;
                    continue;
                }
                if (seen == visible)
                    break;
                seen++;
            }
            if (i >= text.Length)
                return text;
            if (embeddings == 0 && isolates == 0)
                return text.Substring(0, i);
            var sb = new StringBuilder(text, 0, i, i + embeddings + isolates);
            sb.Append(Pdi, isolates).Append(Pdf, embeddings);
            return sb.ToString();
        }

        /// The last `visible` visible characters of `text` (a caret-end tail), with the same care for controls: an
        /// embedding or isolate opened in the part cut away is reopened at the start, so the tail never holds a PDF
        /// without its opener.
        public static string TailVisible(string text, int visible)
        {
            var total = VisibleLength(text);
            if (total <= visible)
                return text ?? "";
            var skip = total - visible;
            var i = 0;
            StringBuilder open = null;   // openers still open where the tail starts, outermost first
            for (var seen = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (IsControl(c))
                {
                    if (c == Lre || c == Rle || c == Lro || c == Rlo || c == Lri || c == Rli || c == Fsi)
                        (open = open ?? new StringBuilder()).Append(c);
                    else if ((c == Pdf || c == Pdi) && open != null && open.Length > 0)
                        open.Length--;
                    continue;
                }
                if (seen == skip)
                    break;
                seen++;
            }
            var tail = text.Substring(i);
            return open == null || open.Length == 0 ? tail : open + tail;
        }

        /// `text` with every embedding or isolate it leaves open closed at the end (after a cut). The same instance
        /// when nothing is open.
        public static string CloseOpen(string text)
        {
            if (string.IsNullOrEmpty(text))
                return text;
            var embeddings = 0;
            var isolates = 0;
            foreach (var c in text)
            {
                if (c == Lre || c == Rle || c == Lro || c == Rlo) embeddings++;
                else if (c == Pdf && embeddings > 0) embeddings--;
                else if (c == Lri || c == Rli || c == Fsi) isolates++;
                else if (c == Pdi && isolates > 0) isolates--;
            }
            if (embeddings == 0 && isolates == 0)
                return text;
            return new StringBuilder(text, 0, text.Length, text.Length + embeddings + isolates).Append(Pdi, isolates).Append(Pdf, embeddings).ToString();
        }

        /// Text with every direction control removed (comparisons, logs).
        public static string Strip(string text)
        {
            if (string.IsNullOrEmpty(text))
                return text;
            var any = false;
            foreach (var c in text)
                if (IsControl(c)) { any = true; break; }
            if (!any)
                return text;
            var sb = new StringBuilder(text.Length);
            foreach (var c in text)
                if (!IsControl(c))
                    sb.Append(c);
            return sb.ToString();
        }
    }
}
