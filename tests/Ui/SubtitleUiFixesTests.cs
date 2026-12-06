using System.Linq;
using Ru7100.Core;
using Ru7100.Core.Ui;
using Xunit;

namespace Ru7100.Tests.Ui
{
    /// The subtitle layer's box and the subtitle menu's labels.
    public class SubtitleUiFixesTests
    {
        [Fact]
        public void TheSubtitleBoxIsSizedAtTheTvLineHeightAndNeverGlides()
        {
            var h = new UiHarness();
            h.StartEpisode();
            h.Player.Settings.UpdateSubtitleStyle(s => s.Size = SubtitleStyle.MaxSize);
            // Long cues at the largest size: a box sized at 1.35 lines cut the fifth wrapped line to "…".
            var checkedFive = false;
            for (var words = 1; words <= 60; words++)
            {
                h.Player.Snapshot.SubtitleText = string.Join(" ", Enumerable.Repeat("word", words));
                h.Shell.Tick();
                var node = UiLayout.Build(h.Shell).Nodes.Single(n => n.Key == "subtitle");
                Assert.Equal(0, node.MoveMs);
                Assert.True(node.Y >= UiScale.SafeTop);
                var lines = UiFormat.LinesIn(node.H, node.FontSize);
                checkedFive |= lines >= 5;
                Assert.Equal(node.Text, UiFormat.ClampLines(node.Text, node.W, node.FontSize, lines));
            }
            Assert.True(checkedFive);
        }

        [Fact]
        public void SubtitleMenuNamesTheLanguageOnce()
        {
            Assert.Equal("Hebrew · matches your file (add-on)",
                PlayerViewModel.ChoiceLabel(new SubtitleOption { Language = "heb", Label = "Hebrew · matches your file", External = true }));
            Assert.Equal("Hebrew 2 (add-on)", PlayerViewModel.ChoiceLabel(new SubtitleOption { Language = "heb", Label = "Hebrew 2", External = true }));
            Assert.Equal("English · SDH", PlayerViewModel.ChoiceLabel(new SubtitleOption { Language = "eng", Label = "English · SDH" }));
            Assert.Equal("English · Commentary", PlayerViewModel.ChoiceLabel(new SubtitleOption { Language = "eng", Label = "Commentary" }));
            Assert.Equal("English", PlayerViewModel.ChoiceLabel(new SubtitleOption { Language = "eng", Label = "English" }));
            Assert.Equal("English", PlayerViewModel.ChoiceLabel(new SubtitleOption { Language = "eng" }));
        }

        [Fact]
        public void ABomIsNotRightToLeft()
        {
            Assert.False(UiFormat.IsRtl("﻿Hello"));
            Assert.True(UiFormat.IsRtl("﻿שלום"));
            Assert.True(UiFormat.IsRtl("ﻼ"));
        }

        [Fact]
        public void ABareCarriageReturnSplitsLines()
        {
            Assert.Equal(new[] { "one", "two", "three" }, UiFormat.Lines("one\rtwo\r\nthree\r").ToArray());
        }
    }
}
