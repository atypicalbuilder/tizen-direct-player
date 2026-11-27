using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Ru7100.Core.Ui;

namespace Ru7100.Tests.Ui.Direction
{
    /// Reads every Tr.T / Tr.F / Tr.P / Tr.Ref call in core/ and lists its id with the English text: the table a
    /// translator fills in (scripts/strings-extract.sh), and the source of the test-only pseudo right-to-left pack.
    internal static class StringTable
    {
        internal sealed class Entry
        {
            public string Id;
            public string English;
            public string Method;
            public string Where;
            /// Arguments after the text (F and Ref: format args; P: n plus the extra args). -1 when unknown (Ref).
            public int Args;
        }

        internal sealed class Call
        {
            public string Method;
            public string Where;
            public List<string> Arguments;   // raw argument source, top-level commas split
        }

        private static readonly Regex CallStart = new Regex(@"(?<![\w.])Tr\.(T|F|P|Ref)\(", RegexOptions.Compiled);
        private static readonly Regex Literal = new Regex(@"^""(?:[^""\\\r\n]|\\.)*""$", RegexOptions.Compiled);
        private static readonly Regex IdShape = new Regex(@"^[a-z0-9]+(?:\.[a-z0-9-]+)+$", RegexOptions.Compiled);

        private static List<Call> calls;

        public static IReadOnlyList<Call> Calls
        {
            get
            {
                if (calls != null)
                    return calls;
                var list = new List<Call>();
                var core = Path.Combine(RepoPaths.Root, "core");
                foreach (var file in Directory.EnumerateFiles(core, "*.cs", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal))
                {
                    var rel = file.Substring(RepoPaths.Root.Length + 1).Replace('\\', '/');
                    if (rel.Contains("/obj/") || rel.Contains("/bin/") || rel.EndsWith("core/Ui/Strings/Tr.cs", StringComparison.Ordinal))
                        continue;
                    var source = File.ReadAllText(file);
                    foreach (Match m in CallStart.Matches(source))
                    {
                        var line = source.Take(m.Index).Count(c => c == '\n') + 1;
                        list.Add(new Call { Method = m.Groups[1].Value, Where = rel + ":" + line, Arguments = SplitArguments(source, m.Index + m.Length) });
                    }
                }
                return calls = list;
            }
        }

        /// Problems with the calls themselves: ids and English must be plain literals, ids dotted lowercase.
        public static List<string> Problems()
        {
            var problems = new List<string>();
            foreach (var call in Calls)
            {
                var a = call.Arguments;
                if (a == null || a.Count < 2)
                {
                    problems.Add(call.Where + ": unreadable Tr." + call.Method + " call");
                    continue;
                }
                if (!Literal.IsMatch(a[0]))
                    problems.Add(call.Where + ": the id must be a string literal: " + a[0]);
                else if (!IdShape.IsMatch(Unescape(a[0])))
                    problems.Add(call.Where + ": ids are dotted lowercase words: " + a[0]);
                if (call.Method == "P")
                {
                    foreach (var name in new[] { "one", "other" })
                        if (Named(a, name) == null || !Literal.IsMatch(Named(a, name)))
                            problems.Add(call.Where + ": Tr.P needs literal " + name + ": text");
                    var two = Named(a, "two");
                    if (two != null && two != "null" && !Literal.IsMatch(two))
                        problems.Add(call.Where + ": Tr.P two: must be a literal or null");
                }
                else if (!Literal.IsMatch(a[1]))
                    problems.Add(call.Where + ": the English text must be a string literal: " + a[1]);
            }
            return problems;
        }

        public static List<Entry> Entries()
        {
            var entries = new List<Entry>();
            foreach (var call in Calls)
            {
                var a = call.Arguments;
                if (a == null || a.Count < 2 || !Literal.IsMatch(a[0]))
                    continue;
                var id = Unescape(a[0]);
                if (call.Method == "P")
                {
                    var positional = a.Where(x => !Regex.IsMatch(x, @"^\s*(one|other|two)\s*:")).ToList();
                    var extra = Math.Max(0, positional.Count - 2) + 1;   // id, n, then extra args; {0} is n
                    void Add(string suffix, string literal)
                    {
                        if (literal != null && Literal.IsMatch(literal))
                            entries.Add(new Entry { Id = id + suffix, English = Unescape(literal), Method = "P", Where = call.Where, Args = extra });
                    }
                    Add(".one", Named(a, "one"));
                    Add("", Named(a, "other"));
                    var two = Named(a, "two");
                    if (two != null && two != "null")
                        Add(".two", two);
                    continue;
                }
                if (!Literal.IsMatch(a[1]))
                    continue;
                entries.Add(new Entry
                {
                    Id = id, English = Unescape(a[1]), Method = call.Method, Where = call.Where,
                    Args = call.Method == "Ref" ? -1 : a.Count - 2
                });
            }
            return entries;
        }

        /// One English text per id (the first seen), sorted by id, plus the ids looked up by data: the names of the
        /// languages the app knows ("language.<code>", UiFormat.LanguageName). Genres beyond Browse's list may also be
        /// named in a pack as "genre.<lowercase id with dashes>".
        public static SortedDictionary<string, string> Table()
        {
            var table = new SortedDictionary<string, string>(Entries().GroupBy(e => e.Id).ToDictionary(g => g.Key, g => g.First().English), StringComparer.Ordinal);
            foreach (var code in Ru7100.Core.Playback.Languages.Codes)
                table["language." + code] = Ru7100.Core.Playback.Languages.Name(code);
            return table;
        }

        /// Highest {n} index used in a format string, plus one (0 when none).
        public static int PlaceholderCount(string text)
        {
            var max = -1;
            foreach (Match m in Regex.Matches(text ?? "", @"(?<!\{)\{(\d+)(?:[,:][^}]*)?\}"))
                max = Math.Max(max, int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
            return max + 1;
        }

        /// A test-only right-to-left pack: every string is its English text between RLM marks, so frames take the
        /// right-to-left paths while tests can still find the words. Code "xr" (a private-use tag).
        public static UiLanguagePack PseudoRtl(bool keyboard = true)
        {
            var strings = Table().ToDictionary(kv => kv.Key, kv => UiBidi.Rlm + kv.Value + UiBidi.Rlm);
            return new UiLanguagePack
            {
                Code = "xr", NativeName = UiBidi.Rlm + "Pseudo" + UiBidi.Rlm, Rtl = true, Strings = strings,
                DaysShort = new[] { "D0", "D1", "D2", "D3", "D4", "D5", "D6" },
                MonthsShort = Enumerable.Range(1, 12).Select(i => "M" + i).ToArray(),
                DateFormat = "{yyyy}/{MM}/{dd}",
                Keyboards = !keyboard ? new List<KeyboardScript>() : new List<KeyboardScript>
                {
                    // A right-to-left letter grid: rows are in reading order, so "7" is drawn at the right.
                    new KeyboardScript { Id = "xr", NativeName = UiBidi.Rlm + "Xr" + UiBidi.Rlm, Rtl = true, Rows = new[] { "7654321", "*+=%$#@" } }
                }
            };
        }

        /// The JSON template for a new language pack.
        public static string TemplateJson()
        {
            var table = Table();
            var sb = new StringBuilder();
            sb.Append("{\n  \"code\": \"\",\n  \"nativeName\": \"\",\n  \"rtl\": false,\n  \"aliases\": [],\n");
            sb.Append("  \"daysShort\": [\"Sun\", \"Mon\", \"Tue\", \"Wed\", \"Thu\", \"Fri\", \"Sat\"],\n");
            sb.Append("  \"monthsShort\": [\"Jan\", \"Feb\", \"Mar\", \"Apr\", \"May\", \"Jun\", \"Jul\", \"Aug\", \"Sep\", \"Oct\", \"Nov\", \"Dec\"],\n");
            sb.Append("  \"dateFormat\": \"{d} {MMM} {yyyy}\",\n  \"keyboards\": [],\n  \"strings\": {\n");
            var i = 0;
            foreach (var kv in table)
                sb.Append("    ").Append(Newtonsoft.Json.JsonConvert.ToString(kv.Key)).Append(": ").Append(Newtonsoft.Json.JsonConvert.ToString(kv.Value))
                  .Append(++i < table.Count ? ",\n" : "\n");
            sb.Append("  }\n}\n");
            return sb.ToString();
        }

        private static string Named(List<string> args, string name)
        {
            foreach (var a in args)
            {
                var m = Regex.Match(a, @"^\s*" + name + @"\s*:\s*(.*)$", RegexOptions.Singleline);
                if (m.Success)
                    return m.Groups[1].Value.Trim();
            }
            return null;   // Tr.P always names one:, other: (and two:)
        }

        /// Splits the arguments of a call whose "(" ends right before `start`, at top-level commas.
        private static List<string> SplitArguments(string s, int start)
        {
            var args = new List<string>();
            var depth = 0;
            var sb = new StringBuilder();
            for (var i = start; i < s.Length; i++)
            {
                var c = s[i];
                if (c == '"' || c == '\'')
                {
                    var verbatim = c == '"' && i > 0 && s[i - 1] == '@';
                    sb.Append(c);
                    for (i++; i < s.Length; i++)
                    {
                        sb.Append(s[i]);
                        if (!verbatim && s[i] == '\\') { i++; if (i < s.Length) sb.Append(s[i]); continue; }
                        if (s[i] == c) break;
                    }
                    continue;
                }
                if (c == '(' || c == '[' || c == '{') depth++;
                if (c == ')' || c == ']' || c == '}')
                {
                    if (depth == 0)
                    {
                        args.Add(sb.ToString().Trim());
                        return args;
                    }
                    depth--;
                }
                if (c == ',' && depth == 0)
                {
                    args.Add(sb.ToString().Trim());
                    sb.Clear();
                    continue;
                }
                sb.Append(c);
            }
            return null;
        }

        private static string Unescape(string literal)
        {
            var body = literal.Substring(1, literal.Length - 2);
            var sb = new StringBuilder(body.Length);
            for (var i = 0; i < body.Length; i++)
            {
                var c = body[i];
                if (c != '\\' || i + 1 >= body.Length)
                {
                    sb.Append(c);
                    continue;
                }
                var e = body[++i];
                switch (e)
                {
                    case 'n': sb.Append('\n'); break;
                    case 't': sb.Append('\t'); break;
                    case 'r': sb.Append('\r'); break;
                    case '0': sb.Append('\0'); break;
                    case 'u':
                        sb.Append((char)int.Parse(body.Substring(i + 1, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                        i += 4;
                        break;
                    default: sb.Append(e); break;
                }
            }
            return sb.ToString();
        }
    }
}
