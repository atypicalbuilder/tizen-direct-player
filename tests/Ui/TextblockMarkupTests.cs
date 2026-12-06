using System.Collections.Generic;
using Ru7100.Core.Ui;
using Ru7100.TvUi;
using Xunit;

namespace Ru7100.Tests.Ui
{
    /// The Samsung painter's Evas textblock markup (probe/Tizen/Ui/TextblockMarkup.cs). Plain nodes are pinned to the
    /// markup the TV has always been given; rich nodes (UiNode.Runs, styled subtitles) get one span per run.
    public class TextblockMarkupTests
    {
        private const string Rle = "\u200F\u202B", Pdf = "\u202C\u200F";

        /// Right-to-left sample text: English led by RLM (a strong right-to-left character), as the pseudo right-to-left
        /// language pack in the direction tests does.
        private const string R = "\u200F";

        private static UiNode Text(string text, int size = 32, string color = "#FFFFFF") =>
            new UiNode { Kind = UiNodeKind.Text, Text = text, FontSize = size, Color = color };

        // ---- plain nodes: byte for byte what the painter produced before rich text ----

        [Fact]
        public void PlainBoldTitle()
        {
            var n = Text("Home", 48);
            n.Bold = true;
            Assert.Equal("<align=left><font_size=48><font_weight=Bold><color=#FFFFFFFF>Home</color></font_weight></font_size></align>", TextblockMarkup.Markup(n));
        }

        [Fact]
        public void PlainStrokedNumeral()
        {
            var n = Text("1", 200, "#0B0E14");
            n.Align = UiAlign.Center;
            n.Stroke = "#7E8794";
            Assert.Equal("<align=center><font_size=200><color=#0B0E14FF><style=soft_outline outline_color=#7E8794FF>1</style></color></font_size></align>", TextblockMarkup.Markup(n));
        }

        [Fact]
        public void PlainSubtitleWithOutlineBackingAndPerLineDirection()
        {
            var n = Text("It's \"Tom\" & <you>\n" + R + "peace, world!", 42);
            n.Align = UiAlign.Center;
            n.Outline = true;
            n.Fill = "#00000080";
            n.TextDir = UiTextDir.PerLine;
            n.Wrap = true;
            Assert.Equal(
                "<align=center><font_size=42><color=#FFFFFFFF><style=outline_soft_shadow outline_color=#000000FF shadow_color=#000000C0>"
                + "<backing=on backing_color=#00000080>It&#39;s &quot;Tom&quot; &amp; &lt;you&gt;<br>" + Rle + R + "peace, world!" + Pdf
                + "</backing></style></color></font_size></align>",
                TextblockMarkup.Markup(n));
        }

        [Fact]
        public void PlainRightToLeftNodeWrapsEveryNonEmptyLine()
        {
            var n = Text("abc\r\n\r\n" + R + "peace", 34, "#A9B1BDCC");
            n.Align = UiAlign.End;
            n.Rtl = true;
            Assert.Equal("<align=right><font_size=34><color=#A9B1BDCC>" + Rle + "abc" + Pdf + "<br><br>" + Rle + R + "peace" + Pdf + "</color></font_size></align>",
                TextblockMarkup.Markup(n));
        }

        [Fact]
        public void PlainNullTextAndColour()
        {
            var n = Text(null, 28, null);
            Assert.Equal("<align=left><font_size=28><color=#FFFFFFFF></color></font_size></align>", TextblockMarkup.Markup(n));
        }
        // ---- rich nodes (UiNode.Runs) ----

        private static UiNode Rich(string text, params UiTextRun[] runs) =>
            new UiNode { Kind = UiNodeKind.Text, Text = text, Runs = new List<UiTextRun>(runs) };

        private static UiTextRun Dialogue(string text, string color = "#FFFFFFFF") => new UiTextRun
        {
            Text = text, FontSize = 48, Color = color, OutlineColor = "#000000FF", OutlineWidth = 3, ShadowColor = "#00000080", ShadowDepth = 1.5
        };

        [Fact]
        public void RichDialogueLineWithOutlineShadowItalicAlphaRtlAndBacking()
        {
            var italic = Dialogue("world & you\n" + R + "peace", "#00FFFFCC");
            italic.Italic = true;
            var n = Rich("Hello, world & you\n" + R + "peace", Dialogue("Hello, "), italic);
            n.Align = UiAlign.Center;
            n.Fill = "#00000080";
            n.Wrap = true;
            n.TextDir = UiTextDir.PerLine;
            Assert.Equal(
                "<align=center><font_size=48><backing=on backing_color=#00000080>"
                + "<font_size=48><color=#FFFFFFFF><style=outline_soft_shadow outline_color=#000000FF shadow_color=#00000080>Hello, </style></color></font_size>"
                + "<font_size=48><color=#00FFFFCC><font_style=Italic><style=outline_soft_shadow outline_color=#000000FF shadow_color=#00000080>"
                + "world &amp; you<br>" + Rle + R + "peace" + Pdf + "</style></font_style></color></font_size>"
                + "</backing></font_size></align>",
                TextblockMarkup.Markup(n));
        }

        [Fact]
        public void RichLineDirectionComesFromTheWholeLineAcrossRuns()
        {
            // The first line starts in one run and ends in the next: one embedding from its first to its last letter,
            // closed before the break; the second line is Latin and stays as it is.
            var n = Rich(R + "peace world\nabc",
                new UiTextRun { Text = R + "peace ", FontSize = 40, Bold = true },
                new UiTextRun { Text = "world\nabc", FontSize = 40, Color = "#FFFF00FF", Underline = true, Strike = true });
            n.TextDir = UiTextDir.PerLine;
            Assert.Equal(
                "<align=left><font_size=40>"
                + "<font_size=40><color=#FFFFFFFF><font_weight=Bold>" + Rle + R + "peace </font_weight></color></font_size>"
                + "<font_size=40><color=#FFFF00FF><underline=on underline_color=#FFFF00FF><strikethrough=on strikethrough_color=#FFFF00FF>"
                + "world" + Pdf + "<br>abc</strikethrough></underline></color></font_size>"
                + "</font_size></align>",
                TextblockMarkup.Markup(n));
        }

        [Fact]
        public void RichRightToLeftNodeEmbedsEveryLineAndBreaksStayInTheirRun()
        {
            var n = Rich("abc\n\nxyz",
                new UiTextRun { Text = "abc\n", FontSize = 30 },
                new UiTextRun { Text = "", FontSize = 99 },   // no text: no span
                new UiTextRun { Text = "\r\nxyz", FontSize = 60 });
            n.Rtl = true;
            n.Align = UiAlign.End;
            Assert.Equal(
                "<align=right><font_size=30>"
                + "<font_size=30><color=#FFFFFFFF>" + Rle + "abc" + Pdf + "<br></color></font_size>"
                + "<font_size=60><color=#FFFFFFFF><br>" + Rle + "xyz" + Pdf + "</color></font_size>"
                + "</font_size></align>",
                TextblockMarkup.Markup(n));
        }

        [Fact]
        public void RichSignWithAShadowOnlyAndAnInvisibleOutline()
        {
            var n = Rich("EXIT", new UiTextRun
            {
                Text = "EXIT", FontSize = 36, Color = "#00FFFFFF", OutlineColor = "#FF000000", OutlineWidth = 4, ShadowColor = "#000000FF", ShadowDepth = 4, Blur = 1
            });
            Assert.Equal("<align=left><font_size=36><font_size=36><color=#00FFFFFF><style=far_soft_shadow shadow_color=#000000FF>EXIT</style></color></font_size></font_size></align>",
                TextblockMarkup.Markup(n));
        }

        [Fact]
        public void EmptyRunsDrawThePlainText()
        {
            var plain = Text("Hello", 42);
            var empty = Text("Hello", 42);
            empty.Runs = new List<UiTextRun>();
            Assert.Equal(TextblockMarkup.Markup(plain), TextblockMarkup.Markup(empty));
        }

        [Theory]
        [InlineData(0, 0, 0, null)]
        [InlineData(0, 0, 2, null)]
        [InlineData(1, 0, 0, "outline")]
        [InlineData(1.5, 0, 0.5, "soft_outline")]
        [InlineData(3, 0, 0, "soft_outline")]
        [InlineData(0, 1, 0, "shadow")]
        [InlineData(0, 2, 1, "soft_shadow")]
        [InlineData(0, 3, 0, "far_shadow")]
        [InlineData(0, 4, 2, "far_soft_shadow")]
        [InlineData(1, 1, 0, "outline_shadow")]
        [InlineData(1, 2, 0, "outline_soft_shadow")]
        [InlineData(3, 1.5, 0, "outline_soft_shadow")]
        [InlineData(1, 1, 1, "outline_soft_shadow")]
        public void EffectStyleMapping(double outline, double shadow, double blur, string expected)
        {
            var run = new UiTextRun { OutlineColor = "#000000FF", OutlineWidth = outline, ShadowColor = "#000000C0", ShadowDepth = shadow, Blur = blur };
            Assert.Equal(expected, TextblockMarkup.EffectStyle(run));
        }
    }
}
