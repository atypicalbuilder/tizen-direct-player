// A series' seasons and one season's episodes from the TV (title.episodes, docs/phone-api.md 4.4), and how the phone
// labels and plays them.
using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace Direct.Phone.Client
{
    public sealed class EpisodeList
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public IReadOnlyList<int> Seasons { get; set; } = new int[0];
        public int Season { get; set; }
        /// The episode the TV's Play button means (any season), or null.
        public EpisodeRef Primary { get; set; }
        public IReadOnlyList<EpisodeItem> Episodes { get; set; } = new EpisodeItem[0];

        /// The command's result object; null when it is not one.
        public static EpisodeList Parse(JToken result)
        {
            var root = result as JObject;
            if (root == null) return null;
            var list = new EpisodeList
            {
                Id = TvPlayback.Text(root["id"]),
                Name = TvPlayback.Text(root["name"]),
                Season = TvPlayback.NullableInt(root["season"]) ?? 0,
            };
            var seasons = new List<int>();
            if (root["seasons"] is JArray s)
                foreach (var t in s) { var n = TvPlayback.NullableInt(t); if (n != null) seasons.Add(n.Value); }
            list.Seasons = seasons;
            if (root["primary"] is JObject p)
                list.Primary = new EpisodeRef
                {
                    VideoId = TvPlayback.Text(p["videoId"]),
                    Season = TvPlayback.NullableInt(p["season"]) ?? 0,
                    Episode = TvPlayback.NullableInt(p["episode"]) ?? 0,
                    ResumeMs = TvPlayback.NullableDouble(p["resumeMs"]) is double r ? (long)r : (long?)null,
                };
            var episodes = new List<EpisodeItem>();
            if (root["episodes"] is JArray e)
                foreach (var t in e)
                {
                    if (!(t is JObject o)) continue;
                    var episode = TvPlayback.NullableInt(o["episode"]);
                    if (episode == null) continue;
                    episodes.Add(new EpisodeItem
                    {
                        VideoId = TvPlayback.Text(o["videoId"]),
                        Season = TvPlayback.NullableInt(o["season"]) ?? list.Season,
                        Episode = episode.Value,
                        Title = TvPlayback.Text(o["title"]),
                        Released = TvPlayback.Text(o["released"]),
                        IsReleased = o["isReleased"] == null || TvPlayback.Bool(o["isReleased"]),
                        Overview = TvPlayback.Text(o["overview"]),
                        Thumbnail = TvPlayback.Text(o["thumbnail"]),
                        Watched = TvPlayback.Bool(o["watched"]),
                        Progress = TvPlayback.NullableDouble(o["progress"]),
                        RemainingMs = TvPlayback.NullableDouble(o["remainingMs"]) is double ms ? (long)ms : (long?)null,
                        IsPrimary = TvPlayback.Bool(o["isPrimary"]),
                    });
                }
            list.Episodes = episodes;
            return list;
        }

        /// "Season 2", or "Specials" for season 0.
        public static string SeasonName(int season) => season == 0 ? "Specials" : "Season " + season;
    }

    public sealed class EpisodeRef
    {
        public string VideoId { get; set; }
        public int Season { get; set; }
        public int Episode { get; set; }
        public long? ResumeMs { get; set; }
    }

    public enum EpisodeState { Plain, Watched, Resume, UpNext, Coming, New }

    public sealed class EpisodeItem
    {
        public string VideoId { get; set; }
        public int Season { get; set; }
        public int Episode { get; set; }
        public string Title { get; set; }
        public string Released { get; set; }
        public bool IsReleased { get; set; } = true;
        public string Overview { get; set; }
        public string Thumbnail { get; set; }
        public bool Watched { get; set; }
        public double? Progress { get; set; }
        public long? RemainingMs { get; set; }
        public bool IsPrimary { get; set; }

        /// "4. Down"; "Episode 4" when the catalog has no name.
        public string Heading =>
            string.IsNullOrWhiteSpace(Title) || Title.Trim() == "Episode " + Episode ? "Episode " + Episode : Episode + ". " + Title.Trim();

        public bool HasProgress => (Progress ?? 0) > 0 && (RemainingMs ?? 0) > 0;

        /// The status line under the heading (the mock's .es): resume and up next are the viewer's state (amber),
        /// watched is green, an episode not out yet says when it comes.
        public EpisodeState State(DateTime today)
        {
            if (!IsReleased) return EpisodeState.Coming;
            if (HasProgress) return EpisodeState.Resume;
            if (Watched) return EpisodeState.Watched;
            if (IsPrimary) return EpisodeState.UpNext;
            DateTime date;
            if (Formats.TryDate(Released, out date) && (today.Date - date.Date).Days < 7) return EpisodeState.New;
            return EpisodeState.Plain;
        }

        public string StatusText(DateTime today)
        {
            switch (State(today))
            {
                case EpisodeState.Coming: return Released == null ? "Coming soon" : "Coming " + Formats.Released(Released, today);
                case EpisodeState.Resume: return "Resume" + Formats.Sep + Formats.Left(RemainingMs.Value);
                case EpisodeState.Watched: return "Watched";
                case EpisodeState.UpNext: return "Up next";
                case EpisodeState.New: return "New" + Formats.Sep + Formats.Released(Released, today);
                default: return AirDate(Released, today);
            }
        }

        /// "12 Mar" this year, "12 Mar 2009" before.
        private static string AirDate(string iso, DateTime today)
        {
            DateTime date;
            if (!Formats.TryDate(iso, out date)) return "";
            return date.Year == today.Year ? date.ToString("d MMM", Formats.En) : date.ToString("d MMM yyyy", Formats.En);
        }

        /// Play on TV for this episode: the resume episode lets the TV's own resume rules pick the spot; any other
        /// episode starts from the beginning.
        public PlayArgs ToPlay(EpisodeList list) => new PlayArgs
        {
            Query = list.Id,
            Name = list.Name,
            Season = Season,
            Episode = Episode,
            PositionSeconds = HasProgress ? (double?)null : 0,
        };
    }
}
