package org.dudi.direct.ui;

import android.content.Context;
import android.graphics.Outline;
import android.view.View;
import android.view.ViewGroup;
import android.view.ViewOutlineProvider;

/**
 * The trailer's video on the stage: a black frame (letterbox bars) holding the video view (a TextureView), which is
 * fitted inside at the video's aspect ratio, centred, never stretched. The stage places the frame at the Trailer
 * node's rect and z-position; the trailer player fades its alpha. Corners follow the node's radius.
 */
public final class VideoFrame extends ViewGroup {
    private float aspect;
    private int radius;

    public VideoFrame(Context context) {
        super(context);
        setBackgroundColor(0xFF000000);
        setOutlineProvider(new ViewOutlineProvider() {
            @Override
            public void getOutline(View view, Outline outline) {
                outline.setRoundRect(0, 0, view.getWidth(), view.getHeight(), NodeView.effectiveRadius(radius, view.getWidth(), view.getHeight()));
            }
        });
        setClipToOutline(true);
    }

    /** Width / height of the picture (pixel aspect applied); 0 = fill the frame. */
    public void setVideoAspect(float value) {
        if (aspect == value)
            return;
        aspect = value;
        placeChild(getWidth(), getHeight());
    }

    void setCornerRadius(int value) {
        if (radius == value)
            return;
        radius = value;
        invalidateOutline();
    }

    @Override
    protected void onMeasure(int widthMeasureSpec, int heightMeasureSpec) {
        setMeasuredDimension(MeasureSpec.getSize(widthMeasureSpec), MeasureSpec.getSize(heightMeasureSpec));
    }

    @Override
    protected void onLayout(boolean changed, int l, int t, int r, int b) {
        placeChild(r - l, b - t);
    }

    private void placeChild(int w, int h) {
        if (getChildCount() == 0 || w <= 0 || h <= 0)
            return;
        View child = getChildAt(0);
        int cw = w, ch = h;
        if (aspect > 0) {
            ch = Math.round(w / aspect);
            if (ch > h) {
                ch = h;
                cw = Math.round(h * aspect);
            }
        }
        int x = (w - cw) / 2, y = (h - ch) / 2;
        if (child.getLeft() != x || child.getTop() != y || child.getWidth() != cw || child.getHeight() != ch) {
            child.measure(MeasureSpec.makeMeasureSpec(cw, MeasureSpec.EXACTLY), MeasureSpec.makeMeasureSpec(ch, MeasureSpec.EXACTLY));
            child.layout(x, y, x + cw, y + ch);
        }
    }
}
