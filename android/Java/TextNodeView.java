package org.dudi.direct.ui;

import android.content.Context;
import android.graphics.Bitmap;
import android.graphics.BlurMaskFilter;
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
import android.text.style.AbsoluteSizeSpan;
import android.text.style.CharacterStyle;
import android.text.style.StyleSpan;
import android.text.style.UpdateAppearance;
import android.view.View;
import android.view.ViewOutlineProvider;

/**
 * Text with StaticLayout. Align is physical (left/centre/right), mapped per paragraph direction; one-line text is
 * vertically centred and ellipsised (never when stroked); wrapped text sits at the top with a 1.45 line height and is
 * clamped to the whole lines that fit. Outline draws a black outline and drop shadow (subtitles), Stroke an outline in
 * its colour under the fill (Top 10 numerals), Fill a backing box per line.
 *
 * Rich text (UiNode.Runs, FLAG_RUNS; the runs arrive through setRuns right after bind): one span per run for size and
 * bold/italic, and a pass-aware RunStyle for colour, underline, strike, outline, shadow and blur. The layout is drawn in
 * passes: one shadow pass per distinct shadow depth (shifted down and right by it, shadow colour over the glyph and its
 * outline), one outline pass (a stroke twice the outline width), then the fill. Blur softens the outline and shadow
 * (the glyphs when there is no outline) with a BlurMaskFilter, which hardware rendering ignores before Android 9. The
 * first run's size is the base (backing box, metrics); lines are 1.45 times their largest run; never cut; wrapped runs
 * sit at the top, unwrapped ones are centred. Run.Font is not used, as on the TV.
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

    // Rich text (setRuns).
    private float richLineHeight = LINE_HEIGHT;
    static final int PASS_FILL = 0, PASS_OUTLINE = 1, PASS_SHADOW = 2;
    private boolean rich, richOutline;
    private CharSequence runText;
    private float[] shadowDepths = new float[0];
    /** The pass being drawn (RunStyle reads it), and the shadow depth of a shadow pass. */
    int pass;
    float passDepth;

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
        rich = (flags & MotionStage.FLAG_RUNS) != 0;
        if (!rich)
            clearRuns();
        overlapping = outline || stroke || fill;
        layout = null;
        invalidate();
    }

    /** The runs of a rich node (MotionStage.bindRuns): `count` records from `at` / `fat`, texts from `pos` in `texts`. */
    void setRuns(int count, int[] ints, int at, float[] floats, int fat, String texts, int pos) {
        SpannableStringBuilder b = new SpannableStringBuilder();
        float[] depths = new float[count];
        int depthCount = 0;
        boolean anyOutline = false;
        for (int i = 0; i < count; i++) {
            int ri = at + i * MotionStage.RUN_INTS, rf = fat + i * MotionStage.RUN_FLOATS;
            int length = ints[ri], flags = ints[ri + 5];
            int start = b.length();
            b.append(texts, pos, pos + length);
            pos += length;
            RunStyle style = new RunStyle(this, ints[ri + 2], ints[ri + 3], floats[rf], ints[ri + 4], floats[rf + 1], floats[rf + 2],
                    (flags & MotionStage.RUN_UNDERLINE) != 0, (flags & MotionStage.RUN_STRIKE) != 0);
            if (length > 0) {
                int end = b.length();
                b.setSpan(new AbsoluteSizeSpan(Math.max(1, ints[ri + 1])), start, end, SpannableStringBuilder.SPAN_EXCLUSIVE_EXCLUSIVE);
                int face = ((flags & MotionStage.RUN_BOLD) != 0 ? Typeface.BOLD : 0) | ((flags & MotionStage.RUN_ITALIC) != 0 ? Typeface.ITALIC : 0);
                if (face != 0)
                    b.setSpan(new StyleSpan(face), start, end, SpannableStringBuilder.SPAN_EXCLUSIVE_EXCLUSIVE);
                b.setSpan(style, start, end, SpannableStringBuilder.SPAN_EXCLUSIVE_EXCLUSIVE);
            }
            anyOutline |= style.outline > 0;
            if (style.shadow > 0) {
                boolean known = false;
                for (int d = 0; d < depthCount; d++)
                    known |= depths[d] == style.shadow;
                if (!known)
                    depths[depthCount++] = style.shadow;
            }
        }
        runText = b;
        richLineHeight = count > 0 && floats[fat + 3] > 0 ? floats[fat + 3] : LINE_HEIGHT;
        richOutline = anyOutline;
        shadowDepths = depthCount == depths.length ? depths : java.util.Arrays.copyOf(depths, depthCount);
        overlapping = fill || anyOutline || depthCount > 0;
        layout = null;
        invalidate();
    }

    private void clearRuns() {
        runText = null;
        richOutline = false;
        shadowDepths = new float[0];
    }

    private boolean empty() { return rich ? runText == null || runText.length() == 0 : text.isEmpty(); }

    /**
     * Colour, underline, strike, outline, shadow and blur of one run, by pass: the shadow pass draws runs of that depth in
     * their shadow colour (glyph and outline), the outline pass draws outlined runs as a stroke, the fill pass draws the
     * glyphs. Runs with nothing to draw in a pass are transparent there.
     */
    private static final class RunStyle extends CharacterStyle implements UpdateAppearance {
        private final TextNodeView owner;
        private final int color, outlineColor, shadowColor;
        final float outline, shadow;
        private final boolean underline, strike;
        private final BlurMaskFilter blur;

        RunStyle(TextNodeView owner, int color, int outlineColor, float outline, int shadowColor, float shadow, float blur,
                 boolean underline, boolean strike) {
            this.owner = owner;
            this.color = color;
            this.outlineColor = outlineColor;
            this.outline = outline > 0 && (outlineColor >>> 24) != 0 ? outline : 0;
            this.shadowColor = shadowColor;
            this.shadow = shadow > 0 && (shadowColor >>> 24) != 0 ? shadow : 0;
            this.blur = blur > 0 ? new BlurMaskFilter(blur, BlurMaskFilter.Blur.NORMAL) : null;
            this.underline = underline;
            this.strike = strike;
        }

        @Override
        public void updateDrawState(TextPaint tp) {
            tp.setUnderlineText(underline);
            tp.setStrikeThruText(strike);
            switch (owner.pass) {
                case PASS_SHADOW:
                    if (shadow <= 0 || shadow != owner.passDepth) {
                        tp.setColor(0);
                        return;
                    }
                    tp.setColor(shadowColor);
                    if (outline > 0) {
                        tp.setStyle(Paint.Style.FILL_AND_STROKE);
                        tp.setStrokeJoin(Paint.Join.ROUND);
                        tp.setStrokeWidth(2 * outline);
                    }
                    tp.setMaskFilter(blur);
                    return;
                case PASS_OUTLINE:
                    if (outline <= 0) {
                        tp.setColor(0);
                        return;
                    }
                    tp.setColor(outlineColor);
                    tp.setStyle(Paint.Style.STROKE);
                    tp.setStrokeJoin(Paint.Join.ROUND);
                    tp.setStrokeWidth(2 * outline);
                    tp.setMaskFilter(blur);
                    return;
                default:
                    tp.setColor(color);
                    tp.setStyle(Paint.Style.FILL);
                    tp.setMaskFilter(outline > 0 ? null : blur);   // blur softens the outline, or the glyphs without one
            }
        }
    }

    @Override
    void reset() {
        super.reset();
        layout = null;
        text = "";
        rich = false;
        clearRuns();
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
        if (rich) {
            ensureRichLayout(w, h);
            return;
        }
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

    /** Rich text: base size from the first run, lines 1.45 times their largest run, never cut or ellipsised. */
    private void ensureRichLayout(int w, int h) {
        paint.setTextSize(fontSize);
        paint.setTypeface(Typeface.DEFAULT);
        paint.setColor(0xFFFFFFFF);
        paint.setStyle(Paint.Style.FILL);
        Paint.FontMetricsInt fm = paint.getFontMetricsInt();
        int natural = Math.max(1, fm.descent - fm.ascent);
        float mult = richLineHeight * fontSize / natural;
        CharSequence source = runText;
        int width = Math.max(1, w), lw = width;
        if (!wrap) {
            naturalW = Layout.getDesiredWidth(source, paint);
            if (naturalW > width)
                lw = (int) Math.ceil(naturalW) + 2;
        }
        layout = StaticLayout.Builder.obtain(source, 0, source.length(), paint, lw)
                .setAlignment(alignment()).setTextDirection(direction()).setIncludePad(false).setLineSpacing(0, mult).build();
        if (wrap) {
            naturalW = 0;
            for (int i = 0; i < layout.getLineCount(); i++)
                naturalW = Math.max(naturalW, layout.getLineWidth(i));
        }
        dx = lw == width ? 0 : align == 1 ? (width - lw) / 2f : align == 2 ? width - lw : 0;
        // CSS line-height: half the leading above the first line; an unwrapped block is centred in the box.
        dy = wrap ? natural * (mult - 1) / 2f : (h - layout.getHeight()) / 2f;
    }

    @Override
    protected void onDraw(Canvas canvas) {
        int w = getWidth(), h = getHeight();
        if (w <= 0 || h <= 0 || empty())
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
        if (rich) {
            for (float depth : shadowDepths) {
                pass = PASS_SHADOW;
                passDepth = depth;
                canvas.translate(depth, depth);
                layout.draw(canvas);
                canvas.translate(-depth, -depth);
            }
            if (richOutline) {
                pass = PASS_OUTLINE;
                layout.draw(canvas);
            }
            pass = PASS_FILL;
        } else if (stroke || outline) {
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
        if (empty() || w <= 0)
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
