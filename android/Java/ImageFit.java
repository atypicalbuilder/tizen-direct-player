package org.dudi.direct.ui;

import android.graphics.Bitmap;
import android.graphics.Paint;
import android.graphics.Path;

import java.nio.ByteBuffer;
import java.util.HashMap;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

/** ImageTrim.Fit (core/Ui/ImageTrim.cs), plus AnchorRight: the fitted opaque part hugs the box's right edge. */
final class ImageFit {
    private ImageFit() { }

    static void fit(int boxX, int boxY, int boxW, int boxH, int imageW, int imageH, int ox, int oy, int ow, int oh,
                    boolean anchorBottom, boolean anchorRight, android.graphics.RectF out) {
        if (ow <= 0 || oh <= 0) {
            ox = 0;
            oy = 0;
            ow = imageW;
            oh = imageH;
        }
        double scale = Math.min((double) boxW / ow, (double) boxH / oh);
        long w = Math.round(imageW * scale);
        long h = Math.round(imageH * scale);
        double visibleW = ow * scale;
        long x = anchorRight ? Math.round(boxX + boxW - visibleW - ox * scale) : boxX - Math.round(ox * scale);
        double visibleH = oh * scale;
        double top = anchorBottom ? boxY + boxH - visibleH : boxY + (boxH - visibleH) / 2;
        long y = Math.round(top - oy * scale);
        out.set(x, y, x + w, y + h);
    }
}
