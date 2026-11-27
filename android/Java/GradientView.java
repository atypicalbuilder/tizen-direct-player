package org.dudi.direct.ui;

import android.content.Context;
import android.graphics.Bitmap;
import android.graphics.Canvas;
import android.graphics.LinearGradient;
import android.graphics.Matrix;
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

/** A real two-colour gradient Fill -> Color, top to bottom or left to right, clipped to the radius (preview semantics). */
final class GradientView extends NodeView {
    private final Paint paint = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final RectF rect = new RectF();
    private final Matrix scale = new Matrix();
    private LinearGradient shader;
    private int from, to, radius;
    private boolean vertical = true;
    private int shaderW = -1, shaderH = -1;

    GradientView(Context context) { super(context, MotionStage.KIND_GRADIENT); }

    @Override
    void bind(int[] ints, int at, float[] floats, int fat, String text, boolean frameRtl) {
        from = ints[at + 2];
        to = ints[at + 3];
        vertical = (ints[at + 5] & MotionStage.FLAG_VERTICAL) != 0;
        radius = ints[at + 8];
        // One unit-length shader per content change, stretched to the live size with its local matrix, so a gradient
        // whose box glides allocates nothing per frame.
        shader = vertical ? new LinearGradient(0, 0, 0, 1, from, to, Shader.TileMode.CLAMP)
                : new LinearGradient(0, 0, 1, 0, from, to, Shader.TileMode.CLAMP);
        shaderW = -1;
        invalidate();
    }

    @Override
    protected void onDraw(Canvas canvas) {
        int w = getWidth(), h = getHeight();
        if (w <= 0 || h <= 0)
            return;
        if (shader == null)
            return;
        if (w != shaderW || h != shaderH) {
            if (vertical) scale.setScale(1, h);
            else scale.setScale(w, 1);
            shader.setLocalMatrix(scale);
            paint.setShader(shader);   // set again: the paint picks up the new local matrix
            shaderW = w;
            shaderH = h;
        }
        float r = effectiveRadius(radius, w, h);
        if (r <= 0) canvas.drawRect(0, 0, w, h, paint);
        else {
            rect.set(0, 0, w, h);
            canvas.drawRoundRect(rect, r, r, paint);
        }
    }

    @Override
    String describe() { return "gradient " + (vertical ? "v" : "h") + " #" + Integer.toHexString(from) + "->#" + Integer.toHexString(to); }
}
