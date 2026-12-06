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

/** A picture: cover (CropX/CropY) or contain (opaque-part fit, bottom/right anchors), tinted by Fill, clipped to the radius. */
final class ImageNodeView extends NodeView {
    private final Paint paint = new Paint(Paint.ANTI_ALIAS_FLAG | Paint.FILTER_BITMAP_FLAG);
    private final RectF dst = new RectF();
    String url;
    Bitmap bitmap;
    int radius;
    private int ox, oy, ow, oh;
    private boolean contain, anchorBottom, anchorRight;
    private int tint;
    private float cropX = 0.5f, cropY = 0.5f;

    ImageNodeView(Context context) { super(context, MotionStage.KIND_IMAGE); }

    @Override
    void bind(int[] ints, int at, float[] floats, int fat, String text, boolean frameRtl) {
        int flags = ints[at + 5];
        if (!text.equals(url)) {
            url = text;
            bitmap = null;   // shown again once the new picture arrives (as on the TV)
        }
        // Fill tints any picture (multiply), as on the TV.
        boolean tint = (flags & MotionStage.FLAG_FILL) != 0;
        if (!tint)
            paint.setColorFilter(null);
        else if (paint.getColorFilter() == null || this.tint != ints[at + 2]) {
            this.tint = ints[at + 2];
            paint.setColorFilter(new PorterDuffColorFilter(this.tint, PorterDuff.Mode.MULTIPLY));
        }
        contain = (flags & MotionStage.FLAG_CONTAIN) != 0;
        anchorBottom = (flags & MotionStage.FLAG_ANCHOR_BOTTOM) != 0;
        anchorRight = (flags & MotionStage.FLAG_ANCHOR_RIGHT) != 0;
        cropX = floats[fat];
        cropY = floats[fat + 1];
        int r = ints[at + 8];
        if (r != radius || getOutlineProvider() == null && r != 0) {
            radius = r;
            setOutlineProvider(r != 0 ? ROUNDED : null);
            setClipToOutline(r != 0);
            invalidateOutline();
        }
        invalidate();
    }

    void setBitmap(Bitmap value, int x, int y, int w, int h) {
        bitmap = value;
        ox = x;
        oy = y;
        ow = w;
        oh = h;
        invalidate();
    }

    @Override
    void reset() {
        super.reset();
        url = null;
        bitmap = null;
    }

    @Override
    protected void onDraw(Canvas canvas) {
        Bitmap b = bitmap;
        int w = getWidth(), h = getHeight();
        if (b == null || w <= 0 || h <= 0)
            return;
        int iw = b.getWidth(), ih = b.getHeight();
        if (iw <= 0 || ih <= 0)
            return;
        if (contain) {
            ImageFit.fit(0, 0, w, h, iw, ih, ox, oy, ow, oh, anchorBottom, anchorRight, dst);
        } else {
            double scale = Math.max((double) w / iw, (double) h / ih);
            long fw = Math.round(iw * scale), fh = Math.round(ih * scale);
            long dx = Math.round((w - fw) * (double) cropX), dy = Math.round((h - fh) * (double) cropY);
            dst.set(dx, dy, dx + fw, dy + fh);
        }
        canvas.drawBitmap(b, null, dst, paint);
    }

    @Override
    String describe() {
        return "image " + (bitmap == null ? "pending" : "pixels " + bitmap.getWidth() + "x" + bitmap.getHeight()) + " " + url;
    }
}
