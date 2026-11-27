package org.dudi.direct.ui;

import android.graphics.Bitmap;
import android.graphics.Paint;
import android.graphics.Path;

import java.nio.ByteBuffer;
import java.util.HashMap;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

/**
 * Soft-shadow alpha images (UiAssets.Shadow, in memory): opaque under a rounded box inset by `spread`, falling off
 * with UiGlyphs.ShadowAlpha over `spread`. One ALPHA_8 bitmap per radius and spread, drawn as a 9-slice and tinted by
 * the paint colour. The known ones are built off the UI thread at start-up.
 */
final class Shadows {
    private static final HashMap<Long, Bitmap> CACHE = new HashMap<>();
    private static boolean prewarmed;

    private Shadows() { }

    static synchronized int count() { return CACHE.size(); }

    static void prewarm() {
        synchronized (Shadows.class) {
            if (prewarmed)
                return;
            prewarmed = true;
        }
        Thread t = new Thread(new Runnable() {
            @Override
            public void run() {
                // The launch intro's glow, card and panel shadows, the toast (UiAssets.Prewarm).
                get(0, 440);
                get(14, 48);
                get(16, 48);
                get(44, 32);
            }
        }, "stage-shadows");
        t.setPriority(Thread.MIN_PRIORITY);
        t.start();
    }

    static Bitmap get(int radius, int spread) {
        long key = ((long) radius << 32) | (spread & 0xFFFFFFFFL);
        synchronized (Shadows.class) {
            Bitmap known = CACHE.get(key);
            if (known != null)
                return known;
        }
        Bitmap made = make(Math.max(0, radius), Math.max(1, spread));
        synchronized (Shadows.class) {
            Bitmap known = CACHE.get(key);
            if (known != null)
                return known;
            CACHE.put(key, made);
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
