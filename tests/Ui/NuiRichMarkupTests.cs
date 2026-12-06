using System.Collections.Generic;
using Ru7100.Core.Ui;
using Ru7100.TvUi;
using Xunit;

namespace Ru7100.Tests.Ui
{
    public sealed class NuiRichMarkupTests
    {
        private static UiNode RichNode(params UiTextRun[] runs) => new UiNode
        {
            Kind = UiNodeKind.Text,
            Wrap = true,
            Align = UiAlign.Center,
            TextDir = UiTextDir.PerLine,
            Runs = new List<UiTextRun>(runs),
        };

        [Fact]
        public void SingleRunNeedsNoInlineTagsAndEscapesXml()
        {
            var node = RichNode(new UiTextRun { Text = "Tom & Jerry <3>", FontSize = 48, Color = "#FFFFFFFF" });
            Assert.Equal("Tom &amp; Jerry &lt;3&gt;", NuiRichMarkup.Markup(node));
        }

        [Fact]
        public void MultiRunEmitsColorFontUnderlineAndStrikeOverridesInReverseCloseOrder()
        {
            var node = RichNode(
                new UiTextRun { Text = "Normal ", FontSize = 40, Color = "#FFFFFFFF" },
                new UiTextRun { Text = "Alert", FontSize = 60, Color = "#FF2200CC", Bold = true, Italic = true, Underline = true, Strike = true },
                new UiTextRun { Text = " end", FontSize = 40, Color = "#FFFFFFFF" }
            );
            var markup = NuiRichMarkup.Markup(node, pointsPerPixel: 0.75);
            Assert.Equal(
                "Normal <color value='0xCCFF2200'><font size='45' weight='bold' slant='italic'><u><s>Alert</s></u></font></color> end",
                markup);
        }

        [Fact]
        public void AllUnderlinedRunsSkipInlineUnderlineTags()
        {
            var node = RichNode(
                new UiTextRun { Text = "One ", FontSize = 40, Color = "#FFFFFFFF", Underline = true },
                new UiTextRun { Text = "Two", FontSize = 40, Color = "#FFFF00FF", Underline = true }
            );
            Assert.True(NuiRichMarkup.AllUnderlined(node.Runs));
            Assert.Equal("One <color value='0xFFFFFF00'>Two</color>", NuiRichMarkup.Markup(node));
        }

        [Fact]
        public void PerLineBidiWrapsHebrewLineAcrossRunsOnly()
        {
            var node = RichNode(
                new UiTextRun { Text = "שלום ", FontSize = 44, Color = "#FFFFFFFF" },
                new UiTextRun { Text = "עולם\nHello world", FontSize = 44, Color = "#FFB23EFF" }
            );
            var markup = NuiRichMarkup.Markup(node);
            Assert.Equal("\u200Fשלום <color value='0xFFFFB23E'>עולם\u200F\nHello world</color>", markup);
        }

        [Fact]
        public void DaliHexConvertsRgbaToArgb()
        {
            Assert.Equal("0x80112233", NuiRichMarkup.DaliHex("#11223380"));
            Assert.Equal("0xFF112233", NuiRichMarkup.DaliHex("#112233"));
            Assert.Equal("0xFFFFFFFF", NuiRichMarkup.DaliHex(null));
        }

        [Fact]
        public void PrimaryOutlineAndShadowPickFirstVisibleEffect()
        {
            var runs = new[]
            {
                new UiTextRun { Text = "a", OutlineWidth = 2, OutlineColor = "#00000000", ShadowDepth = 0 },
                new UiTextRun { Text = "b", OutlineWidth = 3, OutlineColor = "#112233FF", ShadowDepth = 2, ShadowColor = "#000000AA" },
            };
            Assert.Same(runs[1], NuiRichMarkup.PrimaryOutline(runs));
            Assert.Same(runs[1], NuiRichMarkup.PrimaryShadow(runs));
        }
    }
}
