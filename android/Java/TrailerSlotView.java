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

/** The Trailer node's place in the stack; the video itself is the stage's video frame. Draws nothing. */
final class TrailerSlotView extends NodeView {
    int radius;

    TrailerSlotView(Context context) {
        super(context, MotionStage.KIND_TRAILER);
        setWillNotDraw(true);
    }

    @Override
    void bind(int[] ints, int at, float[] floats, int fat, String text, boolean frameRtl) {
        radius = ints[at + 8];
    }

    @Override
    String describe() { return "trailer"; }
}
