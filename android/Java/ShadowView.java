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
    // 9-slice edges, reused by every draw (the view redraws each frame while its box grows).
    private final int[] sx = new int[4];
    private final float[] dx = new float[4], dy = new float[4];
    private int radius, spread;
    private boolean parsed;
    private Bitmap alpha;
    /** Re-asks for the image once a worker has built it, if this view still shows the same shadow. */
    private final Runnable onShadowReady = new Runnable() {
        @Override
        public void run() {
            if (alpha != null || !parsed)
                return;
            Bitmap built = Shadows.request(radius, spread, null);
            if (built != null) {
                alpha = built;
                invalidate();
            }
        }
    };

    ShadowView(Context context) { super(context, MotionStage.KIND_SHADOW); }

    @Override
    void bind(int[] ints, int at, float[] floats, int fat, String text, boolean frameRtl) {
        // "shadow:r:s"
        int a = text.indexOf(':'), b = text.indexOf(':', a + 1);
        try {
            radius = Integer.parseInt(text.substring(a + 1, b));
            spread = Integer.parseInt(text.substring(b + 1));
            parsed = true;
            alpha = Shadows.request(radius, spread, onShadowReady);
        } catch (RuntimeException e) {
            parsed = false;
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
        sx[0] = 0; sx[1] = border; sx[2] = size - border; sx[3] = size;
        int[] sy = sx;
        dx[0] = 0; dx[1] = cw; dx[2] = w - cw; dx[3] = w;
        dy[0] = 0; dy[1] = ch; dy[2] = h - ch; dy[3] = h;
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
