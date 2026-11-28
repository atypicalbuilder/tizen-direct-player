using System.Collections.Generic;
using System.Linq;
using Ru7100.Core.Ui;
using Xunit;

namespace Ru7100.Tests.Ui
{
    /// Shared rich text rules (UiRichText) and the static HTML stage (UiHtml.RenderStage, /snapshot.html), which paints
    /// runs the way the preview page does.
    public class RichTextTests
    {
        /// Right-to-left sample text: English led by RLM (a strong right-to-left character), as the pseudo right-to-left
        /// language pack in the direction tests does.
        private const string R = "\u200F";

        private static UiNode Rich(string text, params UiTextRun[] runs) =>
            new UiNode { Key = "sub", Kind = UiNodeKind.Text, X = 320, Y = 860, W = 1280, H = 140, Text = text, Runs = new List<UiTextRun>(runs) };

        [Fact]
        public void PiecesCutRunsAtTheirLineBreaks()
        {
            var runs = new List<UiTextRun>
            {
                new UiTextRun { Text = "one " },
                new UiTextRun { Text = "" },
                new UiTextRun { Text = "two\r\nthree\n" },
                new UiTextRun { Text = "four" }
            };
            var pieces = UiRichText.Pieces(runs);
            Assert.Equal(new[] { "0:one :0", "2:two:0", "2:three:1", "2::2", "3:four:2" },
                pieces.Select(p => p.Run + ":" + runs[p.Run].Text.Substring(p.Start, p.End - p.Start) + ":" + p.Line));
            Assert.Equal(3, UiRichText.LineCount(pieces));
        }

        [Fact]
        public void PerLineDirectionReadsTheWholeLineAcrossRuns()
        {
            var n = Rich("- " + R + "peace\n123 abc\n...",
                new UiTextRun { Text = "- " }, new UiTextRun { Text = R + "peace\n123 " }, new UiTextRun { Text = "abc\n..." });
            n.TextDir = UiTextDir.PerLine;
            n.Rtl = true;   // what the mirror pass resolves from Text; a line with no strong letter falls back to it
            Assert.Equal(new[] { true, false, true }, UiRichText.LineRtl(n, UiRichText.Pieces(n.Runs)));
            n.TextDir = UiTextDir.Auto;
            n.Rtl = false;
            Assert.Equal(new[] { false, false, false }, UiRichText.LineRtl(n, UiRichText.Pieces(n.Runs)));
        }

        [Fact]
        public void InvisibleOutlinesAndShadowsCountAsNone()
        {
            Assert.False(UiRichText.HasOutline(new UiTextRun { OutlineColor = "#00000000", OutlineWidth = 3 }));
            Assert.False(UiRichText.HasOutline(new UiTextRun { OutlineColor = null, OutlineWidth = 3 }));
            Assert.False(UiRichText.HasShadow(new UiTextRun { ShadowColor = "#000000FF", ShadowDepth = 0 }));
            Assert.True(UiRichText.HasShadow(new UiTextRun { ShadowColor = "#000000", ShadowDepth = 1 }));
        }

        [Fact]
        public void SnapshotHtmlDrawsRunsAsStyledSpans()
        {
            var frame = new UiFrame();
            var n = Rich("Hello & you\n" + R + "peace",
                new UiTextRun { Text = "Hello ", FontSize = 48, OutlineColor = "#000000FF", OutlineWidth = 3, ShadowColor = "#00000080", ShadowDepth = 1.5 },
                new UiTextRun { Text = "& you\n" + R + "peace", FontSize = 48, Color = "#00FFFFCC", Italic = true, Underline = true, Blur = 2, OutlineColor = "#000000FF", OutlineWidth = 1 });
            n.Align = UiAlign.Center;
            n.Fill = "#00000080";
            n.Wrap = true;
            n.TextDir = UiTextDir.PerLine;
            frame.Nodes.Add(n);
            var html = UiHtml.RenderStage(frame);
            Assert.Contains("font-size:48px;text-align:center;line-height:1.45;unicode-bidi:plaintext;white-space:pre-wrap;overflow:hidden;\">", html);
            const string line = "<span dir=\"auto\" style=\"background:rgba(0,0,0,0.502);padding:2px 12px;box-decoration-break:clone;-webkit-box-decoration-break:clone;\">";
            Assert.Contains(line + "<span style=\"font-size:48px;color:rgba(255,255,255,1);font-weight:400;font-style:normal;-webkit-text-stroke:6px rgba(0,0,0,1);paint-order:stroke fill;"
                + "text-shadow:1.5px 1.5px 0px rgba(0,0,0,0.502);\">Hello </span>"
                + "<span style=\"font-size:48px;color:rgba(0,255,255,0.8);font-weight:400;font-style:italic;text-decoration:underline;-webkit-text-stroke:2px rgba(0,0,0,1);"
                + "paint-order:stroke fill;text-shadow:0 0 2px rgba(0,0,0,1);\">&amp; you</span></span><br>" + line, html);
            Assert.Contains(R + "peace</span></span></div>", html);
            Assert.DoesNotContain("ellipsis", html);
            Assert.DoesNotContain("line-clamp", html);
        }

        [Fact]
        public void SnapshotHtmlCentresUnwrappedRunsAsABlock()
        {
            var frame = new UiFrame();
            var n = Rich("EXIT\nNOW", new UiTextRun { Text = "EXIT\nNOW", FontSize = 36, Bold = true, Strike = true });
            frame.Nodes.Add(n);
            var html = UiHtml.RenderStage(frame);
            Assert.Contains("white-space:pre;overflow:hidden;display:flex;flex-direction:column;justify-content:center;\"><div style=\"width:100%\"><span>", html);
            Assert.Contains("font-weight:700;font-style:normal;text-decoration:line-through;\">EXIT</span></span><br><span>", html);
        }

        [Fact]
        public void PlainTextWithEmptyRunsStaysPlainInTheSnapshot()
        {
            var frame = new UiFrame();
            frame.Text("a", 0, 0, 400, 40, "Hello", 32);
            var plain = UiHtml.RenderStage(frame);
            frame.Nodes[0].Runs = new List<UiTextRun>();
            Assert.Equal(plain, UiHtml.RenderStage(frame));
        }
    }
}
