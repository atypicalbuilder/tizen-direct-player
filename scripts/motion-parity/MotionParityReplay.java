package org.dudi.direct.ui;

import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Paths;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;

/**
 * Replays the UiAnimator golden traces (tests/Ui/MotionParityTraceTests.cs) through the Android stage's Java motion
 * engine (android/Java/MotionCore.java) and checks every sampled frame: the same keys in the same stacking order, the
 * same IsAnimating, geometry within 1 px and opacity within 0.01. Then checks the right-to-left additions that the C#
 * animator does not have yet (SlideRight, the mirrored screen slide, the jump on a direction change).
 *
 * Run through scripts/motion-parity.sh. Exit code 0 = parity.
 */
public final class MotionParityReplay {
    private static int failures;
    private static int checkedFrames;
    private static int checkedNodes;

    public static void main(String[] args) throws Exception {
        String json = new String(Files.readAllBytes(Paths.get(args[0])), StandardCharsets.UTF_8);
        Map<String, Object> root = asMap(new Json(json).value());
        for (Object s : asList(root.get("scripts")))
            replay(asMap(s));
        rtlChecks();
        reuseChecks();
        System.out.println("motion parity: " + checkedFrames + " frames, " + checkedNodes + " node samples, " + failures + " failures");
        System.exit(failures == 0 ? 0 : 1);
    }

    private static void replay(Map<String, Object> script) {
        String name = (String) script.get("name");
        MotionCore core = new MotionCore();
        HashMap<String, Integer> ids = new HashMap<>();
        HashMap<Integer, String> names = new HashMap<>();
        int stepIndex = 0;
        for (Object stepObject : asList(script.get("steps"))) {
            Map<String, Object> step = asMap(stepObject);
            double t = num(step.get("t"));
            core.setReducedMotion(Boolean.TRUE.equals(step.get("reduced")));
            Object frameObject = step.get("frame");
            if (frameObject != null) {
                Map<String, Object> frame = asMap(frameObject);
                List<Object> nodes = asList(frame.get("nodes"));
                int n = nodes.size();
                int[] keys = new int[n];
                int[] ints = new int[n * MotionCore.NODE_INTS];
                double[] opacity = new double[n];
                for (int i = 0; i < n; i++) {
                    Map<String, Object> node = asMap(nodes.get(i));
                    keys[i] = id(ids, names, (String) node.get("key"));
                    int at = i * MotionCore.NODE_INTS;
                    ints[at] = (int) num(node.get("x"));
                    ints[at + 1] = (int) num(node.get("y"));
                    ints[at + 2] = (int) num(node.get("w"));
                    ints[at + 3] = (int) num(node.get("h"));
                    ints[at + 4] = (int) num(node.get("enter"));
                    ints[at + 5] = (int) num(node.get("move"));
                    ints[at + 6] = (int) num(node.get("enterMs"));
                    ints[at + 7] = (int) num(node.get("exit"));
                    opacity[i] = num(node.get("o"));
                }
                core.retarget(n, keys, ints, opacity, id(ids, names, (String) frame.get("screen")), Boolean.TRUE.equals(frame.get("rtl")), t);
            }
            boolean animating = core.sample(t);
            core.removed.clear();
            String where = name + " step " + stepIndex + " t=" + (long) t;
            if (animating != Boolean.TRUE.equals(step.get("animating")))
                fail(where + ": animating " + animating + ", C# " + step.get("animating"));
            List<Object> expected = asList(step.get("out"));
            ArrayList<MotionCore.Track> order = core.order();
            if (order.size() != expected.size()) {
                fail(where + ": " + order.size() + " nodes, C# " + expected.size() + " (" + keysOf(order, names) + " vs " + expectedKeys(expected) + ")");
            } else {
                for (int i = 0; i < order.size(); i++) {
                    MotionCore.Track tr = order.get(i);
                    Map<String, Object> e = asMap(expected.get(i));
                    String key = names.get(tr.key);
                    if (!key.equals(e.get("key"))) {
                        fail(where + ": z " + i + " is " + key + ", C# " + e.get("key") + " (" + keysOf(order, names) + " vs " + expectedKeys(expected) + ")");
                        break;
                    }
                    near(where, key, "x", MotionCore.round(tr.x), num(e.get("x")), 1);
                    near(where, key, "y", MotionCore.round(tr.y), num(e.get("y")), 1);
                    near(where, key, "w", Math.max(0, MotionCore.round(tr.w)), num(e.get("w")), 1);
                    near(where, key, "h", Math.max(0, MotionCore.round(tr.h)), num(e.get("h")), 1);
                    near(where, key, "o", MotionCore.roundOpacity(tr.opacity), num(e.get("o")), 0.01);
                    checkedNodes++;
                }
            }
            checkedFrames++;
            stepIndex++;
        }
    }

    // ---- right-to-left additions (no C# oracle yet) ----

    private static void rtlChecks() {
        // SlideRight enters from x - 48 and lands on x with the move curve over EnterMs.
        MotionCore core = new MotionCore();
        frame(core, 1, false, 0, node(1, 500, 0, MotionCore.ENTER_SLIDE_RIGHT, 260));
        expect("slide-right start", core.track(1).x, 452);
        core.sample(130);
        expect("slide-right mid", core.track(1).x, 452 + 48 * MotionCore.easeMove(0.5));
        core.sample(260);
        expect("slide-right end", core.track(1).x, 500);

        // A screen change in an Rtl frame slides every node in from the left, Enter.None included.
        core = new MotionCore();
        frame(core, 1, true, 0, node(1, 500, 0, MotionCore.ENTER_FADE, 180));
        core.sample(400);
        frame(core, 2, true, 400, node(1, 500, 0, MotionCore.ENTER_NONE, 0), node(2, 900, 0, MotionCore.ENTER_SLIDE_UP, 180));
        expect("rtl screen node 1 x", core.track(1).x, 452);
        expect("rtl screen node 2 x", core.track(2).x, 852);
        expect("rtl screen node 2 y", core.track(2).y, 0);
        expect("rtl screen opacity", core.track(2).opacity, 0);
        core.sample(400 + 260);
        expect("rtl screen lands", core.track(2).x, 900);

        // An LTR screen change still comes from the right.
        core = new MotionCore();
        frame(core, 1, false, 0, node(1, 500, 0, MotionCore.ENTER_FADE, 180));
        core.sample(400);
        frame(core, 2, false, 400, node(1, 500, 0, MotionCore.ENTER_NONE, 0));
        expect("ltr screen x", core.track(1).x, 548);

        // A direction change drops every track and shows the new frame at once (no glide across the screen).
        core = new MotionCore();
        frame(core, 1, false, 0, node(1, 100, 0, MotionCore.ENTER_FADE, 180), node(2, 300, 0, MotionCore.ENTER_FADE, 180, 400));
        core.sample(500);
        core.removed.clear();
        frame(core, 1, true, 500, node(1, 1720, 0, MotionCore.ENTER_SLIDE_UP, 180));
        if (core.removed.size() != 2)
            fail("rtl flip released " + core.removed.size() + " tracks, expected 2");
        expect("rtl flip x", core.track(1).x, 1720);
        expect("rtl flip opacity", core.track(1).opacity, 1);
        if (core.track(2) != null || core.order().size() != 1)
            fail("rtl flip kept an exiting node");
        boolean animating = core.sample(500);
        if (animating)
            fail("rtl flip still animating");
        // The same direction again: ordinary retargeting resumes (a glide, not a jump).
        frame(core, 1, true, 600, node(1, 1500, 0, MotionCore.ENTER_FADE, 180));
        core.sample(690);
        if (!(core.track(1).x < 1720 && core.track(1).x > 1500))
            fail("after the flip a move glides (x=" + core.track(1).x + ")");
        checkedFrames += 4;
    }

    // ---- key ids the host frees and hands out again ----

    private static void reuseChecks() {
        // A key exits and finishes; the host frees its id and gives it to a new key: the id starts a fresh track (its
        // own enter), with no stale track, order entry or exit state left over.
        MotionCore core = new MotionCore();
        frame(core, 1, false, 0, node(0, 100, 0, MotionCore.ENTER_FADE, 180, 200), node(1, 300, 0, MotionCore.ENTER_FADE, 180));
        core.sample(400);
        frame(core, 1, false, 400, node(1, 300, 0, MotionCore.ENTER_FADE, 180));
        core.sample(500);
        if (core.track(0) == null || !core.track(0).exiting)
            fail("reuse: key 0 is not exiting mid-fade");
        core.sample(700);
        if (core.track(0) != null || core.trackCount() != 1 || core.order().size() != 1)
            fail("reuse: the finished exit left a track (count " + core.trackCount() + ", order " + core.order().size() + ")");
        core.removed.clear();
        frame(core, 1, false, 800, node(1, 300, 0, MotionCore.ENTER_FADE, 180), node(0, 900, 40, MotionCore.ENTER_SLIDE_UP, 180));
        MotionCore.Track fresh = core.track(0);
        if (fresh == null || fresh.exiting || core.trackCount() != 2 || core.order().size() != 2 || core.order().get(1) != fresh)
            fail("reuse: the reused id is not a single fresh track on top");
        else {
            expect("reuse start x", fresh.x, 900);
            expect("reuse start y", fresh.y, 70);
            expect("reuse start opacity", fresh.opacity, 0);
        }
        core.sample(980);
        expect("reuse lands y", core.track(0).y, 40);
        expect("reuse lands opacity", core.track(0).opacity, 1);

        // Ids far apart (the table grows) behave as small ones.
        core = new MotionCore();
        frame(core, 7, false, 0, node(5000, 10, 0, MotionCore.ENTER_NONE, 0), node(3, 20, 0, MotionCore.ENTER_NONE, 0));
        if (core.track(5000) == null || core.track(4999) != null || core.trackCount() != 2)
            fail("reuse: a large id was not tracked on its own");
        frame(core, 7, false, 10, node(3, 20, 0, MotionCore.ENTER_NONE, 0));
        if (core.track(5000) != null || core.trackCount() != 1)
            fail("reuse: a large id with no exit was not dropped");
        checkedFrames += 3;
    }

    private static int[] node(int key, int x, int y, int enter, int enterMs) { return node(key, x, y, enter, enterMs, 0); }

    private static int[] node(int key, int x, int y, int enter, int enterMs, int exitMs) {
        return new int[] { key, x, y, 100, 60, enter, 180, enterMs, exitMs };
    }

    private static void frame(MotionCore core, int screen, boolean rtl, double now, int[]... nodes) {
        int n = nodes.length;
        int[] keys = new int[n];
        int[] ints = new int[n * MotionCore.NODE_INTS];
        double[] opacity = new double[n];
        for (int i = 0; i < n; i++) {
            keys[i] = nodes[i][0];
            System.arraycopy(nodes[i], 1, ints, i * MotionCore.NODE_INTS, MotionCore.NODE_INTS);
            opacity[i] = 1;
        }
        core.retarget(n, keys, ints, opacity, screen, rtl, now);
    }

    private static void expect(String what, double actual, double expected) {
        if (Math.abs(actual - expected) > 0.5)
            fail(what + ": " + actual + ", expected " + expected);
    }

    // ---- helpers ----

    private static int id(HashMap<String, Integer> ids, HashMap<Integer, String> names, String key) {
        if (key == null)
            return -1;
        Integer known = ids.get(key);
        if (known != null)
            return known;
        int next = ids.size();
        ids.put(key, next);
        names.put(next, key);
        return next;
    }

    private static void near(String where, String key, String field, double actual, double expected, double tolerance) {
        if (Math.abs(actual - expected) > tolerance + 1e-9)
            fail(where + ": " + key + "." + field + " = " + actual + ", C# " + expected);
    }

    private static void fail(String message) {
        failures++;
        if (failures <= 40)
            System.out.println("FAIL " + message);
    }

    private static String keysOf(ArrayList<MotionCore.Track> order, HashMap<Integer, String> names) {
        StringBuilder b = new StringBuilder();
        for (MotionCore.Track t : order)
            b.append(b.length() == 0 ? "" : ",").append(names.get(t.key));
        return b.toString();
    }

    private static String expectedKeys(List<Object> expected) {
        StringBuilder b = new StringBuilder();
        for (Object o : expected)
            b.append(b.length() == 0 ? "" : ",").append(asMap(o).get("key"));
        return b.toString();
    }

    @SuppressWarnings("unchecked")
    private static Map<String, Object> asMap(Object o) { return (Map<String, Object>) o; }

    @SuppressWarnings("unchecked")
    private static List<Object> asList(Object o) { return (List<Object>) o; }

    private static double num(Object o) { return ((Number) o).doubleValue(); }

    /** Minimal JSON reader (objects, arrays, strings, numbers, true/false/null): the JDK has none. */
    private static final class Json {
        private final String s;
        private int i;

        Json(String s) { this.s = s; }

        Object value() {
            skip();
            char c = s.charAt(i);
            if (c == '{') {
                i++;
                Map<String, Object> map = new LinkedHashMap<>();
                skip();
                if (s.charAt(i) == '}') { i++; return map; }
                while (true) {
                    skip();
                    String key = string();
                    skip();
                    i++;   // ':'
                    map.put(key, value());
                    skip();
                    if (s.charAt(i++) == '}') return map;
                }
            }
            if (c == '[') {
                i++;
                List<Object> list = new ArrayList<>();
                skip();
                if (s.charAt(i) == ']') { i++; return list; }
                while (true) {
                    list.add(value());
                    skip();
                    if (s.charAt(i++) == ']') return list;
                }
            }
            if (c == '"') return string();
            if (s.startsWith("true", i)) { i += 4; return Boolean.TRUE; }
            if (s.startsWith("false", i)) { i += 5; return Boolean.FALSE; }
            if (s.startsWith("null", i)) { i += 4; return null; }
            int start = i;
            while (i < s.length() && "+-0123456789.eE".indexOf(s.charAt(i)) >= 0) i++;
            return Double.parseDouble(s.substring(start, i));
        }

        private String string() {
            StringBuilder b = new StringBuilder();
            i++;   // opening quote
            while (true) {
                char c = s.charAt(i++);
                if (c == '"') return b.toString();
                if (c == '\\') {
                    char e = s.charAt(i++);
                    switch (e) {
                        case 'n': b.append('\n'); break;
                        case 't': b.append('\t'); break;
                        case 'r': b.append('\r'); break;
                        case 'b': b.append('\b'); break;
                        case 'f': b.append('\f'); break;
                        case 'u': b.append((char) Integer.parseInt(s.substring(i, i + 4), 16)); i += 4; break;
                        default: b.append(e); break;
                    }
                } else
                    b.append(c);
            }
        }

        private void skip() {
            while (i < s.length() && Character.isWhitespace(s.charAt(i))) i++;
        }
    }
}
