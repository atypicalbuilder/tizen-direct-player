using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace Ru7100.Core.Account
{
    /// Serializable library write operations kept in the Stremio outbox. Each carries enough metadata
    /// (a compact snapshot including the sorted video list when the bitfield is touched) to be replayed
    /// later without the catalog.
    public static class LibraryOps
    {
        public const string Add = "add";
        public const string Remove = "remove";
        public const string Notifications = "notifications";
        public const string Watched = "watched";
        public const string Started = "started";
        public const string Progress = "progress";
        public const string Completed = "completed";

        public static JObject Create(string kind, MetaDetail meta, bool includeVideos, DateTimeOffset at)
        {
            return new JObject
            {
                ["kind"] = kind,
                ["at"] = IsoTime.Format(at),
                ["meta"] = SnapshotMeta(meta, includeVideos),
            };
        }

        public static JObject CreateForId(string kind, string id, DateTimeOffset at)
        {
            return new JObject
            {
                ["kind"] = kind,
                ["at"] = IsoTime.Format(at),
                ["meta"] = new JObject { ["id"] = id },
            };
        }

        /// Snapshot taken from an existing raw item (keeps its exact type string, e.g. "tv").
        public static JObject CreateFromItem(string kind, JObject item, DateTimeOffset at)
        {
            return new JObject
            {
                ["kind"] = kind,
                ["at"] = IsoTime.Format(at),
                ["meta"] = new JObject
                {
                    ["id"] = LibraryRules.StringOrNull(item["_id"]),
                    ["type"] = LibraryRules.StringOrNull(item["type"]),
                    ["name"] = LibraryRules.StringOrNull(item["name"]),
                    ["poster"] = LibraryRules.StringOrNull(item["poster"]),
                },
            };
        }

        public static string MetaId(JObject op) => (string)op["meta"]?["id"];

        public static JObject SnapshotMeta(MetaDetail meta, bool includeVideos)
        {
            var summary = meta?.Summary ?? new MetaSummary();
            var snapshot = new JObject
            {
                ["id"] = summary.Id,
                ["type"] = LibraryRules.TypeName(summary.Type),
                ["name"] = summary.Name,
                ["poster"] = summary.Poster,
            };
            if (includeVideos)
            {
                snapshot["videos"] = new JArray(LibraryRules.SortVideos(meta?.Videos).Select(v => new JObject
                {
                    ["id"] = v.Id,
                    ["season"] = v.Season,
                    ["episode"] = v.Episode,
                    ["released"] = v.Released.HasValue ? IsoTime.Format(v.Released.Value) : null,
                }));
            }
            return snapshot;
        }

        /// Rebuilds a MetaDetail from the snapshot. Videos is null when the snapshot has none.
        public static MetaDetail RestoreMeta(JObject op, out bool hasVideos)
        {
            var snapshot = op["meta"] as JObject ?? new JObject();
            var videos = snapshot["videos"] as JArray;
            hasVideos = videos != null;
            return new MetaDetail
            {
                Summary = new MetaSummary
                {
                    Id = (string)snapshot["id"],
                    Type = (string)snapshot["type"] == "series" ? MediaType.Series : MediaType.Movie,
                    Name = (string)snapshot["name"],
                    Poster = (string)snapshot["poster"],
                },
                Videos = videos == null ? (IReadOnlyList<VideoInfo>)Array.Empty<VideoInfo>() : videos.OfType<JObject>().Select(v => new VideoInfo
                {
                    Id = (string)v["id"],
                    Season = (int)(v["season"] ?? 0),
                    Episode = (int)(v["episode"] ?? 0),
                    Released = IsoTime.Parse(v["released"]),
                }).ToList(),
            };
        }

        /// Applies the operation to a library item (existing may be null). Returns null when nothing
        /// should be written (removing an item the account does not have).
        public static JObject ApplyTo(JObject existing, JObject op, DateTimeOffset now)
        {
            string kind = (string)op["kind"];
            if (existing == null && (kind == Remove)) return null;
            var meta = RestoreMeta(op, out bool hasVideos);
            var snapshot = (JObject)op["meta"];
            DateTimeOffset at = IsoTime.Parse(op["at"]) ?? now;
            string type = (string)snapshot["type"];
            if (existing == null && type == null) return null;   // id-only change for an item we cannot create
            // Newer wins: a write made before the title last changed (on another device, or later on this TV) must not
            // undo that change when it is replayed. Position saves, library adds and removes, notification switches and
            // unwatch marks are dropped; an older watched mark or completion still adds the mark but leaves the position
            // (and "up next") and whether the title is in the library as they are.
            long existingMs = existing != null ? IsoTime.EpochMs(existing["_mtime"]) : 0;
            bool stale = existing != null && existingMs > at.ToUnixTimeMilliseconds();
            if (stale && !AddsAMark(op))
                return null;
            // _mtime never moves back: an older add or watched mark leaves the newer time, so a later replayed
            // position still compares against it.
            var stamp = existingMs > at.ToUnixTimeMilliseconds() ? DateTimeOffset.FromUnixTimeMilliseconds(existingMs) : at;
            return LibraryRules.Upsert(existing, meta.Summary.Id, meta.Summary.Name, type, meta.Summary.Poster, item =>
            {
                var state = LibraryRules.State(item);
                var position = stale ? PositionFields.ToDictionary(f => f, f => state[f]?.DeepClone()) : null;
                var membership = stale ? MembershipFields.ToDictionary(f => f, f => existing[f]?.DeepClone()) : null;
                switch (kind)
                {
                    case Add:
                        break;
                    case Remove:
                        item["removed"] = true;
                        break;
                    case Notifications:
                        state["noNotif"] = !(bool)op["enabled"];
                        break;
                    case Watched:
                    {
                        var video = new VideoInfo { Id = (string)op["videoId"], Released = IsoTime.Parse(op["released"]), Season = (int)(op["season"] ?? 0), Episode = (int)(op["episode"] ?? 0) };
                        LibraryRules.ApplyWatched(meta, item, video, (bool)op["watched"], at);
                        break;
                    }
                    case Started:
                        LibraryRules.ApplyStarted(item, (string)op["videoId"], (long)op["resumeMs"]);
                        break;
                    case Progress:
                        LibraryRules.ApplyProgress(item, null, (string)op["videoId"], (long)op["positionMs"], (long)op["durationMs"], false, at);
                        break;
                    case Completed:
                        LibraryRules.ApplyProgress(item, hasVideos || meta.Summary.Type == MediaType.Movie ? meta : null,
                            (string)op["videoId"], (long)op["positionMs"], (long)op["durationMs"], true, at);
                        break;
                    default:
                        throw new InvalidOperationException("Unknown library operation: " + kind);
                }
                if (position != null)
                    foreach (var field in position)
                        if (field.Value != null) state[field.Key] = field.Value; else state.Remove(field.Key);
                if (membership != null)
                    foreach (var field in membership)
                        if (field.Value != null) item[field.Key] = field.Value; else item.Remove(field.Key);
            }, stamp);   // when the change happened, not when it synced, so the newer-wins check holds
        }

        /// Writes that still apply to a newer copy of the title: marking an episode or movie watched (or completing it).
        static bool AddsAMark(JObject op)
        {
            var kind = (string)op["kind"];
            if (kind == Completed) return true;
            return kind == Watched && op["watched"]?.Type == JTokenType.Boolean && (bool)op["watched"];
        }

        /// The parts of a library item's state that say where the viewer is (Stremio's names).
        static readonly string[] PositionFields = { "video_id", "timeOffset", "timeWatched", "overallTimeWatched", "duration" };

        /// Whether the title is in the library (Upsert would otherwise put a title removed later back).
        static readonly string[] MembershipFields = { "removed", "temp" };

        /// Consecutive progress saves for the same title and video collapse into the newest one.
        public static bool CanReplace(JObject previous, JObject next)
        {
            return (string)previous["kind"] == Progress && (string)next["kind"] == Progress
                && MetaId(previous) == MetaId(next)
                && (string)previous["videoId"] == (string)next["videoId"];
        }
    }
}
