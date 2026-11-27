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
 * Text with StaticLayout. Align is physical (left/centre/right), mapped per paragraph direction; one-line text is
 * vertically centred and ellipsised (never when stroked); wrapped text sits at the top with a 1.45 line height and is
 * clamped to the whole lines that fit. Outline draws a black outline and drop shadow (subtitles), Stroke an outline in
 * its colour under the fill (Top 10 numerals), Fill a backing box per line.
 */
final class TextNodeView extends NodeView {
    static int layouts;
    private static final float LINE_HEIGHT = 1.45f;

    private final TextPaint paint = new TextPaint(Paint.ANTI_ALIAS_FLAG | Paint.SUBPIXEL_TEXT_FLAG);
    private final Paint backing = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final RectF line = new RectF();
    final Rect clip = new Rect();
    boolean clipped;

    String text = "";
    int align;
    boolean wrap;
    private int fontSize = 32, color = 0xFFFFFFFF, strokeColor, fillColor, textDir;
    private boolean bold, outline, stroke, fill, rtl, clamp;

    private StaticLayout layout;
    private int layoutW = -1, layoutH = -1;
    private float dx, dy, naturalW;
    private boolean overlapping;

    TextNodeView(Context context) { super(context, MotionStage.KIND_TEXT); }

    @Override
    void bind(int[] ints, int at, float[] floats, int fat, String value, boolean frameRtl) {
        int flags = ints[at + 5];
        text = value;
        fillColor = ints[at + 2];
        color = ints[at + 3];
        strokeColor = ints[at + 4];
        fill = (flags & MotionStage.FLAG_FILL) != 0;
        stroke = (flags & MotionStage.FLAG_STROKE) != 0;
        bold = (flags & MotionStage.FLAG_BOLD) != 0;
        wrap = (flags & MotionStage.FLAG_WRAP) != 0;
        outline = (flags & MotionStage.FLAG_OUTLINE) != 0;
        rtl = (flags & MotionStage.FLAG_RTL) != 0;
        clamp = (flags & MotionStage.FLAG_CLAMP) != 0;
        fontSize = ints[at + 6];
        align = ints[at + 7];
        textDir = ints[at + 9];
        overlapping = outline || stroke || fill;
        layout = null;
        invalidate();
    }

    @Override
    void reset() {
        super.reset();
        layout = null;
        text = "";
        clipped = false;
    }

    @Override
    public boolean hasOverlappingRendering() { return overlapping; }

    private boolean perLine() { return textDir == 4; }

    /** The node's resolved direction (UiBidi.Resolve; for a per-line node, the cue's first strong character). */
    private boolean baseRtl() { return rtl; }

    /** Per-line nodes take each line's first strong character; a line with none falls back to the node's resolved
     *  direction, as the TV painter (ElmFramePainter.BidiLine) and the preview do. */
    private TextDirectionHeuristic direction() {
        if (perLine())
            return rtl ? TextDirectionHeuristics.FIRSTSTRONG_RTL : TextDirectionHeuristics.FIRSTSTRONG_LTR;
        return rtl ? TextDirectionHeuristics.RTL : TextDirectionHeuristics.LTR;
    }

    /** Physical left/centre/right as Normal/Opposite of the paragraph direction (ALIGN_LEFT/RIGHT are hidden API). */
    private Layout.Alignment alignment() {
        if (align == 1)
            return Layout.Alignment.ALIGN_CENTER;
        boolean left = align == 0;
        return left != baseRtl() ? Layout.Alignment.ALIGN_NORMAL : Layout.Alignment.ALIGN_OPPOSITE;
    }

    static int linesIn(int h, int size) {
        return Math.max(1, (int) Math.floor((h + size * 0.2) / (size * LINE_HEIGHT)));
    }

    private void ensureLayout(int w, int h) {
        if (layout != null && w == layoutW && h == layoutH)
            return;
        layoutW = w;
        layoutH = h;
        layouts++;
        paint.setTextSize(fontSize);
        paint.setTypeface(bold ? Typeface.DEFAULT_BOLD : Typeface.DEFAULT);
        paint.setColor(color);
        paint.setStyle(Paint.Style.FILL);
        Paint.FontMetricsInt fm = paint.getFontMetricsInt();
        int natural = fm.descent - fm.ascent;
        String source = text.indexOf('\r') >= 0 ? text.replace("\r\n", "\n") : text;
        int width = Math.max(1, w);
        if (!wrap) {
            // One line per explicit break, each cut to the box with "…" (stroked numerals never are), centred vertically.
            String[] lines = source.split("\n", -1);
            SpannableStringBuilder joined = new SpannableStringBuilder();
            float widest = 0;
            for (int i = 0; i < lines.length; i++) {
                CharSequence l = stroke ? lines[i] : TextUtils.ellipsize(lines[i], paint, width, TextUtils.TruncateAt.END);
                if (i > 0) joined.append('\n');
                joined.append(l);
                widest = Math.max(widest, paint.measureText(lines[i]));
            }
            naturalW = widest;
            int lw = widest > width ? (int) Math.ceil(widest) + 2 : width;
            layout = StaticLayout.Builder.obtain(joined, 0, joined.length(), paint, lw)
                    .setAlignment(alignment()).setTextDirection(direction()).setIncludePad(false).setLineSpacing(0, 1f).build();
            dx = lw == width ? 0 : align == 1 ? (width - lw) / 2f : align == 2 ? width - lw : 0;
            dy = (h - layout.getHeight()) / 2f;
        } else {
            int lineH = (int) Math.ceil(fontSize * LINE_HEIGHT);
            int add = lineH - natural;
            StaticLayout.Builder b = StaticLayout.Builder.obtain(source, 0, source.length(), paint, width)
                    .setAlignment(alignment()).setTextDirection(direction()).setIncludePad(false).setLineSpacing(add, 1f);
            if (clamp)
                b.setMaxLines(linesIn(h, fontSize)).setEllipsize(TextUtils.TruncateAt.END);
            layout = b.build();
            naturalW = 0;
            for (int i = 0; i < layout.getLineCount(); i++)
                naturalW = Math.max(naturalW, layout.getLineWidth(i));
            dx = 0;
            dy = add / 2f;   // CSS line-height: half the leading above the first line
        }
    }

    @Override
    protected void onDraw(Canvas canvas) {
        int w = getWidth(), h = getHeight();
        if (w <= 0 || h <= 0 || text.isEmpty())
            return;
        ensureLayout(w, h);
        int save = canvas.save();
        canvas.translate(dx, dy);
        if (fill) {
            backing.setColor(fillColor);
            Paint.FontMetricsInt fm = paint.getFontMetricsInt();
            for (int i = 0; i < layout.getLineCount(); i++) {
                if (layout.getLineWidth(i) <= 0)
                    continue;
                int baseline = layout.getLineBaseline(i);
                line.set(layout.getLineLeft(i) - 12, baseline + fm.ascent - 2, layout.getLineRight(i) + 12, baseline + fm.descent + 2);
                canvas.drawRect(line, backing);
            }
        }
        if (stroke || outline) {
            paint.setStyle(Paint.Style.STROKE);
            paint.setStrokeJoin(Paint.Join.ROUND);
            paint.setStrokeWidth(4);
            paint.setColor(stroke ? strokeColor : 0xFF000000);
            if (outline && !stroke)
                paint.setShadowLayer(5, 3, 4, 0xC0000000);
            layout.draw(canvas);
            paint.clearShadowLayer();
            paint.setStyle(Paint.Style.FILL);
            paint.setColor(color);
        }
        layout.draw(canvas);
        canvas.restoreToCount(save);
    }

    /** "tooWide \t tooTall \t native \t box \t size \t bold \t text", or null when it fits. */
    String overflow() {
        int w = getWidth(), h = getHeight();
        if (text.isEmpty() || w <= 0)
            return null;
        ensureLayout(w, h);
        boolean tooWide = !wrap && naturalW > w + 1;
        boolean tooTall = layout.getHeight() > h + 1;
        if (!tooWide && !tooTall)
            return null;
        return tooWide + "\t" + tooTall + "\t" + (int) Math.ceil(naturalW) + "x" + layout.getHeight() + "\t" + w + "x" + h + "\t" + fontSize + "\t" + bold + "\t" + text.replace('\t', ' ').replace('\n', ' ');
    }

    @Override
    String describe() { return "text " + fontSize + (bold ? "b" : "") + " " + text; }
}
