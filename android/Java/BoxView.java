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

final class BoxView extends NodeView {
    private final Paint fill = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final Paint stroke = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final RectF rect = new RectF();
    private int radius;
    private boolean hasFill, hasStroke;

    BoxView(Context context) {
        super(context, MotionStage.KIND_BOX);
        stroke.setStyle(Paint.Style.STROKE);
        stroke.setStrokeWidth(2);
    }

    @Override
    void bind(int[] ints, int at, float[] floats, int fat, String text, boolean frameRtl) {
        int flags = ints[at + 5];
        hasFill = (flags & MotionStage.FLAG_FILL) != 0;
        hasStroke = (flags & MotionStage.FLAG_STROKE) != 0;
        fill.setColor(ints[at + 2]);
        stroke.setColor(ints[at + 4]);
        radius = ints[at + 8];
        invalidate();
    }

    @Override
    protected void onDraw(Canvas canvas) {
        int w = getWidth(), h = getHeight();
        if (w <= 0 || h <= 0)
            return;
        float r = effectiveRadius(radius, w, h);
        if (hasFill) {
            if (r <= 0) canvas.drawRect(0, 0, w, h, fill);
            else {
                rect.set(0, 0, w, h);
                canvas.drawRoundRect(rect, r, r, fill);
            }
        }
        if (hasStroke) {
            rect.set(1, 1, w - 1, h - 1);
            canvas.drawRoundRect(rect, Math.max(0, r - 1), Math.max(0, r - 1), stroke);
        }
    }

    @Override
    String describe() { return "box #" + Integer.toHexString(fill.getColor()) + " r" + radius; }
}
