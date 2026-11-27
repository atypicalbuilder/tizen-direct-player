package org.dudi.direct.ui;

import java.util.ArrayList;
import java.util.Arrays;

/**
 * The motion math of the Android stage: a line-for-line port of core/Ui/UiAnimator.cs (Retarget, Begin, Sample and
 * the three curves), with no android.* types so a plain JVM can replay it against traces of the C# animator
 * (scripts/motion-parity.sh). Keys are int ids handed out by the C# host; -1 is a null key.
 *
 * Additions over UiAnimator, for right-to-left layouts (UiEnter.SlideRight and UiFrame.Rtl): SlideRight enters from
 * x - 48, a screen change in an Rtl frame slides every node in from the left, and a change of the frame's Rtl flag
 * drops every track and shows the new frame at once.
 *
 * Any change to UiAnimator must be mirrored here (the parity script catches drift).
 */
final class MotionCore {
    static final int SCREEN_TRANSITION_MS = 260;
    static final int SCREEN_SLIDE_PX = 48;

    // UiEnter ordinals.
    static final int ENTER_FADE = 0, ENTER_NONE = 1, ENTER_SLIDE_UP = 2, ENTER_SLIDE_LEFT = 3, ENTER_GROW = 4, ENTER_SLIDE_RIGHT = 5;

    /** Stride of the per-node int record: x, y, w, h, enter, moveMs, enterMs, exitMs. */
    static final int NODE_INTS = 8;

    static final class Track {
        final int key;
        // Target (the last node given for this key).
        int tx, ty, tw, th, enter, moveMs, enterMs, exitMs;
        double tOpacity;
        /** Index of the node in the last target (content lookup), -1 while exiting. */
        int index;
        // Interpolation.
        double fromX, fromY, fromW, fromH, fromOpacity;
        double x, y, w, h, opacity;
        double startMs;
        int durationMs;
        boolean exiting;
        /** Progress at the last sample was below 1. */
        boolean active;
        /** Reached its resting values since the last Begin (UiAnimator's EmittedFor == Target). */
        boolean settled;
        /** Values changed since the stage last applied them (set by Begin and Sample, cleared by the stage). */
        boolean dirty;
        /** Stage attachment (the node's view). */
        Object view;

        Track(int key) { this.key = key; }
    }

    // Tracks by key id. The host hands out small, dense ids (and reuses freed ones), so a plain array lookup serves
    // the per-frame paths with no boxing.
    private Track[] tracks = new Track[256];
    private int trackCount;
    private ArrayList<Track> order = new ArrayList<>();
    private boolean hasTarget;
    private int lastScreen;
    private boolean lastRtl;
    private boolean reducedMotion;
    private boolean animating;
    private boolean orderChanged;
    /** Tracks removed by the last retarget or sample whose views the stage must release. */
    final ArrayList<Track> removed = new ArrayList<>();

    // Keys seen in the current retarget: seenMark[key] == seenGeneration (no allocation per key press).
    private int[] seenMark = new int[256];
    private int seenGeneration;

    boolean isAnimating() { return animating; }
    void setReducedMotion(boolean value) { reducedMotion = value; }
    boolean reducedMotion() { return reducedMotion; }
    ArrayList<Track> order() { return order; }
    Track track(int key) { return key >= 0 && key < tracks.length ? tracks[key] : null; }
    int trackCount() { return trackCount; }

    private void putTrack(Track track) {
        int key = track.key;
        if (key >= tracks.length)
            tracks = Arrays.copyOf(tracks, Math.max(key + 1, tracks.length * 2));
        if (tracks[key] == null)
            trackCount++;
        tracks[key] = track;
    }

    private void removeTrack(int key) {
        if (key >= 0 && key < tracks.length && tracks[key] != null) {
            tracks[key] = null;
            trackCount--;
        }
    }

    private void clearTracks() {
        Arrays.fill(tracks, null);
        trackCount = 0;
    }

    /** Starts a new set of seen keys. */
    private void clearSeen() {
        if (++seenGeneration == Integer.MAX_VALUE) {
            Arrays.fill(seenMark, 0);
            seenGeneration = 1;
        }
    }

    /** Marks `key` seen; false when it already was (HashSet.add). */
    private boolean addSeen(int key) {
        if (key >= seenMark.length)
            seenMark = Arrays.copyOf(seenMark, Math.max(key + 1, seenMark.length * 2));
        if (seenMark[key] == seenGeneration)
            return false;
        seenMark[key] = seenGeneration;
        return true;
    }

    private boolean seen(int key) { return key >= 0 && key < seenMark.length && seenMark[key] == seenGeneration; }

    /** True once after the stacking order changed (retarget or a finished exit). */
    boolean takeOrderChanged() {
        boolean changed = orderChanged;
        orderChanged = false;
        return changed;
    }

    /**
     * UiAnimator.Retarget. keys[i] is node i's key id (-1: null), ints holds NODE_INTS per node, opacity one per node.
     * screen is the frame's screen key id; rtl the frame's Rtl flag.
     */
    void retarget(int count, int[] keys, int[] ints, double[] opacity, int screen, boolean rtl, double now) {
        boolean screenChanged = hasTarget && screen != lastScreen;
        boolean rtlChanged = hasTarget && rtl != lastRtl;
        hasTarget = true;
        lastScreen = screen;
        lastRtl = rtl;
        if (rtlChanged) {
            // The whole frame changes sides: nothing glides across the screen, every node shows at once.
            for (Track t : order)
                removed.add(t);
            clearTracks();
            order.clear();
            screenChanged = false;
        }
        clearSeen();
        ArrayList<Track> previousOrder = order;
        ArrayList<Track> newOrder = new ArrayList<>(count + 8);

        for (int i = 0; i < count; i++) {
            int key = keys[i];
            if (key < 0 || !addSeen(key))
                continue;
            int at = i * NODE_INTS;
            int nx = ints[at], ny = ints[at + 1], nw = ints[at + 2], nh = ints[at + 3];
            int enterKind = ints[at + 4], moveMs = ints[at + 5], enterMs = ints[at + 6], exitMs = ints[at + 7];
            double no = opacity[i];
            Track track = track(key);
            if (track != null && !screenChanged) {
                boolean moved = track.tx != nx || track.ty != ny || track.tw != nw || track.th != nh
                        || Math.abs(track.tOpacity - no) > 0.001 || track.exiting;
                if (moved)
                    begin(track, track.x, track.y, track.w, track.h, track.opacity, now, moveMs);
                track.exiting = false;
                setTarget(track, i, nx, ny, nw, nh, no, enterKind, moveMs, enterMs, exitMs);
                newOrder.add(track);
                continue;
            }

            Track old = track;
            track = new Track(key);
            if (old != null) {
                // Screen change: a new track replaces the old one (no carry-over); its view is reused by the stage.
                track.view = old.view;
                old.view = null;
                old.exiting = false;
            }
            putTrack(track);
            setTarget(track, i, nx, ny, nw, nh, no, enterKind, moveMs, enterMs, exitMs);
            double x = nx, y = ny, w = nw, h = nh, o = 0;
            int duration = enterMs;
            int enter = screenChanged ? (rtl ? ENTER_SLIDE_RIGHT : ENTER_SLIDE_LEFT) : enterKind;
            if (screenChanged)
                duration = SCREEN_TRANSITION_MS;
            if (rtlChanged)
                enter = ENTER_NONE;
            switch (enter) {
                case ENTER_NONE: o = no; duration = 0; break;
                case ENTER_SLIDE_UP: y += 30; break;
                case ENTER_SLIDE_LEFT: x += SCREEN_SLIDE_PX; break;
                case ENTER_SLIDE_RIGHT: x -= SCREEN_SLIDE_PX; break;
                case ENTER_GROW:
                    x += nw * 0.04; y += nh * 0.04; w *= 0.92; h *= 0.92;
                    break;
                default: break;
            }
            begin(track, x, y, w, h, o, now, duration);
            newOrder.add(track);
        }

        // Nodes that left the frame fade out (or vanish), keeping their place in the stacking order.
        ArrayList<Track> merged = new ArrayList<>(newOrder.size() + 8);
        merged.addAll(newOrder);
        for (int i = 0; i < previousOrder.size(); i++) {
            Track track = previousOrder.get(i);
            if (seen(track.key))
                continue;
            if (track(track.key) != track)
                continue;
            if (screenChanged || track.exitMs <= 0 || reducedMotion || track.exiting && track.opacity <= 0.001) {
                removeTrack(track.key);
                removed.add(track);
                continue;
            }
            if (!track.exiting) {
                track.exiting = true;
                begin(track, track.x, track.y, track.w, track.h, track.opacity, now, track.exitMs);
            }
            track.index = -1;
            // Insert before the next surviving node that followed it.
            int at = merged.size();
            for (int j = i + 1; j < previousOrder.size(); j++) {
                Track next = previousOrder.get(j);
                if (seen(next.key)) {
                    int index = indexOf(merged, next);
                    if (index >= 0) {
                        at = index;
                        break;
                    }
                }
            }
            merged.add(at, track);
        }
        order = merged;
        orderChanged = true;
    }

    private static int indexOf(ArrayList<Track> list, Track track) {
        for (int i = 0; i < list.size(); i++)
            if (list.get(i) == track)
                return i;
        return -1;
    }

    private static void setTarget(Track t, int index, int x, int y, int w, int h, double o, int enter, int moveMs, int enterMs, int exitMs) {
        t.index = index;
        t.tx = x; t.ty = y; t.tw = w; t.th = h; t.tOpacity = o;
        t.enter = enter; t.moveMs = moveMs; t.enterMs = enterMs; t.exitMs = exitMs;
    }

    private void begin(Track track, double x, double y, double w, double h, double opacity, double now, int duration) {
        track.fromX = track.x = x;
        track.fromY = track.y = y;
        track.fromW = track.w = w;
        track.fromH = track.h = h;
        track.fromOpacity = track.opacity = opacity;
        track.startMs = now;
        track.durationMs = reducedMotion ? 0 : duration;
        track.settled = false;
        track.dirty = true;
    }

    /** UiAnimator.Sample: moves every track to `now`. Finished exits go to `removed`. Returns IsAnimating. */
    boolean sample(double now) {
        boolean any = false;
        boolean gone = false;
        for (int i = 0; i < order.size(); i++) {
            Track track = order.get(i);
            double to = track.exiting ? 0 : track.tOpacity;
            double t = track.durationMs <= 0 ? 1 : Math.min(1, (now - track.startMs) / (double) track.durationMs);
            if (t >= 1 && !track.exiting && track.settled) {
                track.active = false;
                continue;   // at rest since the last frame
            }
            double e = easeMove(t);
            double fade = to >= track.fromOpacity ? easeOutCubic(t) : easeIn(t);
            track.x = track.fromX + (track.tx - track.fromX) * e;
            track.y = track.fromY + (track.ty - track.fromY) * e;
            track.w = track.fromW + (track.tw - track.fromW) * e;
            track.h = track.fromH + (track.th - track.fromH) * e;
            track.opacity = track.fromOpacity + (to - track.fromOpacity) * fade;
            track.active = t < 1;
            track.dirty = true;
            if (t < 1)
                any = true;
            else if (track.exiting) {
                removeTrack(track.key);
                removed.add(track);
                order.set(i, null);
                gone = true;
            } else
                track.settled = true;
        }
        if (gone) {
            ArrayList<Track> kept = new ArrayList<>(order.size());
            for (Track t : order)
                if (t != null)
                    kept.add(t);
            order = kept;
            orderChanged = true;
        }
        animating = any;
        return any;
    }

    /** Rounded output values as UiAnimator emits them (Math.Round is half-to-even in .NET). */
    static int round(double value) { return (int) Math.rint(value); }
    static double roundOpacity(double value) { return Math.rint(Math.max(0, Math.min(1, value)) * 1000) / 1000.0; }

    static double easeOutCubic(double t) {
        double u = 1 - t;
        return 1 - u * u * u;
    }

    static double easeIn(double t) { return t * t; }

    /** The move curve, cubic-bezier(0.2, 0, 0, 1), read from the same 257-entry table as UiAnimator. */
    static double easeMove(double t) {
        if (t <= 0) return 0;
        if (t >= 1) return 1;
        double at = t * (MOVE_CURVE.length - 1);
        int i = (int) at;
        return MOVE_CURVE[i] + (MOVE_CURVE[i + 1] - MOVE_CURVE[i]) * (at - i);
    }

    private static final double[] MOVE_CURVE = bezier(0.2, 0, 0, 1, 256);

    private static double at(double a, double b, double u) {
        return 3 * a * u * (1 - u) * (1 - u) + 3 * b * u * u * (1 - u) + u * u * u;
    }

    /** y of a CSS cubic-bezier(x1, y1, x2, y2) at steps + 1 evenly spaced x (40-step bisection, as UiAnimator). */
    private static double[] bezier(double x1, double y1, double x2, double y2, int steps) {
        double[] table = new double[steps + 1];
        for (int i = 0; i <= steps; i++) {
            double x = i / (double) steps;
            double lo = 0, hi = 1;
            for (int n = 0; n < 40; n++) {
                double mid = (lo + hi) / 2;
                if (at(x1, x2, mid) < x) lo = mid; else hi = mid;
            }
            table[i] = at(y1, y2, (lo + hi) / 2);
        }
        table[0] = 0;
        table[steps] = 1;
        return table;
    }
}
