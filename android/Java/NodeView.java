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
 * One UiNode on the stage. Content is bound only when the node's content signature changes (MotionStage.bindContent);
 * geometry and opacity come from the motion engine. Opacity is the view's alpha, which multiplies into every draw
 * (hasOverlappingRendering = false: no offscreen layer per fading node).
 */
abstract class NodeView extends View {
    final int kind;
    int key = -1;
    long hash;
    int childIndex = -1;

    NodeView(Context context, int kind) {
        super(context);
        this.kind = kind;
        setOutlineProvider(null);   // no elevation shadows; clipping views set their own provider
    }

    static NodeView create(Context context, int kind) {
        switch (kind) {
            case MotionStage.KIND_BOX: return new BoxView(context);
            case MotionStage.KIND_TEXT: return new TextNodeView(context);
            case MotionStage.KIND_IMAGE: return new ImageNodeView(context);
            case MotionStage.KIND_GRADIENT: return new GradientView(context);
            case MotionStage.KIND_GLYPH: return new GlyphView(context);
            case MotionStage.KIND_SHADOW: return new ShadowView(context);
            default: return new TrailerSlotView(context);
        }
    }

    /** Applies a content record (MotionStage.CONTENT_INTS at `at`, CONTENT_FLOATS at `fat`). */
    abstract void bind(int[] ints, int at, float[] floats, int fat, String text, boolean frameRtl);

    /** Back to the pool: drop content (pictures go with it) and motion state. */
    void reset() {
        hash = 0;
        key = -1;
        setTranslationX(0);
        setTranslationY(0);
        setAlpha(1);
        setClipBounds(null);
    }

    String describe() { return getClass().getSimpleName(); }

    @Override
    public boolean hasOverlappingRendering() { return false; }

    /** UiNode.EffectiveRadius at the live size: -1 (pill) is half the smaller side; never more than that. */
    static float effectiveRadius(int radius, int w, int h) {
        int max = Math.max(0, Math.min(w, h) / 2);
        return radius < 0 ? max : Math.min(radius, max);
    }

    /** Rounded clip for pictures and gradients, rebuilt by the framework when the view's size changes. */
    static final ViewOutlineProvider ROUNDED = new ViewOutlineProvider() {
        @Override
        public void getOutline(View view, Outline outline) {
            int r = view instanceof ImageNodeView ? ((ImageNodeView) view).radius : 0;
            outline.setRoundRect(0, 0, view.getWidth(), view.getHeight(), effectiveRadius(r, view.getWidth(), view.getHeight()));
        }
    };

}
