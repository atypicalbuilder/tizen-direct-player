using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Newtonsoft.Json;
using Ru7100.Core.Playback;

namespace Ru7100.Core.Ui
{
    /// One UI language: its strings by Tr id ("id.one" / "id.two" for plural forms), date names and keyboard scripts.
    /// Packs are JSON files in core/Ui/Strings, embedded as "ui-strings.<code>.json"; English needs none (its text is
    /// inline at every call).
    public sealed class UiLanguagePack
    {
        /// Language code, e.g. "en", "fr" (a BCP 47 primary tag).
        [JsonProperty("code")] public string Code { get; set; }
        /// The language's name in its own script, shown on the Settings language row.
        [JsonProperty("nativeName")] public string NativeName { get; set; }
        /// Written right to left: the whole layout is mirrored (UiDirection).
        [JsonProperty("rtl")] public bool Rtl { get; set; }
        /// Other tags the system locale may report for this language (legacy codes, three-letter codes).
        [JsonProperty("aliases")] public string[] Aliases { get; set; }
        [JsonProperty("strings")] public Dictionary<string, string> Strings { get; set; }
        /// Sunday first, 7 names.
        [JsonProperty("daysShort")] public string[] DaysShort { get; set; }
        /// January first, 12 names.
        [JsonProperty("monthsShort")] public string[] MonthsShort { get; set; }
        /// Tokens {d} {dd} {M} {MM} {MMM} {yyyy}; null: English "{d} {MMM} {yyyy}".
        [JsonProperty("dateFormat")] public string DateFormat { get; set; }
        /// On-screen keyboard letter grids this language adds to search (any UI language can switch to them).
        [JsonProperty("keyboards")] public List<KeyboardScript> Keyboards { get; set; }

        [JsonIgnore] public bool IsEnglish => string.Equals(Code, UiLanguages.EnglishCode, StringComparison.OrdinalIgnoreCase);

        public string Get(string id) =>
            id != null && Strings != null && Strings.TryGetValue(id, out var text) && text != null ? text : null;

        /// Parses a pack (Newtonsoft 12). Throws on malformed JSON or a pack without a code.
        public static UiLanguagePack Parse(string json)
        {
            var pack = JsonConvert.DeserializeObject<UiLanguagePack>(json);
            if (pack == null || string.IsNullOrWhiteSpace(pack.Code))
                throw new FormatException("A UI language pack needs a code.");
            pack.Code = pack.Code.Trim();
            pack.Strings = pack.Strings ?? new Dictionary<string, string>();
            pack.Keyboards = pack.Keyboards ?? new List<KeyboardScript>();
            foreach (var keyboard in pack.Keyboards)
                keyboard.Rows = keyboard.Rows ?? Array.Empty<string>();
            return pack;
        }
    }

    /// A keyboard letter grid: each row is a string of single-character keys, written in reading order (a right-to-left
    /// script's first key is drawn at the right). NativeName labels the key that switches to it.
    public sealed class KeyboardScript
    {
        [JsonProperty("id")] public string Id { get; set; }
        [JsonProperty("nativeName")] public string NativeName { get; set; }
        [JsonProperty("rtl")] public bool Rtl { get; set; }
        [JsonProperty("rows")] public string[] Rows { get; set; }
    }

    /// The UI languages this build offers: English plus every embedded pack (and packs tests register). Packs are parsed
    /// once, off the UI thread, when settings load (EnsureLoaded); a build without packs offers English only.
    public static class UiLanguages
    {
        public const string EnglishCode = "en";
        public const string ResourcePrefix = "ui-strings.";

        public static readonly UiLanguagePack English = new UiLanguagePack
        {
            Code = EnglishCode, NativeName = "English", Strings = new Dictionary<string, string>(), Keyboards = new List<KeyboardScript>()
        };

        private static readonly object Gate = new object();
        private static List<UiLanguagePack> embedded;
        private static readonly List<UiLanguagePack> Registered = new List<UiLanguagePack>();
        private static IReadOnlyList<UiLanguagePack> all;
        private static string systemLocale;
        private static bool choiceMade;

        /// Problems met while loading embedded packs (a malformed file is skipped, never fatal).
        public static IReadOnlyList<string> LoadErrors { get; private set; } = Array.Empty<string>();

        /// English first, then the other packs by code.
        public static IReadOnlyList<UiLanguagePack> All
        {
            get
            {
                EnsureLoaded();
                lock (Gate)
                {
                    if (all == null)
                    {
                        var list = new List<UiLanguagePack> { English };
                        foreach (var pack in embedded.Concat(Registered))
                        {
                            if (pack.IsEnglish)
                                continue;
                            list.RemoveAll(p => string.Equals(p.Code, pack.Code, StringComparison.OrdinalIgnoreCase));
                            list.Add(pack);
                        }
                        all = list.Take(1).Concat(list.Skip(1).OrderBy(p => p.Code, StringComparer.Ordinal)).ToList();
                    }
                    return all;
                }
            }
        }

        /// More than English is available (the Settings language row and the keyboard script key show only then).
        public static bool HasChoice => All.Count > 1;

        /// Parses the embedded packs once. Safe to call from any thread; cheap after the first call.
        public static void EnsureLoaded()
        {
            if (embedded != null)
                return;
            var loaded = new List<UiLanguagePack>();
            var errors = new List<string>();
            var assembly = typeof(UiLanguages).GetTypeInfo().Assembly;
            foreach (var name in assembly.GetManifestResourceNames())
            {
                if (!name.StartsWith(ResourcePrefix, StringComparison.Ordinal) || !name.EndsWith(".json", StringComparison.Ordinal))
                    continue;
                try
                {
                    using (var stream = assembly.GetManifestResourceStream(name))
                    using (var reader = new StreamReader(stream, Encoding.UTF8))
                        loaded.Add(UiLanguagePack.Parse(reader.ReadToEnd()));
                }
                catch (Exception error)
                {
                    errors.Add(name + ": " + error.Message);
                }
            }
            lock (Gate)
            {
                if (embedded != null)
                    return;
                embedded = loaded;
                LoadErrors = errors;
                all = null;
            }
        }

        /// The pack for a code or locale tag ("fr", "fr-CA", "fr_FR", an alias), or null.
        public static UiLanguagePack Find(string codeOrTag)
        {
            if (string.IsNullOrWhiteSpace(codeOrTag))
                return null;
            var tag = codeOrTag.Trim().Replace('_', '-');
            var primary = tag.Split('-')[0];
            var packs = All;
            foreach (var candidate in new[] { tag, primary })
                foreach (var pack in packs)
                    if (Matches(pack, candidate))
                        return pack;
            // Two- and three-letter forms of the same language ("fr" / "fre" / "fra") through the playback language table.
            var normalized = Languages.Normalize(primary);
            if (!string.IsNullOrEmpty(normalized))
                foreach (var pack in packs)
                    if (Languages.Normalize(pack.Code) == normalized || (pack.Aliases ?? Array.Empty<string>()).Any(a => Languages.Normalize(a) == normalized))
                        return pack;
            return null;
        }

        private static bool Matches(UiLanguagePack pack, string code) =>
            string.Equals(pack.Code, code, StringComparison.OrdinalIgnoreCase)
            || (pack.Aliases ?? Array.Empty<string>()).Any(a => string.Equals(a, code, StringComparison.OrdinalIgnoreCase));

        /// The system locale tag the platform reports (UiServices.SystemLocale). Until the viewer has chosen a language
        /// in Settings, the UI follows it: the pack matching it, else English. Either order of this and the settings load
        /// ends in the same language.
        public static string SystemLocale
        {
            get => systemLocale;
            set
            {
                var pack = Find(value) ?? English;   // outside the lock: Find reads All, which takes it
                lock (Gate)
                {
                    systemLocale = value;
                    if (!choiceMade)
                        Tr.Use(pack);
                }
            }
        }

        /// The viewer's saved choice, applied when settings load. Null or empty: no choice yet (the system locale rules).
        public static void ApplySaved(string code)
        {
            if (string.IsNullOrEmpty(code))
                return;
            var pack = Find(code) ?? English;
            lock (Gate)
            {
                choiceMade = true;
                Tr.Use(pack);
            }
        }

        /// The viewer picked a language in Settings.
        public static void Choose(UiLanguagePack pack)
        {
            lock (Gate)
            {
                choiceMade = true;
                Tr.Use(pack ?? English);
            }
        }

        /// Adds a pack (tests). Disposing removes it and restores English with no choice made.
        public static IDisposable Register(UiLanguagePack pack)
        {
            if (pack == null)
                throw new ArgumentNullException(nameof(pack));
            lock (Gate)
            {
                Registered.Add(pack);
                all = null;
            }
            return new Registration(pack);
        }

        private sealed class Registration : IDisposable
        {
            private UiLanguagePack pack;

            public Registration(UiLanguagePack pack) => this.pack = pack;

            public void Dispose()
            {
                if (pack == null)
                    return;
                lock (Gate)
                {
                    Registered.Remove(pack);
                    all = null;
                    choiceMade = false;
                    systemLocale = null;
                    Tr.Use(null);
                }
                pack = null;
            }
        }
    }
}
