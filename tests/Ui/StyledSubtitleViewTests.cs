using System.Linq;
using Ru7100.Core.Playback.Matroska;
using Ru7100.Core.Ui;
using Ru7100.Tests.Playback.Matroska;
using Xunit;

namespace Ru7100.Tests.Ui
{
    /// The chosen embedded track, read from the file's bytes, comes out as positioned styled lines (and the player's
    /// stripped cue is not needed).
    public class StyledSubtitleViewTests
    {
        private const string Header = "[Script Info]\nScriptType: v4.00+\nPlayResX: 1920\nPlayResY: 1080\n\n[V4+ Styles]\n" +
            "Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding\n" +
            "Style: Default,Arial,60,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,3,0,2,60,60,60,1\n\n" +
            "[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n";

        // Video track 1, an SRT track (2, order 0) and an ASS track (3, order 1); one cluster at 0 ms.
        private static MatroskaSubtitleScanner Scanned()
        {
            var tracks = MkvWriter.Master(MkvWriter.Tracks,
                MkvWriter.Master(MkvWriter.TrackEntry, MkvWriter.UInt(MkvWriter.TrackNumber, 1), MkvWriter.UInt(MkvWriter.TrackType, 1),
                    MkvWriter.Text(MkvWriter.CodecId, "V_MPEG4/ISO/AVC")),
                MkvWriter.Master(MkvWriter.TrackEntry, MkvWriter.UInt(MkvWriter.TrackNumber, 2), MkvWriter.UInt(MkvWriter.TrackType, 0x11),
                    MkvWriter.Text(MkvWriter.CodecId, "S_TEXT/UTF8"), MkvWriter.Text(MkvWriter.Language, "spa")),
                MkvWriter.Master(MkvWriter.TrackEntry, MkvWriter.UInt(MkvWriter.TrackNumber, 3), MkvWriter.UInt(MkvWriter.TrackType, 0x11),
                    MkvWriter.Text(MkvWriter.CodecId, "S_TEXT/ASS"), MkvWriter.Text(MkvWriter.Language, "eng"),
                    MkvWriter.Element(MkvWriter.CodecPrivate, MkvWriter.Utf8(Header))));
            var cluster = MkvWriter.Master(MkvWriter.Cluster, MkvWriter.UInt(MkvWriter.Timestamp, 0),
                MkvWriter.SimpleBlock(1, 0, new byte[3000]),
                MkvWriter.BlockGroup(2, 100, MkvWriter.Utf8("Hola"), 2000),
                MkvWriter.BlockGroup(3, 500, MkvWriter.Utf8("1,0,Default,,0,0,0,,{\\an7\\pos(100,200)\\c&H00FFFF&}Snakefolk"), 3000),
                MkvWriter.BlockGroup(3, 600, MkvWriter.Utf8("2,0,Default,,0,0,0,,Help them before you help us!"), 2000));
            var file = MkvWriter.Concat(MkvWriter.Master(MkvWriter.EbmlHeader, MkvWriter.Text(MkvWriter.DocType, "matroska")),
                MkvWriter.Master(MkvWriter.Segment, MkvWriter.Master(MkvWriter.Info, MkvWriter.UInt(MkvWriter.TimestampScale, 1000000)), tracks, cluster));
            var scanner = new MatroskaSubtitleScanner();
            for (var at = 0; at < file.Length; at += 1000)
                scanner.Feed(at, file, at, System.Math.Min(1000, file.Length - at));
            return scanner;
        }

        [Fact]
        public void TheAssTrackAtThePlayersIndexComesOutPlacedAndColoured()
        {
            var view = new StyledSubtitleView();
            var lines = view.Lines(Scanned(), 1, "eng", 1000, 0);
            Assert.Equal(2, lines.Count);
            var sign = lines.Single(l => l.Text == "Snakefolk");
            Assert.Equal(100, sign.X);
            Assert.Equal(200, sign.Y);
            Assert.Equal("#FFFF00FF", sign.Runs.Single().Color);
            var dialogue = lines.Single(l => l.Text == "Help them before you help us!");
            Assert.True(dialogue.RaisesWithOverlay);
        }

        [Fact]
        public void APlainTrackOrNoHeaderYetLeavesThePlayersCue()
        {
            var view = new StyledSubtitleView();
            Assert.Null(view.Lines(Scanned(), 0, "spa", 1000, 0));   // SRT: drawn as before
            Assert.Null(view.Lines(new MatroskaSubtitleScanner(), 1, "eng", 1000, 0));
            Assert.Null(view.Lines(null, 1, "eng", 1000, 0));
        }

        [Fact]
        public void TheViewersOffsetShiftsTheLines()
        {
            var view = new StyledSubtitleView();
            Assert.Empty(view.Lines(Scanned(), 1, "eng", 3800, 0));
            Assert.Single(view.Lines(Scanned(), 1, "eng", 3800, 1000));   // shown 1 s later: the sign is still up at 3.8 s
        }

        [Fact]
        public void ALanguageMismatchFindsTheAssTrackInThePlayersLanguage()
        {
            var view = new StyledSubtitleView();
            Assert.Equal(2, view.Lines(Scanned(), 0, "en", 1000, 0).Count);
        }
    }
}
