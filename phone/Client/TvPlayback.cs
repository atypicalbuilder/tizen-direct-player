// What the TV is playing: the object `status.playback`, `status.wait` and the snapshot's `nowPlaying` carry
// (core/Api/PlaybackCommands.cs PlaybackSnapshot: {active, session, lastSession, queue}). Read field by field, so a
// state or field the phone does not know yet never breaks the parse.
using System;
using System.Collections.Generic;
using System.Globalization;
using Newtonsoft.Json.Linq;

namespace Direct.Phone.Client
{
    public sealed class TvTrack
    {
        public int Index { get; set; }
        public string Language { get; set; }
        public string Label { get; set; }
    }

    public sealed class TvSession
    {
        public string Id { get; set; }            // meta id (tt…)
        public string Name { get; set; }
        public string VideoId { get; set; }
        public int? Season { get; set; }
        public int? Episode { get; set; }
        public string Mode { get; set; }          // single | binge | queue
        public bool StopAfterCurrent { get; set; }
        /// The TV's player state, upper case: IDLE, PREPARING, PLAYING, PAUSED, BUFFERING, STOPPED, COMPLETED, ERROR.
        public string State { get; set; }
        public string EndedAt { get; set; }
        public long PositionMs { get; set; }
        public long DurationMs { get; set; }
        public IReadOnlyList<TvTrack> AudioTracks { get; set; } = new TvTrack[0];
        public IReadOnlyList<TvTrack> SubtitleTracks { get; set; } = new TvTrack[0];
        public int SelectedAudio { get; set; }
        public int SelectedSubtitle { get; set; } = -1;

        public bool IsSeries => Season != null && Episode != null;
        public bool IsPlaying => State == "PLAYING";
        public bool IsPaused => State == "PAUSED";
        public bool IsStarting => State == "PREPARING" || State == "BUFFERING" || State == "IDLE";
        public bool IsOver => EndedAt != null || State == "STOPPED" || State == "COMPLETED" || State == "ERROR";
    }

    public sealed class TvPlayback
    {
        public bool Active { get; set; }
        public TvSession Session { get; set; }
        public TvSession LastSession { get; set; }
        public string QueueStatus { get; set; }

        /// The session the phone shows: the active one, while it has not ended.
        public TvSession Current => Active && Session != null && !Session.IsOver ? Session : null;

        public static TvPlayback Parse(JToken token)
        {
            var root = token as JObject;
            if (root == null) return null;
            return new TvPlayback
            {
                Active = Bool(root["active"]),
                Session = ParseSession(root["session"]),
                LastSession = ParseSession(root["lastSession"]),
                QueueStatus = Text((root["queue"] as JObject)?["status"]),
            };
        }

        public static TvSession ParseSession(JToken token)
        {
            var s = token as JObject;
            if (s == null) return null;
            return new TvSession
            {
                Id = Text(s["id"]),
                Name = Text(s["name"]),
                VideoId = Text(s["videoId"]),
                Season = NullableInt(s["season"]),
                Episode = NullableInt(s["episode"]),
                Mode = Text(s["mode"]),
                StopAfterCurrent = Bool(s["stopAfterCurrent"]),
                State = Text(s["state"])?.ToUpperInvariant(),
                EndedAt = Text(s["endedAt"]),
                PositionMs = Long(s["positionMs"]),
                DurationMs = Long(s["durationMs"]),
                AudioTracks = Tracks(s["audioTracks"]),
                SubtitleTracks = Tracks(s["subtitleTracks"]),
                SelectedAudio = NullableInt(s["selectedAudio"]) ?? 0,
                SelectedSubtitle = NullableInt(s["selectedSubtitle"]) ?? -1,
            };
        }

        private static IReadOnlyList<TvTrack> Tracks(JToken token)
        {
            var list = new List<TvTrack>();
            if (token is JArray array)
                foreach (var item in array)
                    if (item is JObject t)
                        list.Add(new TvTrack { Index = NullableInt(t["index"]) ?? list.Count, Language = Text(t["language"]), Label = Text(t["label"]) });
            return list;
        }

        internal static string Text(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null || token.Type == JTokenType.Undefined) return null;
            var value = token as JValue;
            return value == null ? null : Convert.ToString(value.Value, CultureInfo.InvariantCulture);
        }

        internal static bool Bool(JToken token) =>
            token != null && (token.Type == JTokenType.Boolean ? (bool)token : string.Equals(Text(token), "true", StringComparison.OrdinalIgnoreCase));

        internal static int? NullableInt(JToken token)
        {
            var text = Text(token);
            double value;
            if (text == null || !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) return null;
            return (int)Math.Round(value);
        }

        internal static long Long(JToken token)
        {
            var text = Text(token);
            double value;
            return text != null && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) ? (long)Math.Round(value) : 0;
        }

        internal static double? NullableDouble(JToken token)
        {
            var text = Text(token);
            double value;
            return text != null && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) ? value : (double?)null;
        }
    }

    /// One `status.wait` answer: {"seq": n, "playback": {...}}, stamped with when the phone received it.
    public sealed class StatusUpdate
    {
        public int Seq { get; set; }
        public TvPlayback Playback { get; set; }
        public DateTimeOffset ReceivedAt { get; set; }

        public static StatusUpdate Parse(JToken result, DateTimeOffset receivedAt)
        {
            var root = result as JObject;
            if (root == null) return null;
            return new StatusUpdate
            {
                Seq = TvPlayback.NullableInt(root["seq"]) ?? 0,
                Playback = TvPlayback.Parse(root["playback"]) ?? new TvPlayback(),
                ReceivedAt = receivedAt,
            };
        }
    }

    /// Moves the position forward between answers, as the contract asks: `seq` does not change for plain progress, so
    /// the phone adds the time since it received the answer while the state is PLAYING (and stops at the duration).
    public static class PlaybackClock
    {
        public static long PositionMs(TvSession session, DateTimeOffset receivedAt, DateTimeOffset now)
        {
            if (session == null) return 0;
            var position = session.PositionMs;
            if (session.IsPlaying)
            {
                var elapsed = (long)(now - receivedAt).TotalMilliseconds;
                if (elapsed > 0) position += elapsed;
            }
            if (session.DurationMs > 0 && position > session.DurationMs) position = session.DurationMs;
            return position < 0 ? 0 : position;
        }

        /// 0..1 of the duration (0 when the duration is not known yet).
        public static double Fraction(long positionMs, long durationMs) =>
            durationMs <= 0 ? 0 : Math.Max(0, Math.Min(1, positionMs / (double)durationMs));
    }
}
