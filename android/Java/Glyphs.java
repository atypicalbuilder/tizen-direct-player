package org.dudi.direct.ui;

import android.graphics.Bitmap;
import android.graphics.Paint;
import android.graphics.Path;

import java.nio.ByteBuffer;
import java.util.HashMap;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

/**
 * UiGlyphs drawn as vector paths. The host registers each glyph once as the SVG mask UiGlyphs.Svg(name) produces
 * (the same shape list the TV rasterises and the preview masks with); the shapes are combined in order into one Path
 * (a white shape is a union, a black "cut" shape a difference), which is exactly UiGlyphs.Contains: later shapes win.
 * Vector paths stay sharp at any size (the intro shows the logo parts 3.3x) and need no files.
 */
final class Glyphs {
    private static final HashMap<String, Path> PATHS = new HashMap<>();
    private static final Pattern ELEMENT = Pattern.compile("<(circle|rect|line|polygon)\\s([^>]*)/>");
    private static final Pattern ATTRIBUTE = Pattern.compile("([a-z0-9-]+)='([^']*)'");

    private Glyphs() { }

    static synchronized void register(String name, String svg) {
        Path path = parse(svg);
        if (path != null)
            PATHS.put(name, path);
    }

    static synchronized Path path(String name) { return PATHS.get(name); }

    static synchronized int count() { return PATHS.size(); }

    /** The shapes inside the mask, after its black background rect. */
    static Path parse(String svg) {
        int start = svg.indexOf("<mask");
        int end = svg.indexOf("</mask>");
        if (start < 0 || end < 0)
            return null;
        String body = svg.substring(start, end);
        Matcher m = ELEMENT.matcher(body);
        Path result = new Path();
        boolean first = true;
        Paint stroker = new Paint();
        stroker.setStyle(Paint.Style.STROKE);
        stroker.setStrokeCap(Paint.Cap.ROUND);
        while (m.find()) {
            HashMap<String, String> a = attributes(m.group(2));
            String tag = m.group(1);
            if (first) {
                first = false;
                if ("rect".equals(tag) && !a.containsKey("x"))
                    continue;   // the mask's black background
            }
            Path shape = new Path();
            boolean cut;
            switch (tag) {
                case "circle":
                    shape.addCircle(f(a, "cx"), f(a, "cy"), f(a, "r"), Path.Direction.CW);
                    cut = "black".equals(a.get("fill"));
                    break;
                case "rect": {
                    float x = f(a, "x"), y = f(a, "y"), w = f(a, "width"), h = f(a, "height"), r = f(a, "rx");
                    if (r > 0) shape.addRoundRect(x, y, x + w, y + h, r, r, Path.Direction.CW);
                    else shape.addRect(x, y, x + w, y + h, Path.Direction.CW);
                    cut = "black".equals(a.get("fill"));
                    break;
                }
                case "line": {
                    // A line with round ends, `stroke-width` thick, as a filled outline.
                    Path line = new Path();
                    line.moveTo(f(a, "x1"), f(a, "y1"));
                    line.lineTo(f(a, "x2"), f(a, "y2"));
                    stroker.setStrokeWidth(f(a, "stroke-width"));
                    stroker.getFillPath(line, shape);
                    cut = "black".equals(a.get("stroke"));
                    break;
                }
                default: {
                    String[] points = a.containsKey("points") ? a.get("points").trim().split("[\\s,]+") : new String[0];
                    for (int i = 0; i + 1 < points.length; i += 2) {
                        float x = Float.parseFloat(points[i]), y = Float.parseFloat(points[i + 1]);
                        if (i == 0) shape.moveTo(x, y);
                        else shape.lineTo(x, y);
                    }
                    shape.close();
                    shape.setFillType(Path.FillType.EVEN_ODD);   // UiGlyphs tests polygons by crossings
                    cut = "black".equals(a.get("fill"));
                    break;
                }
            }
            result.op(shape, cut ? Path.Op.DIFFERENCE : Path.Op.UNION);
        }
        return result;
    }

    private static HashMap<String, String> attributes(String text) {
        HashMap<String, String> map = new HashMap<>();
        Matcher m = ATTRIBUTE.matcher(text);
        while (m.find())
            map.put(m.group(1), m.group(2));
        return map;
    }

    private static float f(HashMap<String, String> a, String name) {
        String v = a.get(name);
        if (v == null)
            return 0;
        try {
            return Float.parseFloat(v);
        } catch (NumberFormatException e) {
            return 0;
        }
    }
}
