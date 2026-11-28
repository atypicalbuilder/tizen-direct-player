// `sync.snapshot` (docs/phone-api.md, section 4.2): the Home the phone shows, and what is playing.
using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Ru7100.Core.Api;

namespace Direct.Phone.Client
{
    public sealed class Tile
    {
        public string Id { get; set; }
        public string Type { get; set; }          // series | movie
        public string Name { get; set; }
        public string Poster { get; set; }
        public string Background { get; set; }
        public string Logo { get; set; }
        public string VideoId { get; set; }
        public int? Season { get; set; }
        public int? Episode { get; set; }
        public string EpisodeTitle { get; set; }
        public double? Progress { get; set; }     // 0..1
        public long? RemainingMs { get; set; }
        public string Badge { get; set; }         // the TV's label: "New Episode", "New Season", "Up next", ...
        public string Released { get; set; }      // ISO date or date-time
        public string Action { get; set; }        // resume | play | open

        public bool IsSeries => Type == "series" || (Season != null && Episode != null);
        public bool HasEpisode => Season != null && Episode != null;

        internal static Tile Parse(JToken token)
        {
            var t = token as JObject;
            if (t == null) return null;
            var remaining = TvPlayback.NullableDouble(t["remainingMs"]);
            return new Tile
            {
                Id = TvPlayback.Text(t["id"]),
                Type = TvPlayback.Text(t["type"]),
                Name = TvPlayback.Text(t["name"]),
                Poster = TvPlayback.Text(t["poster"]),
                Background = TvPlayback.Text(t["background"]),
                Logo = TvPlayback.Text(t["logo"]),
                VideoId = TvPlayback.Text(t["videoId"]),
                Season = TvPlayback.NullableInt(t["season"]),
                Episode = TvPlayback.NullableInt(t["episode"]),
                EpisodeTitle = TvPlayback.Text(t["episodeTitle"]),
                Progress = TvPlayback.NullableDouble(t["progress"]),
                RemainingMs = remaining == null ? (long?)null : (long)remaining.Value,
                Badge = TvPlayback.Text(t["badge"]),
                Released = TvPlayback.Text(t["released"]),
                Action = TvPlayback.Text(t["action"]) ?? "open",
            };
        }
    }

    public sealed class SnapshotRow
    {
        public string Key { get; set; }           // continue | new | your-shows | foryou
        public string Title { get; set; }
        public IReadOnlyList<Tile> Items { get; set; } = new Tile[0];
    }

    public sealed class HeroPick
    {
        public Tile Tile { get; set; }
        public string Reason { get; set; }        // new-episode | continue | out-today | for-you
    }

    public sealed class PhoneSnapshot
    {
        public string Version { get; set; }
        public bool Unchanged { get; set; }
        public string GeneratedAt { get; set; }
        public HeroPick Hero { get; set; }
        public IReadOnlyList<SnapshotRow> Rows { get; set; } = new SnapshotRow[0];
        public TvPlayback NowPlaying { get; set; }
        public string UiLanguage { get; set; }

        /// The command's result object; null when it is not one.
        public static PhoneSnapshot Parse(JToken result)
        {
            var root = result as JObject;
            if (root == null) return null;
            var snapshot = new PhoneSnapshot
            {
                Version = TvPlayback.Text(root["version"]),
                Unchanged = TvPlayback.Bool(root["unchanged"]),
                GeneratedAt = TvPlayback.Text(root["generatedAt"]),
                NowPlaying = TvPlayback.Parse(root["nowPlaying"]),
                UiLanguage = TvPlayback.Text((root["settings"] as JObject)?["uiLanguage"]),
            };
            if (root["hero"] is JObject hero)
            {
                var tile = Tile.Parse(hero["tile"]);
                if (tile != null && !string.IsNullOrEmpty(tile.Id))
                    snapshot.Hero = new HeroPick { Tile = tile, Reason = TvPlayback.Text(hero["reason"]) };
            }
            var rows = new List<SnapshotRow>();
            if (root["rows"] is JArray array)
                foreach (var item in array.OfType<JObject>())
                {
                    var tiles = (item["items"] as JArray)?.Select(Tile.Parse).Where(t => t != null && !string.IsNullOrEmpty(t.Id)).ToList() ?? new List<Tile>();
                    if (tiles.Count == 0) continue;
                    rows.Add(new SnapshotRow { Key = TvPlayback.Text(item["key"]), Title = TvPlayback.Text(item["title"]), Items = tiles });
                }
            snapshot.Rows = rows;
            return snapshot;
        }

        public static PhoneSnapshot ParseJson(string json)
        {
            try { return Parse(ApiJson.Parse(json ?? "")); }
            catch (Exception) { return null; }
        }

        /// Every tile in the snapshot, the hero first.
        public IEnumerable<Tile> AllTiles()
        {
            if (Hero?.Tile != null) yield return Hero.Tile;
            foreach (var row in Rows)
                foreach (var tile in row.Items)
                    yield return tile;
        }

        /// The tile that best shows a session: the same episode first, then the same title.
        public Tile TileFor(string id, int? season, int? episode)
        {
            if (string.IsNullOrEmpty(id)) return null;
            Tile sameTitle = null;
            foreach (var tile in AllTiles())
            {
                if (tile.Id != id) continue;
                if (tile.Season == season && tile.Episode == episode) return tile;
                if (sameTitle == null || (sameTitle.Background == null && tile.Background != null)) sameTitle = tile;
            }
            return sameTitle;
        }
    }
}
