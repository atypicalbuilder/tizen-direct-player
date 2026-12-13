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
    }
}
