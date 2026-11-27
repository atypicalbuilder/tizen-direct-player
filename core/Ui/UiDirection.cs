using System.Collections.Generic;

namespace Ru7100.Core.Ui
{
    /// The mirror pass. Layouts are authored left to right (start = left); UiLayout.Build ends with Apply, which
    /// resolves every text node's paragraph direction and, for a right-to-left UI, maps the frame to physical positions:
    ///   Flip (default): x' = 1920 - x - w; text Start/End swap; horizontal gradients swap ends; Contain images hug the
    ///     right; left/right chevrons swap; SlideLeft enters become SlideRight.
    ///   Rigid: nodes of one MirrorGroup move as a block (its declared bounds, else the members' extent) and keep their
    ///     inner order: media timelines and watch-progress bars keep tape direction, the wordmark keeps its spelling.
    ///   None: stays put (debug overlays).
    /// Picture content is never mirrored (CropX stays). Left-to-right frames only get their text directions resolved,
    /// with no allocation.
    public static class UiDirection
    {
        public static void Apply(UiFrame frame, bool rtl)
        {
            frame.Rtl = rtl;
            var nodes = frame.Nodes;
            for (var i = 0; i < nodes.Count; i++)
            {
                var n = nodes[i];
                if (n.Kind == UiNodeKind.Text)
                    n.Rtl = UiBidi.Resolve(n.Text, n.TextDir, rtl);
            }
            if (!rtl)
                return;

            Dictionary<string, (int Min, int Max)> groups = null;
            for (var i = 0; i < nodes.Count; i++)
            {
                var n = nodes[i];
                if (n.Mirror != UiMirror.Rigid || n.MirrorGroup == null)
                    continue;
                groups = groups ?? new Dictionary<string, (int Min, int Max)>();
                if (frame.GroupBounds != null && frame.GroupBounds.TryGetValue(n.MirrorGroup, out var declared))
                    groups[n.MirrorGroup] = declared;
                else
                    groups[n.MirrorGroup] = groups.TryGetValue(n.MirrorGroup, out var g)
                        ? (System.Math.Min(g.Min, n.X), System.Math.Max(g.Max, n.X + n.W))
                        : (n.X, n.X + n.W);
            }

            for (var i = 0; i < nodes.Count; i++)
            {
                var n = nodes[i];
                if (n.Mirror == UiMirror.None)
                    continue;
                if (n.Mirror == UiMirror.Rigid)
                {
                    if (n.MirrorGroup != null && groups != null && groups.TryGetValue(n.MirrorGroup, out var g))
                        n.X += UiFrame.Width - g.Max - g.Min;   // block [min, max] -> [W - max, W - min]
                    else
                        n.X = UiFrame.Width - n.X - n.W;        // a lone rigid node moves like a block of one
                    continue;
                }
                n.X = UiFrame.Width - n.X - n.W;
                switch (n.Kind)
                {
                    case UiNodeKind.Text:
                        if (n.Align == UiAlign.Start) n.Align = UiAlign.End;
                        else if (n.Align == UiAlign.End) n.Align = UiAlign.Start;
                        break;
                    case UiNodeKind.Gradient:
                        if (!n.Vertical)
                        {
                            var start = n.Fill;
                            n.Fill = n.Color;
                            n.Color = start;
                        }
                        break;
                    case UiNodeKind.Image:
                        if (n.Contain)
                            n.AnchorRight = !n.AnchorRight;
                        if (UiGlyphs.IsGlyph(n.ImageUrl, out var glyph))
                        {
                            var mirrored = UiGlyphs.MirrorName(glyph);
                            if (!ReferenceEquals(mirrored, glyph))
                                n.ImageUrl = UiGlyphs.Url(mirrored);
                        }
                        break;
                }
                if (n.Enter == UiEnter.SlideLeft) n.Enter = UiEnter.SlideRight;
                else if (n.Enter == UiEnter.SlideRight) n.Enter = UiEnter.SlideLeft;
            }
        }

        /// Tags nodes added since `start` as one rigid block named `group` (bounds: their extent, or declare them with
        /// UiFrame.DeclareMirrorGroup). Returns the frame for chaining.
        public static void Rigid(UiFrame frame, int start, string group)
        {
            for (var i = start; i < frame.Nodes.Count; i++)
            {
                frame.Nodes[i].Mirror = UiMirror.Rigid;
                frame.Nodes[i].MirrorGroup = group;
            }
        }

        /// Sets the paragraph direction of text nodes added since `start` (clocks and numbers: Ltr).
        public static void TextDir(UiFrame frame, int start, UiTextDir dir)
        {
            for (var i = start; i < frame.Nodes.Count; i++)
                if (frame.Nodes[i].Kind == UiNodeKind.Text)
                    frame.Nodes[i].TextDir = dir;
        }
    }
}
