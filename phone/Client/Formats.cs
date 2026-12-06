// Text the phone shows: times, episode labels, release days, card captions. English (the UI language default).
using System;
using System.Globalization;

namespace Direct.Phone.Client
{
    public static class Formats
    {
        public const string Sep = " · ";
        internal static readonly CultureInfo En = CultureInfo.InvariantCulture;

        /// "S2:E3"; null for a movie.
        public static string Episode(int? season, int? episode) =>
            season != null && episode != null ? "S" + season.Value.ToString(En) + ":E" + episode.Value.ToString(En) : null;

        /// 17:50, 1:02:03.
        public static string Clock(long ms)
        {
            if (ms < 0) ms = 0;
            var t = TimeSpan.FromMilliseconds(ms);
            return t.TotalHours >= 1
                ? ((int)t.TotalHours).ToString(En) + ":" + t.Minutes.ToString("00", En) + ":" + t.Seconds.ToString("00", En)
                : t.Minutes.ToString(En) + ":" + t.Seconds.ToString("00", En);
        }

        /// −31:10 (with a real minus sign).
        public static string Remaining(long positionMs, long durationMs) =>
            durationMs <= 0 ? "" : "−" + Clock(Math.Max(0, durationMs - positionMs));

        /// 49m, 1h 5m.
        public static string Duration(long ms)
        {
            var minutes = (long)Math.Round(Math.Max(0, ms) / 60000.0);
            if (minutes < 60) return Math.Max(1, minutes).ToString(En) + "m";
            return (minutes / 60).ToString(En) + "h" + (minutes % 60 == 0 ? "" : " " + (minutes % 60).ToString(En) + "m");
        }

        /// "31m left".
        public static string Left(long ms) => Duration(ms) + " left";

        /// A release date relative to today: "out today", "yesterday", "Friday" (this week), "Sun" (coming up), "12 Dec".
        public static string Released(string iso, DateTime today)
        {
            DateTime date;
            if (!TryDate(iso, out date)) return null;
            var days = (date.Date - today.Date).Days;
            if (days == 0) return "out today";
            if (days == -1) return "yesterday";
            if (days == 1) return "tomorrow";
            if (days < 0 && days > -7) return date.ToString("dddd", En);
            if (days > 0 && days < 7) return date.ToString("ddd", En);
            return date.ToString("d MMM", En);
        }

        public static bool TryDate(string iso, out DateTime date)
        {
            date = default(DateTime);
            if (string.IsNullOrEmpty(iso)) return false;
            DateTimeOffset value;
            if (DateTimeOffset.TryParse(iso, En, DateTimeStyles.AssumeUniversal, out value))
            {
                // A bare date is a calendar day; a date-time is shown in the phone's own time zone.
                date = iso.Length <= 10 ? value.UtcDateTime.Date : value.ToLocalTime().DateTime;
                return true;
            }
            return false;
        }

        public static bool IsFuture(string iso, DateTime today)
        {
            DateTime date;
            return TryDate(iso, out date) && date.Date > today.Date;
        }

        /// The caption under a landscape card: "S2:E3 · 31m left", "S5:E3 · yesterday", "Next episode · Sun".
        public static string Caption(Tile tile, DateTime today)
        {
            if (tile == null) return "";
            var episode = Episode(tile.Season, tile.Episode);
            string detail = null;
            if (tile.RemainingMs != null && tile.RemainingMs > 0 && (tile.Action == "resume" || (tile.Progress ?? 0) > 0))
                detail = Left(tile.RemainingMs.Value);
            else if (!string.IsNullOrEmpty(tile.Released))
                detail = Released(tile.Released, today);
            if (episode == null && detail != null && IsFuture(tile.Released, today)) episode = "Next episode";
            if (episode != null && detail != null) return episode + Sep + detail;
            return episode ?? detail ?? (tile.Type == "movie" ? "Movie" : "");
        }

        /// The facts line on the hero: "S2:E4 · out today", "S2:E3 · 31m left".
        public static string HeroFacts(Tile tile, DateTime today) => Caption(tile, today);

        /// The hero's badge: the TV's own label, else the reason the card was picked.
        public static string HeroBadge(HeroPick hero)
        {
            if (hero == null) return null;
            if (!string.IsNullOrEmpty(hero.Tile?.Badge)) return hero.Tile.Badge;
            switch (hero.Reason)
            {
                case "new-episode": return "New Episode";
                case "continue": return "Continue";
                case "out-today": return "Out today";
                case "for-you": return "For you";
                default: return null;
            }
        }

        /// The main button's label for a tile's action.
        public static string PlayLabel(Tile tile) => tile != null && tile.Action == "resume" ? "Resume on TV" : "Play on TV";

        /// "Silo S2:E3" for the TV bar.
        public static string NowTitle(TvSession session)
        {
            if (session == null) return "";
            var episode = Episode(session.Season, session.Episode);
            return (session.Name ?? "Playing") + (episode == null ? "" : " " + episode);
        }

        /// A track's name for the remote: its label, else its language, else "Track n".
        public static string Track(TvTrack track)
        {
            if (track == null) return "Off";
            var label = track.Label?.Trim();
            var language = track.Language?.Trim();
            // A label that is only a language code ("jp", "eng") reads better as the language's name.
            if (!string.IsNullOrEmpty(label) && !(label.Length <= 3 && string.Equals(label, language, StringComparison.OrdinalIgnoreCase)))
                return label;
            if (!string.IsNullOrEmpty(language)) return LanguageName(language);
            return "Track " + (track.Index + 1).ToString(En);
        }

        /// "Japanese" for "ja", "jp" or "jpn"; the code itself when it isn't a language.
        public static string LanguageName(string code)
        {
            var c = code.ToLowerInvariant();
            if (c == "jp") c = "ja";   // a common non-standard tag in release files
            if (c.Length == 2)
            {
                try { return CultureInfo.GetCultureInfo(c).EnglishName; }
                catch (CultureNotFoundException) { return code; }
            }
            foreach (var culture in CultureInfo.GetCultures(CultureTypes.NeutralCultures))
                if (culture.ThreeLetterISOLanguageName == c) return culture.EnglishName;
            return code;
        }
    }

    /// Pictures for what the TV plays. The playback object carries no artwork, so the snapshot's tile for the same
    /// title is used first, then Cinemeta's public image URLs for the IMDb id (the same host the TV's tiles use).
    public static class Artwork
    {
        public static string Background(TvSession session, PhoneSnapshot snapshot)
        {
            var tile = snapshot?.TileFor(session?.Id, session?.Season, session?.Episode);
            if (!string.IsNullOrEmpty(tile?.Background)) return tile.Background;
            return ShowBackground(session?.Id);
        }

        /// The banner behind the remote: the tile's picture, then the show's backdrop.
        public static string[] Backgrounds(TvSession session, PhoneSnapshot snapshot) =>
            new[] { Background(session, snapshot), ShowBackground(session?.Id) };

        /// The episode still for the notification, else the show's background.
        public static string Still(TvSession session, PhoneSnapshot snapshot)
        {
            if (session != null && session.IsSeries && IsImdb(session.Id))
                return "https://episodes.metahub.space/" + session.Id + "/" + session.Season.Value.ToString(CultureInfo.InvariantCulture) + "/"
                    + session.Episode.Value.ToString(CultureInfo.InvariantCulture) + "/w780.jpg";
            return Background(session, snapshot);
        }

        public static string Logo(TvSession session, PhoneSnapshot snapshot)
        {
            var tile = snapshot?.TileFor(session?.Id, session?.Season, session?.Episode);
            if (!string.IsNullOrEmpty(tile?.Logo)) return tile.Logo;
            return IsImdb(session?.Id) ? "https://images.metahub.space/logo/medium/" + session.Id + "/img" : null;
        }

        /// Pictures for a landscape card or banner, best first: the tile's own (often an episode still, which Cinemeta
        /// lacks for many episodes), the show's backdrop, then its poster.
        public static string[] Wide(Tile tile) =>
            tile == null ? new string[0] : new[] { tile.Background, ShowBackground(tile.Id), tile.Poster };

        /// Pictures for a portrait card, best first.
        public static string[] Tall(Tile tile) =>
            tile == null ? new string[0] : new[] { tile.Poster, ShowBackground(tile.Id), tile.Background };

        private static string ShowBackground(string id) => IsImdb(id) ? "https://images.metahub.space/background/medium/" + id + "/img" : null;

        private static bool IsImdb(string id) => id != null && id.StartsWith("tt", StringComparison.Ordinal) && id.Length > 2;
    }
}
