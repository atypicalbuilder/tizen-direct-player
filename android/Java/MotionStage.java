package org.dudi.direct.ui;

import android.content.Context;
import android.graphics.Bitmap;
import android.graphics.Canvas;
import android.graphics.Rect;
import android.view.Choreographer;
import android.view.View;
import android.view.ViewGroup;
import android.view.ViewParent;
import android.view.ViewTreeObserver;

import java.util.ArrayList;
import java.util.HashMap;

/**
 * The Android UI stage: a 1920x1080 view group scaled to its parent, holding one child view per UiNode key. The C#
 * host hands it a target frame (one packed call per layout change); the stage animates on the UI thread's
 * Choreographer with MotionCore (a port of UiAnimator), so no managed code runs per frame. Constant-size tracks move
 * by translation and alpha only (RenderNode properties, no redraw); tracks whose size changes are laid out again each
 * frame (cover crop, contain fit, radius and 9-slice shadows follow the live size); text is laid out once at its
 * target size and anchored and clipped while its box animates. Views are pooled per kind (INVISIBLE, never removed
 * during motion); stacking follows the frame order through getChildDrawingOrder.
 */
public final class MotionStage extends ViewGroup {
    /** Called on the UI thread. onAnimatingChanged comes at most once per transition; the others are posted. */
    public interface Listener {
        void onAnimatingChanged(boolean animating);
        /** The watched trailer key's track left the stage (after its exit fade, or at once). */
        void onTrailerGone(int key);
        /** The first frame after armFirstDraw() is being drawn. */
        void onFirstDraw();
    }

    public static final int STAGE_W = 1920, STAGE_H = 1080;

    // Node kinds (packed by the host): UiNodeKind order, then glyph and shadow images.
    public static final int KIND_BOX = 0, KIND_TEXT = 1, KIND_IMAGE = 2, KIND_TRAILER = 3, KIND_GRADIENT = 4, KIND_GLYPH = 5, KIND_SHADOW = 6;
    static final int KINDS = 7;

    /** Motion record per node (MotionCore.NODE_INTS): x, y, w, h, enter, moveMs, enterMs, exitMs. */
    public static final int MOTION_INTS = MotionCore.NODE_INTS;
    /** Content record: key, kind, fill, color, stroke, flags, fontSize, align, radius, textDir. */
    public static final int CONTENT_INTS = 10;
    /** Content floats: cropX, cropY. */
    public static final int CONTENT_FLOATS = 2;

    public static final int FLAG_FILL = 1, FLAG_STROKE = 2, FLAG_BOLD = 4, FLAG_WRAP = 8, FLAG_OUTLINE = 16, FLAG_CONTAIN = 32,
            FLAG_ANCHOR_BOTTOM = 64, FLAG_ANCHOR_RIGHT = 128, FLAG_VERTICAL = 256, FLAG_RTL = 512, FLAG_CLAMP = 1024, FLAG_FRAME_RTL = 2048,
            FLAG_RUNS = 4096;

    /** Rich text run record (bindRuns): text length, font size, colour, outline colour, shadow colour, run flags. */
    public static final int RUN_INTS = 6;
    /** Rich text run floats: outline width, shadow depth, blur. */
    public static final int RUN_FLOATS = 3;
    public static final int RUN_BOLD = 1, RUN_ITALIC = 2, RUN_UNDERLINE = 4, RUN_STRIKE = 8;

    /** applyTarget flags. */
    public static final int FRAME_BACKGROUND = 1, FRAME_RTL = 2, FRAME_REDUCED_MOTION = 4;

    private static final int POOL_LIMIT = 120;
    private static final int FRAME_RING = 512;

    private final MotionCore core = new MotionCore();
    @SuppressWarnings("unchecked")
    private final ArrayList<NodeView>[] pools = new ArrayList[KINDS];
    private final HashMap<Integer, String> keyNames = new HashMap<>();
    private Listener listener;
    private boolean animating;
    private boolean framePosted;
    private double lastNow;
    private boolean frameRtl;

    private int[] drawOrder = new int[0];
    private boolean[] placed = new boolean[0];
    private int[] activeScratch = new int[64];
    private boolean drawOrderDirty = true;

    // Trailer video: a host-supplied view placed at the watched Trailer node's z-position and rect.
    private View videoFrame;
    private int videoChild = -1;
    private int watchedTrailer = -1;
    private int videoAnchor = -1;   // key under the trailer when it was last seen
    private int videoRadius;

    // Frame timings for the host's perf counters (pulled in batches, never pushed per frame).
    private final double[] frameRing = new double[FRAME_RING * 2];
    private int frameHead, frameCount;
    private double lastFrameMs = -1;
    private int drawCount;
    private boolean firstDrawArmed;

    // Work counters (taken by the host with each frame report).
    int created, recycled, contentBinds, textBinds, restacks, reframes;

    private float stageScale = 1;

    private final Choreographer.FrameCallback frameCallback = new Choreographer.FrameCallback() {
        @Override
        public void doFrame(long frameTimeNanos) {
            framePosted = false;
            step(frameTimeNanos / 1_000_000.0, true);
        }
    };

    private final ViewTreeObserver.OnDrawListener drawListener = new ViewTreeObserver.OnDrawListener() {
        @Override
        public void onDraw() {
            drawCount++;
            if (firstDrawArmed) {
                firstDrawArmed = false;
                post(new Runnable() {
                    @Override
                    public void run() {
                        if (listener != null)
                            listener.onFirstDraw();
                    }
                });
            }
        }
    };

    private final View.OnLayoutChangeListener parentLayout = new View.OnLayoutChangeListener() {
        @Override
        public void onLayoutChange(View v, int l, int t, int r, int b, int ol, int ot, int or, int ob) {
            fitTo(r - l, b - t);
        }
    };

    public MotionStage(Context context) {
        super(context);
        for (int i = 0; i < KINDS; i++)
            pools[i] = new ArrayList<>();
        setChildrenDrawingOrderEnabled(true);
        setClipChildren(true);
        setWillNotDraw(true);
        setLayoutDirection(View.LAYOUT_DIRECTION_LTR);   // all mirroring is done by the layout, never by Android
        setPivotX(0);
        setPivotY(0);
        Shadows.prewarm();
    }

    public void setListener(Listener listener) { this.listener = listener; }

    // ---- sizing: a fixed 1920x1080 stage scaled (uniformly, letterboxed) to the parent ----

    @Override
    protected void onMeasure(int widthMeasureSpec, int heightMeasureSpec) {
        setMeasuredDimension(STAGE_W, STAGE_H);
    }

    @Override
    protected void onLayout(boolean changed, int l, int t, int r, int b) {
        // Children are placed by the motion engine, never by a layout pass.
    }

    @Override
    protected void onAttachedToWindow() {
        super.onAttachedToWindow();
        ViewParent parent = getParent();
        if (parent instanceof View) {
            View p = (View) parent;
            p.addOnLayoutChangeListener(parentLayout);
            if (p.getWidth() > 0)
                fitTo(p.getWidth(), p.getHeight());
        }
        getViewTreeObserver().addOnDrawListener(drawListener);
    }

    @Override
    protected void onDetachedFromWindow() {
        ViewParent parent = getParent();
        if (parent instanceof View)
            ((View) parent).removeOnLayoutChangeListener(parentLayout);
        getViewTreeObserver().removeOnDrawListener(drawListener);
        if (framePosted) {
            Choreographer.getInstance().removeFrameCallback(frameCallback);
            framePosted = false;
        }
        super.onDetachedFromWindow();
    }

    private void fitTo(int width, int height) {
        if (width <= 0 || height <= 0)
            return;
        float s = Math.min(width / (float) STAGE_W, height / (float) STAGE_H);
        stageScale = s;
        setScaleX(s);
        setScaleY(s);
        setTranslationX((width - STAGE_W * s) / 2f);
        setTranslationY((height - STAGE_H * s) / 2f);
    }

    /** Device pixels per stage pixel (decode sizes). */
    public float getStageScale() { return stageScale; }

    @Override
    public boolean hasOverlappingRendering() { return false; }

    @Override
    public boolean shouldDelayChildPressedState() { return false; }

    // ---- keys and glyphs (registered once) ----

    /**
     * Names for key ids (diagnostics only): `packed` holds the names joined with '\0', in the order of `ids`. An id the
     * host freed and handed out again is simply renamed.
     */
    public void registerKeys(int[] ids, String packed) {
        int start = 0;
        for (int i = 0; i < ids.length; i++) {
            int end = packed.indexOf('\0', start);
            if (end < 0) end = packed.length();
            keyNames.put(ids[i], packed.substring(start, end));
            start = end + 1;
        }
    }

    /**
     * Key ids the stage still uses: every track (exiting ones included), the watched trailer and the video's anchor.
     * Writes them to `out` and returns their count, or -needed when `out` is too small. The host frees ids only
     * outside this set (and its own pins), so a reused id never meets a stale track.
     */
    public int liveKeys(int[] out) {
        ArrayList<MotionCore.Track> order = core.order();
        int needed = order.size() + 2;
        if (out == null || out.length < needed)
            return -needed;
        int n = 0;
        for (int i = 0; i < order.size(); i++)
            out[n++] = order.get(i).key;
        if (watchedTrailer >= 0)
            out[n++] = watchedTrailer;
        if (videoAnchor >= 0)
            out[n++] = videoAnchor;
        return n;
    }

    /** The host freed these key ids (to be handed out again): drop their names. */
    public void forgetKeys(int[] ids, int count) {
        for (int i = 0; i < count && i < ids.length; i++)
            keyNames.remove(ids[i]);
    }

    /** A UiGlyphs glyph as the SVG mask UiGlyphs.Svg(name) produces; drawn as a vector path. */
    public void registerGlyph(String name, String svg) {
        Glyphs.register(name, svg);
    }

    // ---- target frames ----

    /**
     * Retargets the stage to a new frame (UiAnimator.Step with a new target). keys: key id per node (-1 = none);
     * kinds: KIND_*; motion: MOTION_INTS per node; opacity per node; hashes: content signature per node. Writes the
     * indices of nodes whose view needs content (new view or a changed signature) to needOut and returns their count;
     * the host then calls bindContent for them in the same UI-thread turn.
     */
    public int applyTarget(int count, int[] keys, int[] kinds, int[] motion, double[] opacity, long[] hashes, int screen,
                           int background, int flags, int trailerKey, int[] needOut) {
        boolean rtl = (flags & FRAME_RTL) != 0;
        frameRtl = rtl;
        setBackgroundColor((flags & FRAME_BACKGROUND) != 0 ? background : 0);
        core.setReducedMotion((flags & FRAME_REDUCED_MOTION) != 0);
        double now = now();
        core.retarget(count, keys, motion, opacity, screen, rtl, now);
        releaseRemoved();
        int need = 0;
        ArrayList<MotionCore.Track> order = core.order();
        for (int i = 0; i < order.size(); i++) {
            MotionCore.Track track = order.get(i);
            int index = track.index;
            if (index < 0)
                continue;   // exiting: frozen content
            int kind = kinds[index];
            NodeView view = (NodeView) track.view;
            if (view == null || view.kind != kind) {
                if (view != null)
                    recycle(view);
                view = obtain(kind);
                track.view = view;
                track.dirty = true;   // a fresh view: place it this frame
            }
            view.key = track.key;
            if (view.hash != hashes[index])
                needOut[need++] = index;
        }
        if (trailerKey >= 0)
            watchedTrailer = trailerKey;
        step(now, false);
        return need;
    }

    /** Binds content to the views of the given records (CONTENT_INTS / CONTENT_FLOATS each; strings '\0'-joined). */
    public void bindContent(int count, int[] ints, float[] floats, long[] hashes, String strings) {
        int start = 0;
        for (int r = 0; r < count; r++) {
            int end = strings.indexOf('\0', start);
            if (end < 0) end = strings.length();
            String text = strings.substring(start, end);
            start = end + 1;
            int at = r * CONTENT_INTS;
            MotionCore.Track track = core.track(ints[at]);
            if (track == null || !(track.view instanceof NodeView))
                continue;
            NodeView view = (NodeView) track.view;
            if (view.kind != ints[at + 1])
                continue;
            view.bind(ints, at, floats, r * CONTENT_FLOATS, text, frameRtl);
            view.hash = hashes[r];
            contentBinds++;
            if (view.kind == KIND_TRAILER && track.key == watchedTrailer)
                videoRadius = ((TrailerSlotView) view).radius;
        }
    }

    /**
     * Rich text runs (UiNode.Runs) for text nodes bound with FLAG_RUNS in the same turn, right after bindContent. Per node
     * `heads` holds its key and run count; per run, RUN_INTS ints and RUN_FLOATS floats; `texts` is every run's text back
     * to back (lengths in the int records).
     */
    public void bindRuns(int count, int[] heads, int[] ints, float[] floats, String texts) {
        int run = 0, pos = 0;
        for (int r = 0; r < count; r++) {
            int key = heads[r * 2], runs = heads[r * 2 + 1];
            int length = 0;
            for (int i = 0; i < runs; i++)
                length += ints[(run + i) * RUN_INTS];
            MotionCore.Track track = core.track(key);
            if (track != null && track.view instanceof TextNodeView)
                ((TextNodeView) track.view).setRuns(runs, ints, run * RUN_INTS, floats, run * RUN_FLOATS, texts, pos);
            run += runs;
            pos += length;
        }
    }

    /** Hands a decoded picture to the image view for `key` if it still shows `url`. Returns whether it was taken. */
    public boolean setBitmap(int key, Bitmap bitmap, String url, int opaqueX, int opaqueY, int opaqueW, int opaqueH) {
        MotionCore.Track track = core.track(key);
        if (track == null || !(track.view instanceof ImageNodeView))
            return false;
        ImageNodeView view = (ImageNodeView) track.view;
        if (url == null || !url.equals(view.url))
            return false;
        view.setBitmap(bitmap, opaqueX, opaqueY, opaqueW, opaqueH);
        return true;
    }

    /** Whether the image view for `key` still wants `url` (stale hand-overs are dropped by the host). */
    public boolean wantsBitmap(int key, String url) {
        MotionCore.Track track = core.track(key);
        return track != null && track.view instanceof ImageNodeView && url != null && url.equals(((ImageNodeView) track.view).url)
                && ((ImageNodeView) track.view).bitmap == null;
    }

    /** Forgets every view's content signature (the next frame rebinds everything) and redraws. */
    public void resetContent() {
        for (int i = 0; i < getChildCount(); i++) {
            View child = getChildAt(i);
            if (child instanceof NodeView) {
                ((NodeView) child).hash = 0;
                child.invalidate();
            }
        }
        invalidate();
    }

    // ---- the trailer video ----

    /** Adds the trailer's video view (once). It is drawn at the watched Trailer node's place in the stacking order. */
    public void setVideoFrame(View frame) {
        if (videoFrame == frame)
            return;
        if (videoFrame != null) {
            removeViewInLayout(videoFrame);
            reindex();
        }
        videoFrame = frame;
        if (frame != null) {
            addViewInLayout(frame, -1, new LayoutParams(0, 0), true);
            videoChild = getChildCount() - 1;
        }
        drawOrderDirty = true;
        rebuildDrawOrder();
        invalidate();
    }

    /** Effective corner radius of the watched trailer node (for the video frame's clip). */
    public int getVideoRadius() { return videoRadius; }

    // ---- the frame loop ----

    /** Milliseconds on the Choreographer's clock (System.nanoTime, the same monotonic clock as uptimeMillis). */
    private static double now() {
        return System.nanoTime() / 1_000_000.0;
    }

    private void step(double now, boolean fromFrame) {
        now = Math.max(now, lastNow);
        lastNow = now;
        boolean active = core.sample(now);
        releaseRemoved();
        if (core.takeOrderChanged())
            drawOrderDirty = true;
        ArrayList<MotionCore.Track> order = core.order();
        for (int i = 0; i < order.size(); i++) {
            MotionCore.Track track = order.get(i);
            if (track.dirty) {
                track.dirty = false;
                apply(track);
            }
        }
        positionVideo();
        if (drawOrderDirty)
            rebuildDrawOrder();
        if (fromFrame) {
            if (lastFrameMs >= 0)
                recordFrame(now, now - lastFrameMs);
            lastFrameMs = active ? now : -1;
        } else if (!animating)
            lastFrameMs = -1;
        if (active && !framePosted) {
            framePosted = true;
            Choreographer.getInstance().postFrameCallback(frameCallback);
        }
        setAnimating(active);
    }

    private void setAnimating(boolean value) {
        if (animating == value)
            return;
        animating = value;
        if (listener != null)
            listener.onAnimatingChanged(value);
    }

    public boolean isAnimating() { return animating; }

    /** Places one track's view at its sampled geometry and opacity. */
    private void apply(MotionCore.Track track) {
        NodeView v = (NodeView) track.view;
        if (v == null)
            return;
        double x = track.x, y = track.y, w = Math.max(0, track.w), h = Math.max(0, track.h);
        if (v.kind == KIND_TEXT) {
            // Laid out once at the target box; the text's anchor follows the animated box, clipped to it.
            if (v.getLeft() != track.tx || v.getTop() != track.ty || v.getWidth() != track.tw || v.getHeight() != track.th) {
                v.layout(track.tx, track.ty, track.tx + track.tw, track.ty + track.th);
                reframes++;
            }
            TextNodeView text = (TextNodeView) v;
            double ax = text.align == 0 ? x - track.tx
                    : text.align == 1 ? (x + w / 2) - (track.tx + track.tw / 2.0)
                    : (x + w) - (track.tx + track.tw);
            double ay = text.wrap ? y - track.ty : (y + h / 2) - (track.ty + track.th / 2.0);
            v.setTranslationX((float) ax);
            v.setTranslationY((float) ay);
            int rw = (int) Math.round(w), rh = (int) Math.round(h);
            if (rw != track.tw || rh != track.th) {
                int cl = (int) Math.round(x - (track.tx + ax)), ct = (int) Math.round(y - (track.ty + ay));
                text.clip.set(cl, ct, cl + rw, ct + rh);
                v.setClipBounds(text.clip);
                text.clipped = true;
            } else if (text.clipped) {
                v.setClipBounds(null);
                text.clipped = false;
            }
        } else {
            int rw = (int) Math.round(w), rh = (int) Math.round(h);
            if (track.settled || !track.active) {
                // At rest: exactly on the target rect, no translation.
                if (v.getLeft() != track.tx || v.getTop() != track.ty || v.getWidth() != track.tw || v.getHeight() != track.th)
                    v.layout(track.tx, track.ty, track.tx + track.tw, track.ty + track.th);
                v.setTranslationX((float) (x - track.tx));
                v.setTranslationY((float) (y - track.ty));
            } else {
                if (v.getWidth() != rw || v.getHeight() != rh) {
                    // Reframe: the view draws at its live size (crop, fit, radius and shadows follow it).
                    int lx, ly;
                    if (rw == track.tw && rh == track.th) {
                        lx = track.tx;
                        ly = track.ty;
                    } else {
                        lx = (int) Math.floor(x);
                        ly = (int) Math.floor(y);
                    }
                    v.layout(lx, ly, lx + rw, ly + rh);
                    reframes++;
                }
                v.setTranslationX((float) (x - v.getLeft()));
                v.setTranslationY((float) (y - v.getTop()));
            }
        }
        if (v.kind != KIND_TRAILER)
            v.setAlpha((float) Math.max(0, Math.min(1, track.opacity)));
    }

    private void positionVideo() {
        if (videoFrame == null || watchedTrailer < 0)
            return;
        MotionCore.Track track = core.track(watchedTrailer);
        if (track == null)
            return;   // gone: keep the last rect while the player fades out
        int rw = (int) Math.round(Math.max(0, track.w)), rh = (int) Math.round(Math.max(0, track.h));
        int lx = (int) Math.floor(track.x), ly = (int) Math.floor(track.y);
        if (videoFrame.getLeft() != lx || videoFrame.getTop() != ly || videoFrame.getWidth() != rw || videoFrame.getHeight() != rh) {
            videoFrame.measure(MeasureSpec.makeMeasureSpec(rw, MeasureSpec.EXACTLY), MeasureSpec.makeMeasureSpec(rh, MeasureSpec.EXACTLY));
            videoFrame.layout(lx, ly, lx + rw, ly + rh);
        }
        videoFrame.setTranslationX((float) (track.x - lx));
        videoFrame.setTranslationY((float) (track.y - ly));
        if (videoFrame instanceof VideoFrame)
            ((VideoFrame) videoFrame).setCornerRadius(videoRadius);
    }

    private void releaseRemoved() {
        ArrayList<MotionCore.Track> removed = core.removed;
        if (removed.isEmpty())
            return;
        for (int i = 0; i < removed.size(); i++) {
            MotionCore.Track track = removed.get(i);
            if (track.key == watchedTrailer && core.track(track.key) == null) {
                final int key = track.key;
                post(new Runnable() {
                    @Override
                    public void run() {
                        if (listener != null)
                            listener.onTrailerGone(key);
                    }
                });
            }
            if (track.view != null) {
                recycle((NodeView) track.view);
                track.view = null;
            }
        }
        removed.clear();
        drawOrderDirty = true;
    }

    // ---- view pools ----

    private NodeView obtain(int kind) {
        ArrayList<NodeView> pool = pools[kind];
        NodeView view;
        if (!pool.isEmpty()) {
            view = pool.remove(pool.size() - 1);
            view.setVisibility(View.VISIBLE);
        } else {
            view = NodeView.create(getContext(), kind);
            addViewInLayout(view, -1, new LayoutParams(0, 0), true);
            view.childIndex = getChildCount() - 1;
            created++;
        }
        drawOrderDirty = true;
        return view;
    }

    private void recycle(NodeView view) {
        view.setVisibility(View.INVISIBLE);
        view.reset();
        recycled++;
        ArrayList<NodeView> pool = pools[view.kind];
        if (pool.size() < POOL_LIMIT)
            pool.add(view);
        else {
            removeViewInLayout(view);
            reindex();
        }
        drawOrderDirty = true;
    }

    private void reindex() {
        videoChild = -1;
        for (int i = 0; i < getChildCount(); i++) {
            View child = getChildAt(i);
            if (child instanceof NodeView)
                ((NodeView) child).childIndex = i;
            else if (child == videoFrame)
                videoChild = i;
        }
    }

    // ---- stacking ----

    private void rebuildDrawOrder() {
        drawOrderDirty = false;
        int n = getChildCount();
        if (drawOrder.length != n) {
            drawOrder = new int[n];
            placed = new boolean[n];
        } else
            java.util.Arrays.fill(placed, false);
        ArrayList<MotionCore.Track> order = core.order();
        int count = 0;
        if (activeScratch.length < order.size() + 1)
            activeScratch = new int[Math.max(order.size() + 1, activeScratch.length * 2)];
        int[] active = activeScratch;
        boolean videoPlaced = videoChild < 0;
        MotionCore.Track trailer = watchedTrailer >= 0 ? core.track(watchedTrailer) : null;
        int below = -1;
        for (int i = 0; i < order.size(); i++) {
            MotionCore.Track track = order.get(i);
            NodeView v = (NodeView) track.view;
            if (v == null || v.childIndex < 0 || v.childIndex >= n)
                continue;
            active[count++] = v.childIndex;
            placed[v.childIndex] = true;
            if (!videoPlaced && (trailer != null ? track == trailer : track.key == videoAnchor)) {
                if (count >= active.length) active = activeScratch = java.util.Arrays.copyOf(active, count + 8);
                active[count++] = videoChild;
                placed[videoChild] = true;
                videoPlaced = true;
            }
            if (trailer != null && track != trailer && !videoPlaced)
                below = track.key;
        }
        if (trailer != null)
            videoAnchor = below;
        int pos = 0;
        if (!videoPlaced && videoChild >= 0) {
            // Anchor gone: the fading video sits on the page, under every node.
            placed[videoChild] = true;
            for (int i = 0; i < n; i++)
                if (!placed[i])
                    drawOrder[pos++] = i;
            drawOrder[pos++] = videoChild;
        } else {
            for (int i = 0; i < n; i++)
                if (!placed[i])
                    drawOrder[pos++] = i;
        }
        for (int i = 0; i < count && pos < n; i++)
            drawOrder[pos++] = active[i];
        restacks++;
        invalidate();
    }

    @Override
    protected int getChildDrawingOrder(int childCount, int drawingPosition) {
        if (drawOrder.length != childCount)
            return drawingPosition;
        return drawOrder[drawingPosition];
    }

    // ---- diagnostics ----

    /** Live nodes (tracks with a view). */
    public int nodeCount() { return core.trackCount(); }

    public int viewCount() { return getChildCount(); }

    /** Copies frame timings (pairs of uptime ms and interval ms, oldest first) into `out`; returns pairs copied. */
    public int drainFrames(double[] out) {
        int max = Math.min(frameCount, out.length / 2);
        int start = (frameHead - frameCount + FRAME_RING) % FRAME_RING;
        for (int i = 0; i < max; i++) {
            int at = ((start + i) % FRAME_RING) * 2;
            out[i * 2] = frameRing[at];
            out[i * 2 + 1] = frameRing[at + 1];
        }
        frameCount = 0;
        return max;
    }

    private void recordFrame(double atMs, double intervalMs) {
        int at = frameHead * 2;
        frameRing[at] = atMs;
        frameRing[at + 1] = intervalMs;
        frameHead = (frameHead + 1) % FRAME_RING;
        if (frameCount < FRAME_RING)
            frameCount++;
    }

    /** Frames drawn since the last call (ViewTreeObserver draws). */
    public int takeDrawCount() {
        int n = drawCount;
        drawCount = 0;
        return n;
    }

    public void armFirstDraw() {
        firstDrawArmed = true;
        invalidate();
    }

    /** created, recycled, contentBinds, textBinds, restacks, reframes since the last call. */
    public int[] takeCounters() {
        int[] c = { created, recycled, contentBinds, TextNodeView.layouts, restacks, reframes };
        created = recycled = contentBinds = restacks = reframes = 0;
        TextNodeView.layouts = 0;
        return c;
    }

    public int glyphCount() { return Glyphs.count(); }

    public int shadowCount() { return Shadows.count(); }

    /** The start-up shadow set (the launch intro's glow among them) has been built off the UI thread. */
    public boolean shadowsReady() { return Shadows.ready(); }

    private String name(int key) {
        String n = keyNames.get(key);
        return n != null ? n : "#" + key;
    }

    /** Text nodes whose drawn text is larger than their box, one line each: key \t wide \t tall \t native \t box. */
    public String textOverflow() {
        StringBuilder b = new StringBuilder();
        for (MotionCore.Track track : core.order()) {
            if (!(track.view instanceof TextNodeView))
                continue;
            TextNodeView v = (TextNodeView) track.view;
            String report = v.overflow();
            if (report != null)
                b.append(name(track.key)).append('\t').append(report).append('\n');
        }
        return b.toString();
    }

    /** What the stage holds, in stacking order, as JSON (dev.diagnostics full). */
    public String dump(int limit) {
        ArrayList<MotionCore.Track> order = core.order();
        StringBuilder b = new StringBuilder(4096);
        b.append("{\"objects\":").append(order.size()).append(",\"views\":").append(getChildCount())
                .append(",\"scale\":").append(stageScale).append(",\"animating\":").append(animating)
                .append(",\"background\":\"").append(String.format("#%08X", getBackground() instanceof android.graphics.drawable.ColorDrawable
                        ? ((android.graphics.drawable.ColorDrawable) getBackground()).getColor() : 0)).append("\"")
                .append(",\"video\":").append(videoFrame == null ? "null" : "{\"x\":" + videoFrame.getLeft() + ",\"y\":" + videoFrame.getTop()
                        + ",\"w\":" + videoFrame.getWidth() + ",\"h\":" + videoFrame.getHeight() + ",\"alpha\":" + videoFrame.getAlpha()
                        + ",\"visible\":" + (videoFrame.getVisibility() == View.VISIBLE) + "}")
                .append(",\"nodes\":[");
        int listed = 0;
        for (int i = 0; i < order.size() && listed < limit; i++) {
            MotionCore.Track track = order.get(i);
            NodeView v = (NodeView) track.view;
            if (v == null || v.kind == KIND_TEXT)
                continue;
            int cx = (int) (track.x + track.w / 2), cy = (int) (track.y + track.h / 2);
            String coveredBy = null;
            for (int j = i + 1; j < order.size(); j++) {
                MotionCore.Track o = order.get(j);
                if (o.w > 0 && o.h > 0 && o.opacity > 0.99 && cx >= o.x && cx < o.x + o.w && cy >= o.y && cy < o.y + o.h
                        && o.view instanceof NodeView && ((NodeView) o.view).kind != KIND_TEXT && ((NodeView) o.view).kind != KIND_SHADOW
                        && ((NodeView) o.view).kind != KIND_GRADIENT) {
                    coveredBy = name(o.key);
                    break;
                }
            }
            if (listed++ > 0)
                b.append(',');
            b.append("{\"z\":").append(i).append(",\"key\":").append(quote(name(track.key))).append(",\"kind\":").append(v.kind)
                    .append(",\"x\":").append(Math.round(track.x)).append(",\"y\":").append(Math.round(track.y))
                    .append(",\"w\":").append(Math.round(track.w)).append(",\"h\":").append(Math.round(track.h))
                    .append(",\"alpha\":").append(Math.round(track.opacity * 1000) / 1000.0)
                    .append(",\"visible\":").append(v.getVisibility() == View.VISIBLE)
                    .append(",\"exiting\":").append(track.exiting)
                    .append(",\"inner\":").append(quote(v.describe()))
                    .append(",\"coveredBy\":").append(coveredBy == null ? "null" : quote(coveredBy)).append('}');
        }
        b.append("],\"listed\":").append(listed).append('}');
        return b.toString();
    }

    static String quote(String s) {
        if (s == null)
            return "null";
        StringBuilder b = new StringBuilder(s.length() + 2).append('"');
        for (int i = 0; i < s.length(); i++) {
            char c = s.charAt(i);
            if (c == '"' || c == '\\') b.append('\\').append(c);
            else if (c < 0x20) b.append(String.format("\\u%04x", (int) c));
            else b.append(c);
        }
        return b.append('"').toString();
    }

    @Override
    protected void dispatchDraw(Canvas canvas) {
        super.dispatchDraw(canvas);
    }

    // Unused but required by ViewGroup for generateLayoutParams paths.
    @Override
    protected LayoutParams generateDefaultLayoutParams() { return new LayoutParams(0, 0); }

    static final Rect TMP = new Rect();
}
