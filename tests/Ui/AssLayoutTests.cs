using System.Linq;
using Ru7100.Core.Playback.Ass;
using Ru7100.Core.Ui;
using Xunit;

namespace Ru7100.Tests.Ui
{
    /// ASS scripts as authored: styles, placement, override tags and timing reach the subtitle layer as positioned runs.
    public class AssLayoutTests
    {
        private const string Header = @"[Script Info]
ScriptType: v4.00+
PlayResX: 1920
PlayResY: 1080
ScaledBorderAndShadow: yes
WrapStyle: 0

[V4+ Styles]
Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding
Style: Default,Roboto Medium,69,&H00FFFFFF,&H000000FF,&H00000000,&HA0000000,-1,0,0,0,100,100,0,0,1,3.6,1.5,2,120,120,60,1
Style: Sign,Arial,40,&H00FFDF5E,&H000000FF,&H00403000,&H00000000,0,-1,0,0,100,100,0,0,1,2,0,8,10,10,10,1
Style: Boxed,Arial,50,&H00FFFFFF,&H000000FF,&H80000000,&H00000000,0,0,0,0,100,100,0,0,3,4,0,2,10,10,40,1

[Events]
Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text
";

        private static AssEvent Block(string payload, long start = 1000, long duration = 3000) =>
            AssScript.ParseMatroskaBlock(payload, start, duration);

        [Fact]
        public void TheHeaderGivesResolutionAndStyles()
        {
            var script = AssScript.Parse(Header);
            Assert.Equal(1920, script.PlayResX);
            Assert.Equal(1080, script.PlayResY);
            var def = script.StyleFor("Default");
            Assert.Equal("Roboto Medium", def.FontName);
            Assert.True(def.Bold);
            Assert.Equal(3.6, def.OutlineWidth);
            Assert.Equal(0xA0000000u, def.Back);
            Assert.Equal(8, script.StyleFor("Sign").Alignment);
            Assert.Same(def, script.StyleFor("missing"));
        }

        [Fact]
        public void AMatroskaBlockKeepsCommasInItsText()
        {
            var e = Block("12,0,Default,Leon,0,0,0,,Just as Lord Leon said, we wait.");
            Assert.Equal(12, e.ReadOrder);
            Assert.Equal("Default", e.Style);
            Assert.Equal("Just as Lord Leon said, we wait.", e.Text);
            Assert.Equal(4000, e.EndMs);
        }

        [Fact]
        public void DialogueSitsAtTheBottomMarginInItsStyle()
        {
            var script = AssScript.Parse(Header);
            var lines = AssLayout.Render(script, new[] { Block("1,0,Default,,0,0,0,,Help them before you help us!") }, 2000);
            var line = Assert.Single(lines);
            Assert.Equal(UiAlign.Center, line.Align);
            Assert.Equal(120, line.X);
            Assert.Equal(1920 - 240, line.W);
            Assert.Equal(1080 - 60, line.Y + line.H);
            var run = Assert.Single(line.Runs);
            Assert.Equal("Help them before you help us!", run.Text);
            Assert.Equal("#FFFFFFFF", run.Color);
            Assert.Equal("#000000FF", run.OutlineColor);
            Assert.Equal(3.6, run.OutlineWidth);
            Assert.Equal("#0000005F", run.ShadowColor);
            Assert.True(run.Bold);
            Assert.Equal(52, run.FontSize);   // 69 / Roboto's 1.319 ems
        }

        [Fact]
        public void TheSignLineFromTheTvIsPlacedAndColouredNotPrintedAsCode()
        {
            // The cue AVPlay cut short on the RU7100 ("Snakefolk\n{\fs12\c&HFCFDFF&...") as the file really has it.
            var script = AssScript.Parse(Header);
            var e = Block("40,1,Sign,,0,0,0,,{\\an7\\pos(310,170)\\fs52\\c&HFCFDFF&\\fad(90,0)\\t(90,257,\\c&HFCFFDF&)\\3c&HFAFE7F&\\bord3}Snakefolk", 1000, 4000);
            var line = Assert.Single(AssLayout.Render(script, new[] { e }, 3000));
            Assert.Equal("Snakefolk", line.Text);
            Assert.DoesNotContain("\\", line.Runs.Single().Text);
            Assert.Equal(UiAlign.Start, line.Align);
            Assert.Equal(310, line.X);
            Assert.Equal(170, line.Y);
            var run = line.Runs.Single();
            Assert.Equal("#DFFFFCFF", run.Color);        // \t reached &HFCFFDF& (BGR)
            Assert.Equal("#7FFEFAFF", run.OutlineColor);
            Assert.Equal(3, run.OutlineWidth);
            Assert.Equal(47, run.FontSize);   // 52 / Arial's 1.117 ems
        }

        [Fact]
        public void FadesSetTheOpacityAndTransformsMoveColours()
        {
            var script = AssScript.Parse(Header);
            var e = Block("1,0,Default,,0,0,0,,{\\fad(200,400)\\t(0,1000,\\c&H0000FF&)}Red soon", 0, 2000);
            var early = AssLayout.Render(script, new[] { e }, 100).Single();
            Assert.Equal(0.5, early.Opacity, 2);
            Assert.True(early.Animated);
            var mid = AssLayout.Render(script, new[] { e }, 1000).Single();
            Assert.Equal(1, mid.Opacity, 2);
            Assert.Equal("#FF0000FF", mid.Runs.Single().Color);
            var late = AssLayout.Render(script, new[] { e }, 1900).Single();
            Assert.Equal(0.25, late.Opacity, 2);
        }

        [Fact]
        public void MoveInterpolatesThePosition()
        {
            var script = AssScript.Parse(Header);
            var e = Block("1,0,Sign,,0,0,0,,{\\an7\\move(100,100,300,500)}Sliding", 0, 1000);
            var half = AssLayout.Render(script, new[] { e }, 500).Single();
            Assert.Equal(200, half.X);
            Assert.Equal(300, half.Y);
        }

        [Fact]
        public void InlineTagsSplitRunsAndResetBringsTheStyleBack()
        {
            var script = AssScript.Parse(Header);
            var e = Block("1,0,Default,,0,0,0,,I {\\i1\\c&H00FFFF&}really{\\r} mean it\\Nfor sure");
            var runs = AssLayout.Render(script, new[] { e }, 1500).Single().Runs;
            Assert.Equal(new[] { "I ", "really", " mean it\nfor sure" }, runs.Select(r => r.Text).ToArray());
            Assert.True(runs[1].Italic);
            Assert.Equal("#FFFF00FF", runs[1].Color);
            Assert.False(runs[2].Italic);
            Assert.Equal("#FFFFFFFF", runs[2].Color);
        }

        [Fact]
        public void KaraokeShowsSungSyllablesInThePrimaryColour()
        {
            var script = AssScript.Parse(Header);
            var e = Block("1,0,Default,,0,0,0,,{\\k50}Ka{\\k50}ra{\\k50}oke", 0, 3000);
            var runs = AssLayout.Render(script, new[] { e }, 700).Single().Runs;
            Assert.Equal("#FFFFFFFF", runs[0].Color);   // started at 0
            Assert.Equal("#FFFFFFFF", runs[1].Color);   // started at 500
            Assert.Equal("#FF0000FF", runs[2].Color);   // starts at 1000: still the secondary colour
        }

        [Fact]
        public void TwoBottomLinesStackInsteadOfOverlapping()
        {
            var script = AssScript.Parse(Header);
            var first = Block("1,0,Default,,0,0,0,,First speaker", 0, 3000);
            var second = Block("2,0,Default,,0,0,0,,Second speaker", 500, 3000);
            var lines = AssLayout.Render(script, new[] { second, first }, 1000);
            var a = lines.Single(l => l.Text == "First speaker");
            var b = lines.Single(l => l.Text == "Second speaker");
            Assert.Equal(1080 - 60, a.Y + a.H);
            Assert.True(b.Y + b.H <= a.Y);
        }

        [Fact]
        public void BorderStyleThreeDrawsABoxInTheOutlineColour()
        {
            var script = AssScript.Parse(Header);
            var line = AssLayout.Render(script, new[] { Block("1,0,Boxed,,0,0,0,,Boxed line") }, 1500).Single();
            Assert.Equal("#0000007F", line.Fill);
            Assert.Null(line.Runs.Single().OutlineColor);
        }

        [Fact]
        public void ARectangleDrawingBecomesABoxAndCurvesAreSkipped()
        {
            var script = AssScript.Parse(Header);
            var rect = Block("1,0,Sign,,0,0,0,,{\\an7\\pos(100,200)\\p1\\c&H202020&}m 0 0 l 400 0 400 80 0 80{\\p0}");
            var box = AssLayout.Render(script, new[] { rect }, 1500).Single();
            Assert.True(box.IsBox);
            Assert.Equal(100, box.X);
            Assert.Equal(200, box.Y);
            Assert.Equal(400, box.W);
            Assert.Equal(80, box.H);
            Assert.Equal("#202020FF", box.Fill);
            var curve = Block("2,0,Sign,,0,0,0,,{\\p1}m 0 0 b 10 0 20 10 20 20{\\p0}");
            Assert.Empty(AssLayout.Render(script, new[] { curve }, 1500));
        }

        [Fact]
        public void ALineClippedAwayIsHidden()
        {
            var script = AssScript.Parse(Header);
            var e = Block("1,0,Sign,,0,0,0,,{\\an7\\pos(100,100)\\clip(1500,900,1600,1000)}Hidden");
            Assert.Empty(AssLayout.Render(script, new[] { e }, 1500));
        }

        [Fact]
        public void ASmallerScriptIsScaledToTheScreen()
        {
            var script = AssScript.Parse(Header.Replace("PlayResX: 1920", "PlayResX: 640").Replace("PlayResY: 1080", "PlayResY: 360"));
            var line = AssLayout.Render(script, new[] { Block("1,0,Sign,,0,0,0,,{\\an7\\pos(100,50)}Scaled") }, 1500).Single();
            Assert.Equal(300, line.X);
            Assert.Equal(150, line.Y);
            Assert.Equal(107, line.Runs.Single().FontSize);   // 40 x 3 / Arial's 1.117 ems
            Assert.Equal(6, line.Runs.Single().OutlineWidth);
        }

        [Fact]
        public void LinesOutsideTheirTimeAreNotDrawn()
        {
            var script = AssScript.Parse(Header);
            var e = Block("1,0,Default,,0,0,0,,Later", 5000, 1000);
            Assert.Empty(AssLayout.Render(script, new[] { e }, 4999));
            Assert.Single(AssLayout.Render(script, new[] { e }, 5000));
            Assert.Empty(AssLayout.Render(script, new[] { e }, 6000));
        }

        [Fact]
        public void AWholeFileParsesItsDialogue()
        {
            var script = AssScript.Parse(Header + "Dialogue: 0,0:00:01.50,0:00:03.00,Default,,0,0,0,,Hello, there\nComment: 0,0:00:01.50,0:00:03.00,Default,,0,0,0,,not shown\n");
            var e = Assert.Single(script.Events);
            Assert.Equal(1500, e.StartMs);
            Assert.Equal(3000, e.EndMs);
            Assert.Equal("Hello, there", e.Text);
        }
    }
}
