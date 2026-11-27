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

/** A UiGlyphs glyph: the vector shape list as one path, stretched to the box and tinted with Fill. */
final class GlyphView extends NodeView {
    private final Paint paint = new Paint(Paint.ANTI_ALIAS_FLAG);
    private String name;
    private Path path;

    GlyphView(Context context) { super(context, MotionStage.KIND_GLYPH); }

    @Override
    void bind(int[] ints, int at, float[] floats, int fat, String text, boolean frameRtl) {
        name = text;
        path = Glyphs.path(text);
        paint.setColor((ints[at + 5] & MotionStage.FLAG_FILL) != 0 ? ints[at + 2] : 0xFFFFFFFF);
        invalidate();
    }

    @Override
    protected void onDraw(Canvas canvas) {
        int w = getWidth(), h = getHeight();
        if (path == null || w <= 0 || h <= 0)
            return;
        int save = canvas.save();
        canvas.scale(w / 24f, h / 24f);
        canvas.drawPath(path, paint);
        canvas.restoreToCount(save);
    }

    @Override
    String describe() { return "glyph " + name + (path == null ? " (unknown)" : ""); }
}
