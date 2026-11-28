using Ru7100.Core.Playback;
using Xunit;

namespace Ru7100.Tests.Playback
{
    /// Cue text from the TV's player arrives raw (an embedded ASS track keeps its styling codes); the subtitle layer
    /// draws plain lines only.
    public class SubtitleCueTextTests
    {
        [Theory]
        [InlineData("Just as Lord Leon said,\r", "Just as Lord Leon said,")]
        [InlineData("First line\r\nSecond line\r", "First line\nSecond line")]
        [InlineData("{\\an8\\pos(960,80)}Snakefolk", "Snakefolk")]
        [InlineData("Snakefolk\n{\\fs12\\c&HFCFDFF&\\fad(90,0)\\t(90,257,\\c&HFCFFDF&)\\4c&HFAFE7F&\\t(90,257,\\3c", "Snakefolk")]
        [InlineData("I {\\i1}really{\\i0} mean it", "I really mean it")]
        [InlineData("Top line\\NBottom line", "Top line\nBottom line")]
        [InlineData("Wait\\hfor it", "Wait for it")]
        [InlineData("<i>Whispering</i>", "Whispering")]
        [InlineData("{\\p1}m 0 0 l 100 0 100 100 0 100{\\p0}", "")]
        [InlineData("Sign{\\p1}m 0 0 l 10 0{\\p0} text", "Sign text")]
        [InlineData("   \r\n  ", "")]
        [InlineData("Plain line", "Plain line")]
        public void LeavesOnlyTheWordsToShow(string raw, string shown)
        {
            Assert.Equal(shown, SubtitleText.CleanCue(raw));
        }

        [Fact]
        public void NullIsEmpty() => Assert.Equal("", SubtitleText.CleanCue(null));
    }
}
