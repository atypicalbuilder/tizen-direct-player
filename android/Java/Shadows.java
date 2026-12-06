package org.dudi.direct.ui;

import android.graphics.Bitmap;
import android.os.Handler;
import android.os.Looper;

import java.nio.ByteBuffer;
import java.util.ArrayList;
import java.util.HashMap;

/**
 * Soft-shadow alpha images (UiAssets.Shadow, in memory): opaque under a rounded box inset by `spread`, falling off
 * with UiGlyphs.ShadowAlpha over `spread`. One ALPHA_8 bitmap per radius and spread, drawn as a 9-slice and tinted by
 * the paint colour. The known ones are built off the UI thread at start-up; large ones are never built on the UI thread.
 */
final class Shadows {
    /** Shadows up to this many pixels are built inline on first use (well under a millisecond); larger ones on a worker. */
    private static final int INLINE_PIXELS = 256 * 256;
    private static final HashMap<Long, Bitmap> CACHE = new HashMap<>();
    /** Keys being built on a worker, with the callbacks (posted to the UI thread) of views waiting for them. */
    private static final HashMap<Long, ArrayList<Runnable>> PENDING = new HashMap<>();
    private static boolean prewarmed;
    private static volatile boolean prewarmDone;
    private static Handler main;

    private Shadows() { }

    static synchronized int count() { return CACHE.size(); }

    /** The start-up set (the intro glow among them) is built: the intro may start without its glow popping in. */
    static boolean ready() { return prewarmDone; }

    private static long key(int radius, int spread) { return ((long) radius << 32) | (spread & 0xFFFFFFFFL); }

    static void prewarm() {
        final long[] keys;
        synchronized (Shadows.class) {
            if (prewarmed)
                return;
            prewarmed = true;
            if (main == null)
                main = new Handler(Looper.getMainLooper());
            // The launch intro's glow, card and panel shadows, the toast (UiAssets.Prewarm).
            keys = new long[] { key(0, 440), key(14, 48), key(16, 48), key(44, 32) };
            for (long k : keys)
                if (!CACHE.containsKey(k) && !PENDING.containsKey(k))
                    PENDING.put(k, new ArrayList<Runnable>());
        }
        Thread t = new Thread(new Runnable() {
            @Override
            public void run() {
                try {
                    for (long k : keys)
                        build(k);
                } finally {
                    prewarmDone = true;
                }
            }
        }, "stage-shadows");
        t.setPriority(Thread.NORM_PRIORITY);
        t.start();
    }

    /**
     * UI thread: the shadow image, or null while a worker builds it; `onReady` then runs on the UI thread once it is
     * cached (call request again from there). Small shadows are built inline; a shadow already being built is never
     * built twice.
     */
    static Bitmap request(int radius, int spread, Runnable onReady) {
        radius = Math.max(0, radius);
        spread = Math.max(1, spread);
        final long k = key(radius, spread);
        int border = radius + spread, size = border * 2 + 2;
        synchronized (Shadows.class) {
            Bitmap known = CACHE.get(k);
            if (known != null)
                return known;
            ArrayList<Runnable> waiting = PENDING.get(k);
            if (waiting != null) {
                if (onReady != null)
                    waiting.add(onReady);
                return null;
            }
            if ((long) size * size > INLINE_PIXELS) {
                if (main == null)
                    main = new Handler(Looper.getMainLooper());
                waiting = new ArrayList<>();
                if (onReady != null)
                    waiting.add(onReady);
                PENDING.put(k, waiting);
                Thread t = new Thread(new Runnable() {
                    @Override
                    public void run() { build(k); }
                }, "stage-shadow");
                t.setPriority(Thread.NORM_PRIORITY);
                t.start();
                return null;
            }
        }
        return store(k, make(radius, spread));
    }

    /** Worker: builds a pending key, caches it and wakes the views waiting for it. */
    private static void build(long k) {
        Bitmap made = null;
        try {
            synchronized (Shadows.class) {
                if (CACHE.containsKey(k))
                    made = CACHE.get(k);
            }
            if (made == null)
                made = make((int) (k >> 32), (int) k);
        } finally {
            ArrayList<Runnable> waiting;
            synchronized (Shadows.class) {
                if (made != null && !CACHE.containsKey(k))
                    CACHE.put(k, made);
                waiting = PENDING.remove(k);
            }
            if (waiting != null && !waiting.isEmpty() && main != null)
                for (Runnable r : waiting)
                    main.post(r);
        }
    }

    private static Bitmap store(long k, Bitmap made) {
        synchronized (Shadows.class) {
            Bitmap known = CACHE.get(k);
            if (known != null)
                return known;
            CACHE.put(k, made);
            return made;
        }
    }

    static double shadowAlpha(double distance, int spread) {
        if (distance <= 0) return 1;
        if (distance >= spread) return 0;
        double t = 1 - distance / spread;
        return t * t * (3 - 2 * t) * t;
    }

    private static Bitmap make(int radius, int spread) {
        int border = radius + spread;
        int size = border * 2 + 2;
        Bitmap bitmap = Bitmap.createBitmap(size, size, Bitmap.Config.ALPHA_8);
        int stride = bitmap.getRowBytes();
        byte[] pixels = new byte[stride * size];
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++) {
                // Distance from the pixel centre to the rounded box inset by `spread` (UiAssets.Shadow).
                double px = x + 0.5, py = y + 0.5;
                double cx = Math.max(border, Math.min(px, size - border)), cy = Math.max(border, Math.min(py, size - border));
                double d = Math.sqrt((px - cx) * (px - cx) + (py - cy) * (py - cy)) - radius;
                pixels[y * stride + x] = (byte) Math.round(255 * Math.max(0, Math.min(1, shadowAlpha(d, spread))));
            }
        bitmap.copyPixelsFromBuffer(ByteBuffer.wrap(pixels));
        bitmap.prepareToDraw();
        return bitmap;
    }
}
