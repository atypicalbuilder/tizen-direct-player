using System;
using Ru7100.Core.Ui;

namespace Ru7100.TvUi
{
    internal static class NuiPicture
    {
        // A row key names a slot. DALi's Ready event identifies only the ImageView,
        // so the same native view must never own two different remote pictures.
        internal static bool Remote(string url) =>
            !string.IsNullOrEmpty(url) && !url.StartsWith("file://", StringComparison.Ordinal)
            && !UiGlyphs.IsGlyph(url, out _) && !UiGlyphs.IsShadow(url, out _, out _);

        internal static bool Replace(string bound, string requested) =>
            bound != requested && (Remote(bound) || Remote(requested));

        // Black bars cover the video plane's see-through margins around a letterboxed or pillarboxed picture.
        // Overlap the picture edge by 1 logical px (after ceiling any fractional margin) so neither odd video
        // heights nor 1080p->4K alpha upscaling ever expose a 1 px seam of the TV launcher underneath.
        internal static bool Letterbox(
            int videoW, int videoH, int screenW, int screenH,
            out int ax, out int ay, out int aw, out int ah,
            out int bx, out int by, out int bw, out int bh)
        {
            ax = ay = aw = ah = bx = by = bw = bh = 0;
            if (videoW <= 0 || videoH <= 0 || screenW <= 0 || screenH <= 0)
                return false;
            var scale = Math.Min((double)screenW / videoW, (double)screenH / videoH);
            var marginY = (screenH - videoH * scale) / 2.0;
            var marginX = (screenW - videoW * scale) / 2.0;
            if (marginY >= 0.5)
            {
                var bar = Math.Min(screenH / 2, (int)Math.Ceiling(marginY - 1e-6) + 1);
                ax = 0; ay = 0; aw = screenW; ah = bar;
                bx = 0; by = screenH - bar; bw = screenW; bh = bar;
                return true;
            }
            if (marginX >= 0.5)
            {
                var bar = Math.Min(screenW / 2, (int)Math.Ceiling(marginX - 1e-6) + 1);
                ax = 0; ay = 0; aw = bar; ah = screenH;
                bx = screenW - bar; by = 0; bw = bar; bh = screenH;
                return true;
            }
            return false;
        }
    }
}
