using System;
using System.Globalization;
using System.Threading;

namespace Ru7100.Core.Ui
{
    /// The UI's words. Every user-facing string is looked up by a stable dotted id with its English text written at
    /// the call, so English output never depends on a table and each file reads as before:
    ///   Tr.T("home.menu.search", "Search")
    ///   Tr.F("player.next", "Starting next: {0}", name)
    ///   Tr.P("cards.seasons", n, one: "{0} Season", other: "{0} Seasons")
    /// The id and the English text are always plain string literals, so tests/Ui/StringTableTests can list every id
    /// with its English text for translators (scripts/strings-extract.sh). A language pack (UiLanguages) supplies the
    /// other languages; a missing id falls back to English. Formatting arguments are bidi-wrapped (UiBidi.Wrap) only in a
    /// right-to-left UI, so English output is byte-identical to the inline text.
    ///
    /// The current language is process-wide (like Playback.Languages): it is swapped as one reference, and TvShell
    /// repaints when Version moves. Read strings at layout or key time; never keep a translated string in a static or a
    /// long-lived view-model field, because it would not follow a language change.
    public static class Tr
    {
        private static UiLanguagePack current;   // null: English, the inline text
        private static int version;

        /// The active pack, or null for English.
        public static UiLanguagePack Current => Volatile.Read(ref current);

        /// True when the UI language is written right to left (layouts are mirrored, see UiDirection).
        public static bool Rtl
        {
            get
            {
                var pack = Current;
                return pack != null && pack.Rtl;
            }
        }

        /// Code of the active language ("en" for English).
        public static string Code => Current?.Code ?? UiLanguages.EnglishCode;

        /// Moves whenever the language changes (the shell repaints on a change).
        public static int Version => Volatile.Read(ref version);

        /// Makes `pack` the UI language (null or English: the inline English). Returns false when it already was.
        public static bool Use(UiLanguagePack pack)
        {
            if (pack != null && (pack.IsEnglish || pack.Code == null))
                pack = null;
            if (ReferenceEquals(Current, pack))
                return false;
            Volatile.Write(ref current, pack);
            Interlocked.Increment(ref version);
            return true;
        }

        /// The text for `id` in the UI language; `english` when the language is English or lacks the id.
        public static string T(string id, string english)
        {
            var pack = Current;
            return pack == null ? english : pack.Get(id) ?? english;
        }

        /// T, then string.Format with the invariant culture. In a right-to-left UI each argument is bidi-wrapped, so a
        /// left-to-right title or a number keeps its order inside the sentence.
        public static string F(string id, string english, params object[] args)
        {
            var pack = Current;
            var template = pack?.Get(id);
            return template != null ? TryFormat(template, args, pack.Rtl) ?? Format(english, args, pack.Rtl) : Format(english, args, pack != null && pack.Rtl);
        }

        /// Plural: `{0}` is n. English picks `one` for 1 and `other` otherwise (`two` for 2 when given); a pack may
        /// give "id.one" and "id.two" beside "id" (other). Further arguments are {1}, {2}...
        public static string P(string id, long n, string one, string other, string two = null, params object[] args)
        {
            var pack = Current;
            string template = null;
            if (pack != null)
            {
                if (n == 1)
                    template = pack.Get(id + ".one");
                else if (n == 2)
                    template = pack.Get(id + ".two");
                template = template ?? pack.Get(id);
            }
            var english = n == 1 ? one : n == 2 && two != null ? two : other;
            var all = new object[1 + (args?.Length ?? 0)];
            all[0] = n;
            if (args != null)
                Array.Copy(args, 0, all, 1, args.Length);
            var rtl = pack != null && pack.Rtl;
            return template != null ? TryFormat(template, all, rtl) ?? Format(english, all, rtl) : Format(english, all, rtl);
        }

        /// A string declared now and read later (option tables, row titles kept as data): Text looks it up when read.
        public static TrRef Ref(string id, string english) => new TrRef(id, english);

        /// A string whose id is data (e.g. a cached recommendation row's TitleKey): the pack's text for `id` formatted
        /// with `args`, or `fallback` unchanged (already English) when the pack lacks it or the UI is English.
        public static string Keyed(string id, string fallback, params object[] args)
        {
            var pack = Current;
            var template = pack == null || string.IsNullOrEmpty(id) ? null : pack.Get(id);
            return template == null ? fallback : TryFormat(template, args, pack.Rtl) ?? fallback;
        }

        /// Text that arrived as data with a key (discovery rows and reasons, kept in English for the agent API): the pack's
        /// text for `id` with `args`, else `fallback`. Each arg is plain text, or "tr:<id>|<English>" (a nested phrase),
        /// "genre:<Name>" (a catalog genre) or "genres:<A>|<B>" (genres joined by " & "), named in the UI language.
        public static string Data(string id, string fallback, string[] args)
        {
            var pack = Current;
            var template = pack == null || string.IsNullOrEmpty(id) ? null : pack.Get(id);
            if (template == null)
                return fallback;
            var resolved = new object[args?.Length ?? 0];
            for (var i = 0; i < resolved.Length; i++)
                resolved[i] = DataArg(args[i]);
            return TryFormat(template, resolved, pack.Rtl) ?? fallback;
        }

        /// One Data argument in the UI language (see Data); English for English.
        public static string DataArg(string arg)
        {
            if (arg == null)
                return "";
            if (arg.StartsWith("tr:", StringComparison.Ordinal))
            {
                var bar = arg.IndexOf('|');
                return bar < 0 ? arg.Substring(3) : T(arg.Substring(3, bar - 3), arg.Substring(bar + 1));
            }
            if (arg.StartsWith("genre:", StringComparison.Ordinal))
                return BrowseViewModel.GenreLabel(arg.Substring(6));
            if (arg.StartsWith("day:", StringComparison.Ordinal) && int.TryParse(arg.Substring(4), NumberStyles.None, CultureInfo.InvariantCulture, out var day) && day >= 0 && day < 7)
                return Day((DayOfWeek)day);
            if (TryMonthDay(arg, out var month, out var date))
                return F("common.month-day", "{0} {1}", Month(month), date);
            if (arg.StartsWith("genres:", StringComparison.Ordinal))
            {
                var names = arg.Substring(7).Split('|');
                for (var i = 0; i < names.Length; i++)
                    names[i] = BrowseViewModel.GenreLabel(names[i]);
                return string.Join(T("common.and-joiner", " & "), names);
            }
            return arg;
        }

        /// The English text of a Data argument (what the agent API's English title says).
        public static string DataArgEnglish(string arg)
        {
            if (arg == null)
                return "";
            if (arg.StartsWith("tr:", StringComparison.Ordinal))
            {
                var bar = arg.IndexOf('|');
                return bar < 0 ? arg.Substring(3) : arg.Substring(bar + 1);
            }
            if (arg.StartsWith("genre:", StringComparison.Ordinal))
                return arg.Substring(6);
            if (arg.StartsWith("day:", StringComparison.Ordinal) && int.TryParse(arg.Substring(4), NumberStyles.None, CultureInfo.InvariantCulture, out var day) && day >= 0 && day < 7)
                return CultureInfo.InvariantCulture.DateTimeFormat.GetAbbreviatedDayName((DayOfWeek)day);
            if (TryMonthDay(arg, out var month, out var date))
                return CultureInfo.InvariantCulture.DateTimeFormat.GetAbbreviatedMonthName(month) + " " + date.ToString(CultureInfo.InvariantCulture);
            if (arg.StartsWith("genres:", StringComparison.Ordinal))
                return arg.Substring(7).Replace("|", " & ");
            return arg;
        }

        private static bool TryMonthDay(string arg, out int month, out int day)
        {
            month = day = 0;
            if (!arg.StartsWith("monthday:", StringComparison.Ordinal))
                return false;
            var parts = arg.Substring(9).Split('-');
            return parts.Length == 2 && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out month)
                && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out day) && month >= 1 && month <= 12;
        }

        /// Short day name ("Thu" in English).
        public static string Day(DayOfWeek day)
        {
            var names = Current?.DaysShort;
            return names != null && names.Length == 7 && !string.IsNullOrEmpty(names[(int)day])
                ? names[(int)day]
                : CultureInfo.InvariantCulture.DateTimeFormat.GetAbbreviatedDayName(day);
        }

        /// Short month name for 1..12 ("Mar" in English).
        public static string Month(int month)
        {
            var names = Current?.MonthsShort;
            return names != null && names.Length == 12 && month >= 1 && month <= 12 && !string.IsNullOrEmpty(names[month - 1])
                ? names[month - 1]
                : CultureInfo.InvariantCulture.DateTimeFormat.GetAbbreviatedMonthName(month);
        }

        /// A calendar date in the pack's DateFormat ({d}, {dd}, {MMM}, {M}, {MM}, {yyyy}); English "4 Mar 2026".
        public static string Date(DateTimeOffset date)
        {
            var format = Current?.DateFormat;
            if (string.IsNullOrEmpty(format))
                return date.ToString("d MMM yyyy", CultureInfo.InvariantCulture);
            var text = format
                .Replace("{dd}", date.Day.ToString("00", CultureInfo.InvariantCulture))
                .Replace("{d}", date.Day.ToString(CultureInfo.InvariantCulture))
                .Replace("{MMM}", Month(date.Month))
                .Replace("{MM}", date.Month.ToString("00", CultureInfo.InvariantCulture))
                .Replace("{M}", date.Month.ToString(CultureInfo.InvariantCulture))
                .Replace("{yyyy}", date.Year.ToString(CultureInfo.InvariantCulture));
            return Rtl ? UiBidi.Wrap(text, true) : text;
        }

        /// Format, or null when a pack's text does not fit the arguments (a stray "{2}", unbalanced braces): the caller
        /// then shows the English text. A pack is data from outside the build and must never break a frame.
        internal static string TryFormat(string template, object[] args, bool rtl)
        {
            try { return Format(template, args, rtl); }
            catch (FormatException) { return null; }
        }

        internal static string Format(string template, object[] args, bool rtl)
        {
            if (args == null || args.Length == 0)
                return template;
            if (!rtl)
                return string.Format(CultureInfo.InvariantCulture, template, args);
            var wrapped = new object[args.Length];
            for (var i = 0; i < args.Length; i++)
                wrapped[i] = UiBidi.Wrap(Convert.ToString(args[i], CultureInfo.InvariantCulture), true);
            return string.Format(CultureInfo.InvariantCulture, template, wrapped);
        }
    }

    /// A declared string (Tr.Ref): the id and English text, translated when read.
    public struct TrRef : IEquatable<TrRef>
    {
        public TrRef(string id, string english)
        {
            Id = id;
            English = english;
        }

        public string Id { get; }
        public string English { get; }
        public string Text => Tr.T(Id, English);

        /// Text formatted like Tr.F.
        public string Format(params object[] args)
        {
            var pack = Tr.Current;
            var template = pack?.Get(Id);
            return template != null ? Tr.TryFormat(template, args, pack.Rtl) ?? Tr.Format(English, args, pack.Rtl) : Tr.Format(English, args, pack != null && pack.Rtl);
        }

        /// The English text formatted with the invariant culture (for logs, the agent API and persisted data).
        public string EnglishFormat(params object[] args) => Tr.Format(English, args, false);

        public override string ToString() => Text;
        public bool Equals(TrRef other) => Id == other.Id && English == other.English;
        public override bool Equals(object obj) => obj is TrRef other && Equals(other);
        public override int GetHashCode() => (Id ?? "").GetHashCode();
    }
}
