using System;
using System.Collections.Generic;
using System.Text;

namespace Ru7100.Core.Playback
{
    /// Hebrew and Arabic subtitle files written for left-to-right players. Most Hebrew subtitles on OpenSubtitles
    /// (17 of 18 sampled through the Stremio add-on in 2026-11) store each line as it should look in a left-to-right
    /// paragraph: the sentence's final punctuation first (".שמי הוא וולטר", "?למה ציפית") and a dialogue dash last
    /// (".תודה-"). The subtitle layer lays Hebrew lines out right-to-left, so those files showed their full stops and
    /// question marks at the start of every line. Such a file is recognised as a whole and its lines are turned into
    /// normal (logical) order; a file already in logical order is never touched.
    public static class SubtitleRtl
    {
        /// Sentence punctuation that ends a line in logical order and starts one in a left-to-right-player file.
        private const string Punctuation = ".?!,:;";
        private static readonly char[] PunctuationChars = Punctuation.ToCharArray();
        /// Lines of evidence needed before a file is rewritten.
        public const int MinLegacyLines = 8;

        public static bool IsRtlLetter(char c) =>
            c >= '\u0590' && c <= '\u08FF' || c >= '\uFB1D' && c <= '\uFDFF' || c >= '\uFE70' && c <= '\uFEFC';

        /// True when the line's first letter is Hebrew or Arabic (the line reads right-to-left).
        public static bool StartsRtl(string line)
        {
            if (string.IsNullOrEmpty(line))
                return false;
            foreach (var c in line)
            {
                if (IsRtlLetter(c))
                    return true;
                if (char.IsLetter(c))
                    return false;
            }
            return false;
        }

        /// A file written for left-to-right players: right-to-left lines that start with sentence punctuation clearly
        /// outnumber those that end with it. Correct Hebrew or Arabic never starts a line with ".", "?", "!", ",", ":" or
        /// ";", and logical-order files end most lines with one, so the two kinds of file are far apart. A line starting
        /// with ".." (a continuation "...") is not counted either way: logical files use it too.
        public static bool IsLeftToRightFile(IEnumerable<string> lines)
        {
            int start = 0, end = 0;
            foreach (var raw in lines)
            {
                var line = raw?.Trim();
                if (line == null || line.Length < 2 || !StartsRtl(line))
                    continue;
                if (Punctuation.IndexOf(line[0]) >= 0 && line[1] != '.')
                    start++;
                if (Punctuation.IndexOf(line[line.Length - 1]) >= 0 && line[line.Length - 2] != '.')
                    end++;
            }
            return start >= MinLegacyLines && start > 4 * end;
        }

        /// One left-to-right-player line in logical order: the punctuation, dashes, quotes and spaces before its first
        /// letter or digit go to its end and those after its last go to its start, each run reversed with brackets
        /// mirrored, so the line looks laid out right-to-left exactly as its author saw it laid out left-to-right.
        /// Lines that do not start with a Hebrew/Arabic letter are left alone, and so is a line its author already wrote
        /// in logical order: nothing like ".?!,:;" before its first letter and a sentence mark (not "...") after its last.
        public static string ToLogical(string line)
        {
            if (!StartsRtl(line))
                return line;
            var a = 0;
            while (a < line.Length && !char.IsLetterOrDigit(line[a]))
                a++;
            var z = line.Length;
            while (z > a && !char.IsLetterOrDigit(line[z - 1]))
                z--;
            if (a == 0 && z == line.Length)
                return line;
            var lead = line.Substring(0, a);
            var trail = line.Substring(z);
            if (lead.IndexOfAny(PunctuationChars) < 0 && trail.IndexOfAny(PunctuationChars) >= 0 && trail.IndexOf("..", StringComparison.Ordinal) < 0)
                return line;
            return Mirror(line.Substring(z)) + line.Substring(a, z - a) + Mirror(line.Substring(0, a));
        }

        /// Rewrites the cues of a left-to-right-player file in place; returns whether it was one.
        public static bool NormalizeLegacyPunctuation(IList<SubtitleCue> cues)
        {
            if (cues == null || cues.Count == 0 || !IsLeftToRightFile(Lines(cues)))
                return false;
            foreach (var cue in cues)
            {
                var lines = cue.Text.Split('\n');
                for (var i = 0; i < lines.Length; i++)
                    lines[i] = ToLogical(lines[i]);
                cue.Text = string.Join("\n", lines);
            }
            return true;
        }

        private static IEnumerable<string> Lines(IList<SubtitleCue> cues)
        {
            foreach (var cue in cues)
                foreach (var line in (cue.Text ?? "").Split('\n'))
                    yield return line;
        }

        private static string Mirror(string run)
        {
            if (run.Length == 0)
                return run;
            var b = new StringBuilder(run.Length);
            for (var i = run.Length - 1; i >= 0; i--)
            {
                var c = run[i];
                switch (c)
                {
                    case '(': c = ')'; break;
                    case ')': c = '('; break;
                    case '[': c = ']'; break;
                    case ']': c = '['; break;
                    case '{': c = '}'; break;
                    case '}': c = '{'; break;
                    case '<': c = '>'; break;
                    case '>': c = '<'; break;
                    case '«': c = '»'; break;
                    case '»': c = '«'; break;
                }
                b.Append(c);
            }
            return b.ToString();
        }
    }
}
