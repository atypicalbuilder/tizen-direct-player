namespace Ru7100.Core.Playback.Matroska
{
    /// A subtitle track listed in a Matroska file's Tracks element.
    public sealed class MatroskaSubtitleTrack
    {
        internal MatroskaSubtitleTrack(int number, int order, string codecId, string language, string languageBcp47, string name,
            bool isDefault, bool isForced, string header)
        {
            Number = number;
            Order = order;
            CodecId = codecId ?? "";
            Language = language;
            LanguageBcp47 = languageBcp47;
            Name = name;
            IsDefault = isDefault;
            IsForced = isForced;
            Header = header;
            IsAss = IsAssCodec(CodecId);
            IsSrt = CodecId == "S_TEXT/UTF8";
        }

        /// The Matroska TrackNumber that blocks refer to.
        public int Number { get; }
        /// 0-based position among all subtitle tracks in file order, bitmap ones included (the player's embedded subtitle index).
        public int Order { get; }
        /// The Matroska CodecID, such as S_TEXT/ASS or S_TEXT/UTF8.
        public string CodecId { get; }
        /// The Language element (ISO 639-2), "eng" when the file leaves it out.
        public string Language { get; }
        /// The LanguageBCP47 element, which overrides Language when present; null when absent.
        public string LanguageBcp47 { get; }
        /// The track name, or null.
        public string Name { get; }
        /// FlagDefault (true when the file leaves it out, as the spec says).
        public bool IsDefault { get; }
        /// FlagForced.
        public bool IsForced { get; }
        /// CodecPrivate as text for text codecs: for ASS/SSA the [Script Info], [V4+ Styles] and [Events] Format header. Null otherwise.
        public string Header { get; }
        /// An ASS or SSA track (S_TEXT/ASS, S_TEXT/SSA, S_ASS, S_SSA); its block text is the raw ASS event without start and end.
        public bool IsAss { get; }
        /// A plain text (SRT) track, S_TEXT/UTF8.
        public bool IsSrt { get; }

        internal static bool IsAssCodec(string codecId) =>
            codecId == "S_TEXT/ASS" || codecId == "S_TEXT/SSA" || codecId == "S_ASS" || codecId == "S_SSA";

        public override string ToString() => $"#{Number} order {Order} {CodecId} {LanguageBcp47 ?? Language} \"{Name}\"";
    }

    /// One subtitle block (an ASS event or an SRT cue) read from the file.
    public sealed class MatroskaSubtitleBlock
    {
        internal MatroskaSubtitleBlock(int track, long startMs, long durationMs, string text)
        {
            Track = track;
            StartMs = startMs;
            DurationMs = durationMs;
            Text = text;
        }

        /// The TrackNumber of its track.
        public int Track { get; }
        /// Start on the file's timeline in milliseconds.
        public long StartMs { get; }
        /// Duration in milliseconds from BlockDuration; query results fill in a block that had none (see MatroskaSubtitleScanner.Blocks).
        public long DurationMs { get; }
        /// UTF-8 payload with carriage returns removed. ASS: "ReadOrder,Layer,Style,Name,MarginL,MarginR,MarginV,Effect,Text".
        public string Text { get; }

        public override string ToString() => $"#{Track} {StartMs}+{DurationMs} {Text}";
    }
}
