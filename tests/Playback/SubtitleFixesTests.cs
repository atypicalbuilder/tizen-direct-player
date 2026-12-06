using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Ru7100.Core.Playback;
using Xunit;

namespace Ru7100.Tests.Playback
{
    /// Subtitle text as the TV draws it: decoding, cleaning, parsing, overlapping cues, and Hebrew files written for
    /// left-to-right players.
    public class SubtitleFixesTests
    {
        // ---------------- decoding ----------------

        [Fact]
        public void Windows1255HebrewDecodesToHebrew()
        {
            // "1\n00:00:01,000 --> 00:00:02,000\nשלום, עולם.\n" in Windows-1255 (not valid UTF-8).
            var head = Encoding.ASCII.GetBytes("1\n00:00:01,000 --> 00:00:02,000\n");
            var hebrew = new byte[] { 0xF9, 0xEC, 0xE5, 0xED, (byte)',', (byte)' ', 0xF2, 0xE5, 0xEC, 0xED, (byte)'.', (byte)'\n' };
            var text = HttpSubtitleLoader.DecodeText(head.Concat(hebrew).ToArray());
            Assert.Contains("שלום, עולם.", text);
        }

        [Fact]
        public void Windows1255TableMatchesTheCodePage()
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var reference = Encoding.GetEncoding(1255);
            var mismatches = new List<string>();
            for (var b = 0x80; b <= 0xFF; b++)
            {
                var expected = reference.GetString(new[] { (byte)b });
                var actual = HttpSubtitleLoader.DecodeWindows1255(new[] { (byte)b });
                // Bytes the code page leaves undefined: .NET gives C1 controls or private-use characters, the table U+FFFD.
                var undefined = expected.Length == 1 && (expected[0] < '\u00A0' && expected[0] >= '\u0080' || expected[0] == '?' || expected[0] == '\uFFFD'
                    || expected[0] >= '\uE000' && expected[0] <= '\uF8FF');
                if (undefined ? actual != "\uFFFD" : actual != expected)
                    mismatches.Add($"0x{b:X2}: table U+{(int)actual[0]:X4}, code page U+{(int)expected[0]:X4}");
            }
            Assert.Empty(mismatches);
        }

        [Fact]
        public void Latin1FrenchStaysLatin1()
        {
            var bytes = Encoding.GetEncoding("ISO-8859-1").GetBytes("1\n00:00:01,000 --> 00:00:02,000\nCafé à côté, très élégant.\n");
            Assert.Contains("Café à côté, très élégant.", HttpSubtitleLoader.DecodeText(bytes));
        }

        // ---------------- cleaning ----------------

        [Fact]
        public void CleanCueRemovesWhatTheTvWouldDrawAsAReplacementBox()
        {
            Assert.Equal("Hello\nWorld", SubtitleText.CleanCue("Hello\r\nWorld\r"));
            Assert.Equal("Hello\nWorld", SubtitleText.CleanCue("Hello\rWorld"));
            Assert.Equal("a b", SubtitleText.CleanCue("a\u200B \uFEFFb\u0007"));
            Assert.Equal("שלום", SubtitleText.CleanCue("\u2067שלום\u2069\u061C"));
            Assert.Equal("Tom & Jerry \"quoted\" it's a b", SubtitleText.CleanCue("Tom &amp; Jerry &quot;quoted&quot; it&#39;s a&nbsp;b"));
            Assert.Equal("Top line\nNext line", SubtitleText.CleanCue("{\\an8}<i>Top line</i>\\NNext\\hline"));
            Assert.Equal("I <3 you", SubtitleText.CleanCue("I &lt;3 you"));
            // Bidi marks EFL draws as nothing stay: they carry the file's direction.
            Assert.Equal("\u200Fשלום.\u200F", SubtitleText.CleanCue("\u200Fשלום.\u200F"));
            Assert.Equal("", SubtitleText.CleanCue(" \r\n \u200B "));
        }

        // ---------------- parsing ----------------

        [Fact]
        public void DoubleCarriageReturnFilesStillParse()
        {
            var text = new SubtitleText("1\r\r\n00:00:01,000 --> 00:00:02,000\r\r\nFirst\r\r\n\r\r\n2\r\r\n00:00:03,000 --> 00:00:04,000\r\r\nSecond\r\r\n");
            Assert.Equal(2, text.Count);
            Assert.Equal("First", text.At(1500).Text);
            Assert.Equal("Second", text.At(3500).Text);
        }

        [Fact]
        public void FilesWithoutBlankLinesKeepEachCueSeparate()
        {
            var text = new SubtitleText("1\n00:00:01,000 --> 00:00:02,000\nFirst\n2\n00:00:03,000 --> 00:00:04,000\nSecond line\n42\n3\n00:00:05,000 --> 00:00:06,000\nThird\n");
            Assert.Equal(3, text.Count);
            Assert.Equal("First", text.At(1500).Text);
            Assert.Equal("Second line\n42", text.At(3500).Text);
            Assert.Equal("Third", text.At(5500).Text);
        }

        [Fact]
        public void TimingWithoutSpacesAndShortFractionsParse()
        {
            var text = new SubtitleText("1\n00:00:01,5-->00:00:02,75\nShort\n\n2\n00:00:03.000 -->00:00:04.000 align:start\nVtt\n");
            Assert.Equal(2, text.Count);
            Assert.Equal(new long[] { 1500, 3000 }, text.Starts.ToArray());
            Assert.Equal("Short", text.At(2700).Text);
            Assert.Equal("Vtt", text.At(3999).Text);
        }

        [Fact]
        public void EntitiesInFilesAreDecoded()
        {
            var text = new SubtitleText("1\n00:00:01,000 --> 00:00:02,000\n<b>Fish &amp; chips</b>\n");
            Assert.Equal("Fish & chips", text.At(1000).Text);
        }

        // ---------------- overlapping cues ----------------

        [Fact]
        public void OverlappingCuesShowTogether()
        {
            var text = new SubtitleText(
                "1\n00:00:01,000 --> 00:00:30,000\nSIGN\n\n" +
                "2\n00:00:02,000 --> 00:00:03,000\nA\n\n3\n00:00:04,000 --> 00:00:05,000\nB\n\n4\n00:00:06,000 --> 00:00:07,000\nC\n\n" +
                "5\n00:00:08,000 --> 00:00:09,000\nD\n\n6\n00:00:10,000 --> 00:00:11,000\nE\n\n" +
                "7\n00:00:40,000 --> 00:00:42,000\nOne\n\n8\n00:00:40,000 --> 00:00:42,000\nTwo\n");
            Assert.Equal("SIGN", text.At(1500).Text);
            Assert.Equal("SIGN\nA", text.At(2500).Text);
            Assert.Equal("SIGN", text.At(3500).Text);
            Assert.Equal("SIGN\nE", text.At(10500).Text);
            Assert.Equal("SIGN", text.At(20000).Text);   // the long cue after four shorter ones
            Assert.Null(text.At(35000));
            Assert.Equal("One\nTwo", text.At(41000).Text);   // simultaneous cues
            Assert.Equal(8, text.Count);
        }

        [Fact]
        public void CuesStartingTogetherHandOverToTheNextOne()
        {
            var text = new SubtitleText("1\n00:00:01,000 --> 00:00:03,080\nOne\n\n2\n00:00:01,000 --> 00:00:03,080\nTwo\n\n3\n00:00:03,000 --> 00:00:05,000\nNext\n");
            Assert.Equal("One\nTwo", text.At(2000).Text);
            Assert.Equal("Next", text.At(3040).Text);
        }

        [Fact]
        public void SmallOverlapsHandOverWithoutStacking()
        {
            var text = new SubtitleText("1\n00:00:01,000 --> 00:00:03,080\nFirst\n\n2\n00:00:03,000 --> 00:00:05,000\nSecond\n");
            Assert.Equal("First", text.At(2990).Text);
            Assert.Equal("Second", text.At(3040).Text);
        }

        [Fact]
        public void ThePumpEmitsOncePerChangeWithStackedCues()
        {
            var text = new SubtitleText("1\n00:00:01,000 --> 00:00:10,000\nSIGN\n\n2\n00:00:02,000 --> 00:00:04,000\nA\n");
            var pump = new SubtitleCuePump();
            var seen = new List<string>();
            pump.CueChanged += (_, cue) => seen.Add(cue.Text);
            pump.SetSource(text);
            for (var at = 0L; at <= 11000; at += 250)
                pump.Update(at);
            Assert.Equal(new[] { "SIGN", "SIGN\nA", "SIGN", "" }, seen);
        }

        // ---------------- Hebrew files written for left-to-right players ----------------

        private static string Srt(params string[] lines)
        {
            var b = new StringBuilder();
            for (var i = 0; i < lines.Length; i++)
                b.Append(i + 1).Append("\r\n00:")
                    .Append((i / 60).ToString("00")).Append(':').Append((i % 60).ToString("00")).Append(",000 --> 00:")
                    .Append((i / 60).ToString("00")).Append(':').Append((i % 60).ToString("00")).Append(",900\r\n")
                    .Append(lines[i]).Append("\r\n\r\n");
            return b.ToString();
        }

        private static readonly string[] LeftToRightLines =
        {
            ".שמי הוא דני", "?למה באת", ",אני גר ברחוב הרצל 12", "...ואז", "!היי", ".תודה-", "?מה -", ".\"זה שלי\"",
            ":הכלים הם", "!?באמת", "(בשקט)", "!Team מצוות Sub", "? איך הולך", ".כן", ".לא", "?איפה", ".בסדר", "Episode 1",
            "נחנקה, כנראה.", "\"אני ילד אמיתי.\"", "בשלב זה תפסנו שלושה...",
        };

        [Fact]
        public void LeftToRightPlayerFilesAreTurnedIntoLogicalOrder()
        {
            var text = new SubtitleText(Srt(LeftToRightLines));
            string At(int i) => text.At(i * 1000 + 100).Text;
            Assert.Equal("שמי הוא דני.", At(0));
            Assert.Equal("למה באת?", At(1));
            Assert.Equal("אני גר ברחוב הרצל 12,", At(2));
            Assert.Equal("ואז...", At(3));
            Assert.Equal("היי!", At(4));
            Assert.Equal("-תודה.", At(5));
            Assert.Equal("- מה?", At(6));
            Assert.Equal("\"זה שלי\".", At(7));
            Assert.Equal("הכלים הם:", At(8));
            Assert.Equal("באמת?!", At(9));
            Assert.Equal("(בשקט)", At(10));
            Assert.Equal("!Team מצוות Sub", At(11));   // starts with a Latin word: left as it is
            Assert.Equal("איך הולך ?", At(12));
            Assert.Equal("Episode 1", At(17));
            // Lines the author already wrote in logical order stay; a trailing "..." is the file's continuation mark.
            Assert.Equal("נחנקה, כנראה.", At(18));
            Assert.Equal("\"אני ילד אמיתי.\"", At(19));
            Assert.Equal("...בשלב זה תפסנו שלושה", At(20));
        }

        [Fact]
        public void LogicalOrderHebrewFilesAreLeftAlone()
        {
            var lines = new[]
            {
                "שמי הוא דני.", "למה באת?", "...ואז הוא אמר", "היי!", "- תודה.", "\"זה שלי\".", "הכלים הם:", "באמת?!",
                "כן.", "לא.", "איפה?", "בסדר.", "מר כהן, תאר את...", "...את מה שקרה.", "טוב.",
            };
            var text = new SubtitleText(Srt(lines));
            for (var i = 0; i < lines.Length; i++)
                Assert.Equal(lines[i], text.At(i * 1000 + 100).Text);
        }

        [Fact]
        public void AFewPunctuationFirstLinesDoNotMakeALeftToRightFile()
        {
            Assert.False(SubtitleRtl.IsLeftToRightFile(new[] { ".אחת", "?שתיים", "שלוש.", "ארבע", "חמש" }));
            Assert.False(SubtitleRtl.IsLeftToRightFile(new[] { "Hello.", ".Hi", "?What" }));
        }

        // ---------------- release names and track titles ----------------

        [Fact]
        public void SeveralLanguageTagsAfterTheGroupAreAllStripped()
        {
            Assert.Equal("NTb", ReleaseInfo.Parse("Show.S01E01.720p.AMZN.WEB-DL-NTb.eng.HI.srt").Group);
            Assert.Equal("NTb", ReleaseInfo.Parse("Show.S01E01.720p.AMZN.WEB-DL-NTb.heb.srt").Group);
            Assert.Equal("RARBG", ReleaseInfo.Parse("Show.S01E01.1080p.BluRay.x265-RARBG.mp4").Group);
        }

        [Fact]
        public void TrackTitlesNameTheirLanguage()
        {
            Assert.Equal("eng", Languages.FromTitle("English SDH"));
            Assert.Equal("spa", Languages.FromTitle("Spanish (Latin America)"));
            Assert.Null(Languages.FromTitle("Commentary"));
        }
    }
}
