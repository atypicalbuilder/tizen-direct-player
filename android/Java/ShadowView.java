package org.dudi.direct.ui;

import android.content.Context;
import android.graphics.Bitmap;
import android.graphics.Canvas;
import android.graphics.LinearGradient;
import android.graphics.Outline;
import android.graphics.Paint;
import android.graphics.Path;
import android.graphics.PorterDuff;
import android.graphics.PorterDuffColorFilter;
import android.graphics.Rect;
import android.graphics.RectF;
import android.graphics.Shader;
import android.graphics.Typeface;
import android.text.Layout;
import android.text.SpannableStringBuilder;
import android.text.StaticLayout;
import android.text.TextDirectionHeuristic;
import android.text.TextDirectionHeuristics;
import android.text.TextPaint;
import android.text.TextUtils;
import android.view.View;
import android.view.ViewOutlineProvider;

/**
 * A soft shadow (UiGlyphs.Shadow): an alpha 9-slice of a rounded box inset by `spread`, falling off with
 * UiGlyphs.ShadowAlpha, tinted by Fill. The centre slices may have zero size (the intro glow is a 0x0 box).
 */
final class ShadowView extends NodeView {
    private final Paint paint = new Paint(Paint.ANTI_ALIAS_FLAG | Paint.FILTER_BITMAP_FLAG);
    private final Rect src = new Rect();
    private final RectF dst = new RectF();
    private int radius, spread;
    private Bitmap alpha;

    ShadowView(Context context) { super(context, MotionStage.KIND_SHADOW); }

    @Override
    void bind(int[] ints, int at, float[] floats, int fat, String text, boolean frameRtl) {
        // "shadow:r:s"
        int a = text.indexOf(':'), b = text.indexOf(':', a + 1);
        try {
            radius = Integer.parseInt(text.substring(a + 1, b));
            spread = Integer.parseInt(text.substring(b + 1));
            alpha = Shadows.get(radius, spread);
        } catch (RuntimeException e) {
            alpha = null;
        }
        paint.setColor((ints[at + 5] & MotionStage.FLAG_FILL) != 0 ? ints[at + 2] : 0x8C000000);
        invalidate();
    }

    @Override
    protected void onDraw(Canvas canvas) {
        Bitmap bmp = alpha;
        int w = getWidth(), h = getHeight();
        if (bmp == null || w <= 0 || h <= 0)
            return;
        int border = radius + spread, size = bmp.getWidth();
        float cw = Math.min(border, w / 2f), ch = Math.min(border, h / 2f);
        int[] sx = { 0, border, size - border, size };
        int[] sy = sx;
        float[] dx = { 0, cw, w - cw, w };
        float[] dy = { 0, ch, h - ch, h };
        for (int row = 0; row < 3; row++)
            for (int col = 0; col < 3; col++) {
                if (dx[col + 1] - dx[col] <= 0 || dy[row + 1] - dy[row] <= 0 || sx[col + 1] - sx[col] <= 0 || sy[row + 1] - sy[row] <= 0)
                    continue;
                src.set(sx[col], sy[row], sx[col + 1], sy[row + 1]);
                dst.set(dx[col], dy[row], dx[col + 1], dy[row + 1]);
                canvas.drawBitmap(bmp, src, dst, paint);
            }
    }

    @Override
    String describe() { return "shadow r" + radius + " s" + spread; }
}
