using System.Collections.Generic;
using Ru7100.Core.Playback;
using Ru7100.Core.Playback.Ass;
using Ru7100.Core.Playback.Matroska;

namespace Ru7100.Core.Ui
{
    /// The chosen embedded track as its author styled it: the ASS header and events read from the file itself (the TV
    /// player's own cues drop the styles and cut long lines), laid out for one moment. One per player screen.
    public sealed class StyledSubtitleView
    {
        /// Events whose block gives no duration last this long (or until the scanner's next block).
        public const long UnknownDurationMs = 4000;
        private const int ParsedCap = 6000;

        private readonly Dictionary<MatroskaSubtitleBlock, AssEvent> parsed = new Dictionary<MatroskaSubtitleBlock, AssEvent>();
        private MatroskaSubtitleScanner scanner;
        private int trackNumber = -1;
        private AssScript script;

        /// Lines to draw at a media position, or null when the chosen track isn't ASS or the file's header hasn't been
        /// read yet. embeddedOrder is the player's embedded subtitle index (subtitle tracks in file order); offsetMs is
        /// the viewer's timing offset (positive = later).
        public List<AssLine> Lines(MatroskaSubtitleScanner source, int embeddedOrder, string language, long positionMs, int offsetMs)
        {
            if (source == null || !source.TracksKnown)
                return null;
            if (!ReferenceEquals(source, scanner))
            {
                scanner = source;
                trackNumber = -1;
                script = null;
                parsed.Clear();
            }
            var track = Pick(source.Tracks, embeddedOrder, language);
            if (track == null || !track.IsAss || string.IsNullOrEmpty(track.Header))
                return null;
            if (track.Number != trackNumber || script == null)
            {
                trackNumber = track.Number;
                script = AssScript.Parse(track.Header);
                parsed.Clear();
            }
            var at = positionMs - offsetMs;
            var blocks = source.Blocks(trackNumber, at - 1, at + 1);
            var events = new List<AssEvent>(blocks.Count);
            foreach (var block in blocks)
            {
                if (!parsed.TryGetValue(block, out var e))
                {
                    e = AssScript.ParseMatroskaBlock(block.Text, block.StartMs, block.DurationMs > 0 ? block.DurationMs : UnknownDurationMs);
                    if (parsed.Count >= ParsedCap)
                        parsed.Clear();
                    parsed[block] = e;
                }
                if (e != null)
                    events.Add(e);
            }
            return AssLayout.Render(script, events, at);
        }

        /// The file's subtitle track at the player's index; when its language disagrees with the player's, the first
        /// ASS track in the player's language.
        internal static MatroskaSubtitleTrack Pick(IReadOnlyList<MatroskaSubtitleTrack> tracks, int order, string language)
        {
            MatroskaSubtitleTrack atOrder = null;
            foreach (var t in tracks)
                if (t.Order == order) { atOrder = t; break; }
            var wanted = Languages.Normalize(language);
            bool Same(MatroskaSubtitleTrack t) => string.IsNullOrEmpty(wanted) || string.IsNullOrEmpty(t.Language) || Languages.Normalize(t.Language) == wanted;
            if (atOrder != null && Same(atOrder))
                return atOrder;
            foreach (var t in tracks)
                if (t.IsAss && !string.IsNullOrEmpty(wanted) && !string.IsNullOrEmpty(t.Language) && Languages.Normalize(t.Language) == wanted)
                    return t;
            return atOrder;
        }
    }
}
