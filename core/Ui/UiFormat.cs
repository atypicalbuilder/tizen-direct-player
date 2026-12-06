using System;
using Ru7100.Core.Playback;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Ru7100.Core.Ui
{
    public static class UiFormat
    {
        public static string Clock(long ms)
        {
            if (ms < 0)
                ms = 0;
            var t = TimeSpan.FromMilliseconds(ms);
            return t.TotalHours >= 1
                ? string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}:{2:00}", (int)t.TotalHours, t.Minutes, t.Seconds)
                : string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}", t.Minutes, t.Seconds);
        }

        public static string Episode(int season, int episode) =>
            string.Format(CultureInfo.InvariantCulture, "S{0}E{1}", season, episode);

        public static string Episode(VideoInfo video) => video == null ? "" : Episode(video.Season, video.Episode);

        public static string Size(long? bytes)
        {
            if (bytes == null || bytes <= 0)
                return null;
            return bytes >= 1_000_000_000
                ? (bytes.Value / 1e9).ToString("0.0", CultureInfo.InvariantCulture) + " GB"
                : (bytes.Value / 1e6).ToString("0", CultureInfo.InvariantCulture) + " MB";
        }

        public static string Offset(int ms) =>
            (ms / 1000.0).ToString("+0.00;-0.00;0.00", CultureInfo.InvariantCulture) + " s";

        /// True when the text's first strong character is Hebrew/Arabic, i.e. the paragraph reads right-to-left.
        public static bool IsRtl(string text) => UiBidi.FirstStrong(text) < 0;

        /// Out: no date, a date that has passed, or found out early by the source add-ons (Playback.EarlyReleases).
        public static bool IsReleased(VideoInfo video, DateTimeOffset now) => Ru7100.Core.Playback.EarlyReleases.IsReleased(video, now);

        /// Parity F11, without the stream-based check for ambiguous animation.
        public static bool IsAnime(MetaDetail meta)
        {
            if (meta == null)
                return false;
            var genres = meta.Genres;
            if (genres == null || genres.Count == 0)
                return false;
            var animation = false;
            for (var i = 0; i < genres.Count; i++)
            {
                var g = genres[i];
                if (string.Equals(g, "Anime", StringComparison.OrdinalIgnoreCase))
                    return true;
                if (!animation && string.Equals(g, "Animation", StringComparison.OrdinalIgnoreCase))
                    animation = true;
            }
            return animation && (meta.Country ?? "").IndexOf("Japan", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static string LanguageTier(int tier, bool anime)
        {
            if (anime)
            {
                switch (tier)
                {
                    case 5: return Tr.T("tier.anime.5", "JP audio · EN subs");
                    case 4: return Tr.T("tier.anime.4", "JP/multi · EN subs");
                    case 3: return Tr.T("tier.anime.3", "Multi audio · multi subs");
                    case 2: return Tr.T("tier.anime.2", "JP audio or EN subs");
                    case 1: return Tr.T("tier.anime.1", "Multi");
                    case -1: return Tr.T("tier.anime.dub", "English dub");
                    default: return null;
                }
            }
            switch (tier)
            {
                case 7: return Tr.F("tier.7", "EN audio · {0} subs", Languages.Short(Languages.Subtitles));
                case 6: return Tr.T("tier.6", "EN audio · EN subs");
                case 5: return Tr.T("tier.5", "EN audio · multi subs");
                case 4: return Tr.T("tier.4", "EN audio");
                case 3: return Tr.F("tier.3", "Multi audio · {0} subs", Languages.Short(Languages.Subtitles));
                case 2: return Tr.T("tier.2", "Multi audio · EN subs");
                case 1: return Tr.T("tier.1", "Multi audio");
                case -1: return Tr.T("tier.foreign", "Foreign audio");
                default: return null;
            }
        }

        /// The language's name in the UI language ("Spanish"): a pack may name it ("language.spa"), else the English
        /// name, else the code as given.
        public static string LanguageName(string code)
        {
            var normalized = PlayerSettings.Normalize(code);
            if (normalized.Length == 0)
                return Tr.T("language.unknown", "Unknown");
            var english = Languages.Name(normalized);
            return english == normalized ? code : Tr.Keyed("language." + normalized, english);
        }

        /// English names of languages (logs, the agent API, persisted data): never translated.
        public static string LanguageNameEnglish(string code)
        {
            var normalized = PlayerSettings.Normalize(code);
            return normalized.Length == 0 ? "Unknown" : Languages.Name(normalized) == normalized ? code : Languages.Name(normalized);
        }

        public static string TrackLabel(TrackInfo track)
        {
            if (track == null)
                return Tr.T("track.unavailable", "Unavailable");
            var name = LanguageName(track.Language);
            return string.IsNullOrEmpty(track.Label) || track.Label == track.Language ? name : name + " · " + track.Label;
        }

        public static string SubtitleLabel(SubtitleOption option)
        {
            if (option == null)
                return Tr.T("subtitles.off", "Off");
            var name = Tr.Current == null
                ? string.IsNullOrEmpty(option.Label) ? LanguageName(option.Language) : option.Label
                : SubtitleName(option);
            return option.External ? Tr.F("subtitles.external", "{0} (external)", name) : name;
        }

        /// A subtitle option named in the UI language: "Spanish · Forced", the language's name, then what the option's
        /// own label adds. Labels come from the engine in English and may start with the English language name, which
        /// is dropped. In English the label is shown as the engine wrote it (callers keep that path).
        public static string SubtitleName(SubtitleOption option)
        {
            var name = LanguageName(option.Language);
            var extra = option.Label;
            if (!string.IsNullOrEmpty(extra) && Tr.Current != null)
            {
                var english = LanguageNameEnglish(option.Language);
                if (extra == english)
                    extra = null;
                else if (extra.StartsWith(english + " · ", StringComparison.Ordinal))
                    extra = extra.Substring(english.Length + 3);
            }
            return string.IsNullOrEmpty(extra) || extra == name ? name : name + " · " + extra;
        }

        /// Cinemeta-style background art for an IMDb id (Tile/MetaSummary carry no background field).
        public static string BackgroundFor(string id) =>
            id != null && id.StartsWith("tt", StringComparison.Ordinal) ? "https://images.metahub.space/background/medium/" + id + "/img" : null;

        /// Card-sized background art (480x270) for an IMDb id. Row cards are 464x261, so this is the size they draw at;
        /// the 1920x1080 "medium" file costs the TV sixteen times the pixels to decode for the same card, on the
        /// main loop, every time a card scrolls into view. The billboard keeps BackgroundFor.
        public static string CardArtFor(string id) =>
            id != null && id.StartsWith("tt", StringComparison.Ordinal) ? "https://images.metahub.space/background/small/" + id + "/img" : null;

        /// True for the card-sized art of CardArtFor (not an episode still or an add-on's own image).
        public static bool IsCardArt(string url) => url != null && url.StartsWith("https://images.metahub.space/background/small/", StringComparison.Ordinal);

        private static readonly ConcurrentDictionary<string, string> CardPosterCache = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<(string Url, int Wanted), string> ArtWidthCache = new ConcurrentDictionary<(string, int), string>();

        /// A poster URL at card size: metahub's 300x450 "small" for cards drawn at 288x432 (its "medium" is 500x750,
        /// nearly three times the pixels to decode). Other hosts are returned unchanged.
        public static string CardPoster(string url)
        {
            if (url == null)
                return null;
            var idx = url.IndexOf("metahub.space/poster/", StringComparison.Ordinal);
            if (idx < 0)
                return ArtAtWidth(url, PosterCardW);   // TMDB posters: w342 (a focused card is ~305 px wide)
            if (url.IndexOf("/poster/small/", idx, StringComparison.Ordinal) >= 0)
                return url;
            if (CardPosterCache.TryGetValue(url, out var cached))
                return cached;
            var result = url.IndexOf("/poster/medium/", idx, StringComparison.Ordinal) >= 0
                ? url.Replace("/poster/medium/", "/poster/small/")
                : url.IndexOf("/poster/large/", idx, StringComparison.Ordinal) >= 0
                    ? url.Replace("/poster/large/", "/poster/small/")
                    : url;
            if (CardPosterCache.Count >= 512)
                CardPosterCache.Clear();
            CardPosterCache[url] = result;
            return result;
        }

        /// Widest a poster card is drawn (focused, grown).
        private const int PosterCardW = (int)(UiScale.PosterW * (1 + UiScale.PosterGrow)) + 1;

        /// Widths the size-addressed image hosts serve: Cinemeta's episode stills (episodes.metahub.space, which
        /// redirects to TMDB at the same width) and TMDB itself.
        private static readonly int[] ServedWidths = { 185, 300, 342, 500, 780 };

        /// An episode still or TMDB image at the smallest served width that still covers a slot `slotW` px wide, so
        /// the TV never decodes a 780 px still for a 128 px thumbnail. Only ever shrinks (a smaller source is kept)
        /// and leaves every other URL unchanged.
        public static string ArtAtWidth(string url, int slotW)
        {
            if (url == null)
                return null;
            int at, end;
            if (url.StartsWith("https://episodes.metahub.space/", StringComparison.Ordinal))
            {
                // https://episodes.metahub.space/<id>/<season>/<episode>/w780.jpg
                at = url.LastIndexOf('/') + 1;
                end = url.IndexOf(".jpg", at, StringComparison.Ordinal);
                if (end < 0 || end != url.Length - 4)
                    return url;
            }
            else if (url.StartsWith("https://image.tmdb.org/t/p/", StringComparison.Ordinal))
            {
                // https://image.tmdb.org/t/p/w780/<file>.jpg
                at = "https://image.tmdb.org/t/p/".Length;
                end = url.IndexOf('/', at);
                if (end < 0)
                    return url;
            }
            else
                return url;
            var wanted = ServedWidths[ServedWidths.Length - 1];
            for (var i = 0; i < ServedWidths.Length; i++)
                if (ServedWidths[i] >= slotW)
                {
                    wanted = ServedWidths[i];
                    break;
                }
            var cacheKey = (url, wanted);
            if (ArtWidthCache.TryGetValue(cacheKey, out var cached))
                return cached;
            if (end - at < 2 || url[at] != 'w' || !int.TryParse(url.Substring(at + 1, end - at - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var current))
                return url;
            var result = wanted >= current ? url : url.Substring(0, at) + "w" + wanted.ToString(CultureInfo.InvariantCulture) + url.Substring(end);
            if (ArtWidthCache.Count >= 512)
                ArtWidthCache.Clear();
            ArtWidthCache[cacheKey] = result;
            return result;
        }

        public static string LogoFor(string id) =>
            id != null && id.StartsWith("tt", StringComparison.Ordinal) ? "https://images.metahub.space/logo/medium/" + id + "/img" : null;

        /// Episode still in Cinemeta's image layout (same URL its `videos[].thumbnail` uses).
        public static string EpisodeStill(string id, int season, int episode) =>
            id != null && id.StartsWith("tt", StringComparison.Ordinal) && season > 0 ? "https://episodes.metahub.space/" + id + "/" + season + "/" + episode + "/w780.jpg" : null;

        public static string EpisodeColon(int season, int episode) => string.Format(CultureInfo.InvariantCulture, "S{0}:E{1}", season, episode);

        public static string EpisodeColon(VideoInfo video) => video == null ? "" : EpisodeColon(video.Season, video.Episode);

        /// "26m left", "1h 5m left".
        public static string Remaining(long ms)
        {
            if (ms <= 0) return null;
            var minutes = (int)Math.Ceiling(ms / 60000.0);
            return minutes >= 60
                ? Tr.F("time.left-hours", "{0}h {1}m left", minutes / 60, minutes % 60)
                : Tr.F("time.left-minutes", "{0}m left", minutes);
        }

        /// A catalog runtime ("22 min") in the UI language: as the catalog wrote it in English, else the minutes through the
        /// pack's "unit.minutes" text. Text the minutes cannot be read from is shown unchanged.
        public static string RuntimeText(string runtime)
        {
            if (Tr.Current == null || !(RuntimeMinutes(runtime) is int minutes))
                return runtime;
            return Tr.F("unit.minutes", "{0} min", minutes);
        }

        /// A region code ("US") in the UI language: the pack's "region.<code>" text, else the code itself.
        public static string RegionName(string code) =>
            string.IsNullOrEmpty(code) ? code : Tr.Keyed("region." + code, code);

        /// "49 min" -> 49; "1h 30min" -> 90; null when unknown.
        public static int? RuntimeMinutes(string runtime)
        {
            if (string.IsNullOrEmpty(runtime)) return null;
            var match = System.Text.RegularExpressions.Regex.Match(runtime, @"^\s*(?:(\d+)\s*h\w*)?\s*(?:(\d+)\s*m)?", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!match.Success) return null;
            var total = (match.Groups[1].Success ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) * 60 : 0) + (match.Groups[2].Success ? int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) : 0);
            return total > 0 ? total : (int?)null;
        }

        /// "Show.Name.S01E01.1080p…GRP.mkv" → "Show.Name.S01E…GRP.mkv" when longer than max.
        public static string MiddleEllipsis(string text, int max)
        {
            if (string.IsNullOrEmpty(text) || UiBidi.VisibleLength(text) <= max || max < 8)
                return text;
            var head = (max - 1) * 3 / 5;
            var tail = max - 1 - head;
            return UiBidi.CutVisible(text, head) + "…" + UiBidi.TailVisible(text, tail);
        }

        /// Line height of wrapped text as a multiple of the font size. One constant for the layout, the browser
        /// preview and the TV painter (EFL's own line height), so a box sized for N lines shows N whole lines.
        public const double LineHeight = 1.45;

        /// Average glyph advance as a fraction of the font size, for estimating where text wraps.
        public const double GlyphWidth = 0.52;

        public static int LineH(int fontSize) => (int)Math.Ceiling(fontSize * LineHeight);

        /// Whole lines of `fontSize` text that fit a box `height` px tall.
        public static int LinesIn(int height, int fontSize) => Math.Max(1, (int)Math.Floor((height + fontSize * 0.2) / (fontSize * LineHeight)));

        /// Cuts text to what fits `maxLines` lines of a box `width` px wide, at a word boundary, ending in "…".
        /// Text that fits comes back unchanged. Painters with their own wrapping still never show a cut line,
        /// because boxes are sized in whole lines (LineH).
        public static string ClampLines(string text, int width, int fontSize, int maxLines)
        {
            text = text ?? "";
            var perLine = Math.Max(8, (int)(width / (fontSize * GlyphWidth)));
            var budget = Math.Max(1, maxLines) * perLine;
            if (UiBidi.VisibleLength(text) <= budget)
                return text;
            var cut = UiBidi.CutVisible(text, Math.Max(0, budget - 1));
            var space = cut.LastIndexOf(' ');
            if (space > budget / 2)
                cut = cut.Substring(0, space);
            // Closing controls the cut left at the end are trimmed with the punctuation, then whatever is still open is
            // closed again (the word-boundary cut may have dropped CutVisible's PDFs). Text without controls: as before.
            return UiBidi.CloseOpen(cut.TrimEnd(' ', ',', '.', ';', ':', '-', '–', UiBidi.Pdf, UiBidi.Pdi)) + "…";
        }

        /// Parts joined by a dot. In a right-to-left UI each part is bidi-wrapped, so "2008–2013" or "1h 5m" keep their order.
        public static string Facts(string a, string b) => FactsJoin("  ·  ", a, b);
        public static string Facts(string a, string b, string c) => FactsJoin("  ·  ", a, b, c);
        public static string Facts(string a, string b, string c, string d) => FactsJoin("  ·  ", a, b, c, d);
        public static string Facts(string a, string b, string c, string d, string e) => FactsJoin("  ·  ", a, b, c, d, e);
        public static string Facts(string a, string b, string c, string d, string e, string f) => FactsJoin("  ·  ", a, b, c, d, e, f);
        public static string Facts(params string[] parts) => FactsJoinArray("  ·  ", parts);

        private static string WrapFact(string part) => Tr.Rtl ? UiBidi.Wrap(part, true) : part;

        public static string FactsJoin(string sep, string a, string b)
        {
            var hasA = !string.IsNullOrEmpty(a);
            var hasB = !string.IsNullOrEmpty(b);
            if (hasA && hasB) return WrapFact(a) + sep + WrapFact(b);
            return hasA ? WrapFact(a) : hasB ? WrapFact(b) : "";
        }

        public static string FactsJoin(string sep, string a, string b, string c)
        {
            var hasA = !string.IsNullOrEmpty(a);
            var hasB = !string.IsNullOrEmpty(b);
            var hasC = !string.IsNullOrEmpty(c);
            if (hasA && hasB && hasC) return WrapFact(a) + sep + WrapFact(b) + sep + WrapFact(c);
            if (hasA && hasB) return WrapFact(a) + sep + WrapFact(b);
            if (hasA && hasC) return WrapFact(a) + sep + WrapFact(c);
            if (hasB && hasC) return WrapFact(b) + sep + WrapFact(c);
            return hasA ? WrapFact(a) : hasB ? WrapFact(b) : hasC ? WrapFact(c) : "";
        }

        public static string FactsJoin(string sep, string a, string b, string c, string d)
        {
            var sb = new StringBuilder(64);
            AppendPart(sb, sep, a);
            AppendPart(sb, sep, b);
            AppendPart(sb, sep, c);
            AppendPart(sb, sep, d);
            return sb.ToString();
        }

        public static string FactsJoin(string sep, string a, string b, string c, string d, string e)
        {
            var sb = new StringBuilder(80);
            AppendPart(sb, sep, a);
            AppendPart(sb, sep, b);
            AppendPart(sb, sep, c);
            AppendPart(sb, sep, d);
            AppendPart(sb, sep, e);
            return sb.ToString();
        }

        public static string FactsJoin(string sep, string a, string b, string c, string d, string e, string f)
        {
            var sb = new StringBuilder(96);
            AppendPart(sb, sep, a);
            AppendPart(sb, sep, b);
            AppendPart(sb, sep, c);
            AppendPart(sb, sep, d);
            AppendPart(sb, sep, e);
            AppendPart(sb, sep, f);
            return sb.ToString();
        }

        private static string FactsJoinArray(string sep, string[] parts)
        {
            if (parts == null || parts.Length == 0)
                return "";
            string first = null;
            StringBuilder sb = null;
            for (var i = 0; i < parts.Length; i++)
            {
                var p = parts[i];
                if (string.IsNullOrEmpty(p))
                    continue;
                p = WrapFact(p);
                if (first == null)
                    first = p;
                else
                {
                    if (sb == null)
                    {
                        sb = new StringBuilder(64);
                        sb.Append(first);
                    }
                    sb.Append(sep).Append(p);
                }
            }
            return sb != null ? sb.ToString() : first ?? "";
        }

        private static void AppendPart(StringBuilder sb, string sep, string part)
        {
            if (string.IsNullOrEmpty(part))
                return;
            if (sb.Length > 0)
                sb.Append(sep);
            sb.Append(WrapFact(part));
        }

        /// Joins up to `max` items from `items` with `sep` (zero LINQ).
        public static string JoinTake(string sep, IReadOnlyList<string> items, int max)
        {
            if (items == null || items.Count == 0 || max <= 0)
                return "";
            var count = Math.Min(items.Count, max);
            if (count == 1) return items[0] ?? "";
            if (count == 2) return (items[0] ?? "") + sep + (items[1] ?? "");
            if (count == 3) return (items[0] ?? "") + sep + (items[1] ?? "") + sep + (items[2] ?? "");
            var sb = new StringBuilder(64);
            for (var i = 0; i < count; i++)
            {
                if (i > 0) sb.Append(sep);
                sb.Append(items[i]);
            }
            return sb.ToString();
        }

        /// Joins non-empty entries among the first `max` items of `items` with `sep` (zero LINQ, RTL bidi-safe).
        public static string JoinNonEmpty(string sep, IReadOnlyList<string> items, int max)
        {
            if (items == null || items.Count == 0 || max <= 0)
                return "";
            var count = Math.Min(items.Count, max);
            string first = null;
            StringBuilder sb = null;
            for (var i = 0; i < count; i++)
            {
                var p = items[i];
                if (string.IsNullOrEmpty(p))
                    continue;
                p = WrapFact(p);
                if (first == null)
                    first = p;
                else
                {
                    if (sb == null)
                    {
                        sb = new StringBuilder(64);
                        sb.Append(first);
                    }
                    sb.Append(sep).Append(p);
                }
            }
            return sb != null ? sb.ToString() : first ?? "";
        }

        public static IEnumerable<string> Lines(string text) =>
            (text ?? "").Split(LineBreaks, StringSplitOptions.None).Where(l => l.Length > 0);

        /// CRLF, LF or a bare CR (which the TV's text engine would otherwise draw as a replacement box).
        private static readonly string[] LineBreaks = { "\r\n", "\n", "\r" };
    }
}
