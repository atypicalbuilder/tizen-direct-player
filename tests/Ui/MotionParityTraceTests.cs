using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Ru7100.Core.Ui;
using Xunit;

namespace Ru7100.Tests.Ui
{
    /// Golden traces of UiAnimator for the Android stage's Java motion engine (android/Java/MotionCore.java).
    /// Each script drives scripted target sequences through the C# animator and records every sampled frame; the
    /// Java replay (scripts/motion-parity.sh) runs the same steps and must match within 1 px and 0.01 opacity, with the
    /// same keys in the same order and the same IsAnimating. Set RU7100_MOTION_TRACE to choose the output file.
    public sealed class MotionParityTraceTests
    {
        private sealed class Step
        {
            public long T;
            public UiFrame Frame;     // null: sample the current target again
            public bool Reduced;
        }

        private sealed class Script
        {
            public string Name;
            public readonly List<Step> Steps = new List<Step>();
            private long now;
            private bool reduced;

            public Script(string name) { Name = name; }

            public Script At(long t, UiFrame frame)
            {
                now = t;
                Steps.Add(new Step { T = t, Frame = frame, Reduced = reduced });
                return this;
            }

            /// Samples (no new target) every `every` ms up to `until`.
            public Script Run(long until, int every = 16)
            {
                for (var t = now + every; t <= until; t += every)
                    Steps.Add(new Step { T = t, Reduced = reduced });
                now = until;
                return this;
            }

            public Script Reduce(bool on)
            {
                reduced = on;
                return this;
            }
        }

        private static UiNode N(string key, int x, int y, int w = 100, int h = 60, double o = 1, UiEnter enter = UiEnter.Fade, int move = 180, int enterMs = 180, int exit = 0) =>
            new UiNode { Key = key, Kind = UiNodeKind.Box, X = x, Y = y, W = w, H = h, Opacity = o, Enter = enter, MoveMs = move, EnterMs = enterMs, ExitMs = exit, Fill = "#FFFFFF" };

        private static UiFrame F(string screen, params UiNode[] nodes)
        {
            var f = new UiFrame { ScreenKey = screen };
            f.Nodes.AddRange(nodes);
            return f;
        }

        private static IEnumerable<Script> Scripts()
        {
            yield return new Script("enter-every-kind")
                .At(0, F("home",
                    N("fade", 10, 10), N("none", 200, 10, enter: UiEnter.None, o: 0.7), N("up", 400, 10, enter: UiEnter.SlideUp, enterMs: 200),
                    N("left", 600, 10, enter: UiEnter.SlideLeft, enterMs: 260), N("grow", 800, 10, 300, 200, enter: UiEnter.Grow, exit: 160),
                    N("slow", 10, 300, enterMs: 600, o: 0.5)))
                .Run(700);

            var a = F("home", N("card", 100, 200, 288, 432, move: 280));
            yield return new Script("glide")
                .At(0, a).Run(48)
                .At(50, F("home", N("card", 700, 200, 288, 432, move: 280))).Run(400, 16);

            yield return new Script("interrupt-mid-glide")
                .At(0, F("home", N("c", 0, 0, 200, 100, move: 280), N("d", 300, 0, 200, 100, move: 280)))
                .At(40, F("home", N("c", 500, 0, 200, 100, move: 280), N("d", 800, 0, 200, 100, move: 280))).Run(110, 10)
                .At(120, F("home", N("c", 200, 300, 260, 140, move: 450), N("d", 900, 300, 200, 100, move: 450))).Run(166, 23)
                .At(170, F("home", N("c", 1000, 300, 260, 140, move: 120), N("d", 900, 300, 200, 100, move: 120))).Run(800, 16);

            yield return new Script("resize")
                .At(0, F("home", N("bg", 600, 0, 1320, 640, move: 280, enter: UiEnter.None)))
                .At(30, F("home", N("bg", 600, 0, 1320, 380, move: 280, enter: UiEnter.None))).Run(200, 17)
                .At(210, F("home", N("bg", 0, 0, 1920, 1080, move: 450, enter: UiEnter.None))).Run(800, 16);

            yield return new Script("exit")
                .At(0, F("home", N("stay", 0, 0), N("fade", 100, 0, exit: 200), N("gone", 200, 0), N("top", 300, 0, exit: 120)))
                .Run(200)
                .At(210, F("home", N("stay", 0, 0))).Run(500, 16);

            yield return new Script("exiting-transparent")
                .At(0, F("home", N("stay", 0, 0), N("ghost", 100, 0, o: 0, exit: 300), N("half", 200, 0, o: 0.4, exit: 300)))
                .Run(200)
                .At(210, F("home", N("stay", 0, 0))).Run(250, 16)
                .At(260, F("home", N("stay", 10, 0))).Run(700, 16);

            yield return new Script("re-enter-while-exiting")
                .At(0, F("home", N("a", 0, 0), N("b", 100, 0, exit: 300), N("c", 200, 0)))
                .Run(200)
                .At(220, F("home", N("a", 0, 0), N("c", 200, 0))).Run(330, 16)
                .At(340, F("home", N("a", 0, 0), N("b", 150, 50, move: 240, exit: 300), N("c", 200, 0))).Run(700, 16);

            yield return new Script("replaced-key-z")
                .At(0, F("home", N("page", 0, 0, 1920, 1080, enter: UiEnter.None), N("hero:bg:A", 600, 0, 1320, 640, enterMs: 600, exit: 600, move: 280),
                    N("hero:fade", 600, 0, 1320, 640, enter: UiEnter.None), N("title", 96, 300, 600, 60)))
                .Run(700)
                .At(710, F("home", N("page", 0, 0, 1920, 1080, enter: UiEnter.None), N("hero:bg:B", 600, 0, 1320, 640, enterMs: 600, exit: 600, move: 280),
                    N("hero:fade", 600, 0, 1320, 640, enter: UiEnter.None), N("title", 96, 300, 600, 60)))
                .Run(1500, 16);

            yield return new Script("exit-at-end-and-middle")
                .At(0, F("home", N("a", 0, 0), N("b", 0, 100, exit: 200), N("c", 0, 200), N("d", 0, 300, exit: 250)))
                .Run(200)
                .At(200, F("home", N("c", 0, 200), N("a", 0, 0), N("e", 0, 400))).Run(600, 16);

            yield return new Script("screen-change")
                .At(0, F("home#1", N("bg", 0, 0, 1920, 1080, enter: UiEnter.None), N("card", 100, 100), N("exiting", 300, 100, exit: 400)))
                .Run(200)
                .At(200, F("home#1", N("bg", 0, 0, 1920, 1080, enter: UiEnter.None), N("card", 100, 100))).Run(260, 16)
                .At(260, F("details#2", N("bg", 0, 0, 1920, 1080, enter: UiEnter.None), N("card", 400, 100, move: 450, enter: UiEnter.Grow),
                    N("glyph", 50, 50, 34, 34, enter: UiEnter.None), N("new", 700, 300, enter: UiEnter.SlideUp)))
                .Run(700, 16)
                .At(710, F("home#3", N("bg", 0, 0, 1920, 1080, enter: UiEnter.None))).Run(1100, 16);

            yield return new Script("reduced-motion")
                .Reduce(true)
                .At(0, F("home", N("a", 0, 0, enter: UiEnter.SlideUp), N("b", 100, 0, exit: 300)))
                .Run(50)
                .At(60, F("home", N("a", 500, 300, 200, 200))).Run(200, 16)
                .At(210, F("other", N("a", 0, 0))).Run(300, 16)
                .Reduce(false)
                .At(310, F("other", N("a", 600, 0, move: 200))).Run(600, 16);

            yield return new Script("duplicate-and-null-keys")
                .At(0, F("home", N("a", 0, 0), N(null, 50, 50), N("a", 900, 900), N("b", 100, 0)))
                .Run(100)
                .At(110, F("home", N("b", 100, 0), N(null, 0, 0), N("a", 300, 0), N("b", 700, 700))).Run(500, 16);

            yield return new Script("opacity-only")
                .At(0, F("home", N("cap", 0, 0, o: 0), N("dim", 100, 0, o: 1)))
                .Run(300)
                .At(300, F("home", N("cap", 0, 0, o: 1, move: 280), N("dim", 100, 0, o: 0.2, move: 280))).Run(450, 16)
                .At(460, F("home", N("cap", 0, 0, o: 0.5, move: 280), N("dim", 100, 0, o: 0.2005, move: 280))).Run(900, 16);

            yield return new Script("content-only-mid-animation")
                .At(0, F("home", N("a", 0, 0, move: 300)))
                .At(10, F("home", N("a", 600, 0, move: 300))).Run(100, 16)
                .At(110, F("home", N("a", 600, 0, move: 120))).Run(160, 16)
                .At(170, F("home", N("a", 600, 0, move: 120))).Run(500, 16);

            yield return new Script("fade-interrupted-by-move")
                .At(0, F("home", N("art", 0, 0, 480, 270, enterMs: 600, move: 280, o: 0.6)))
                .Run(150)
                .At(160, F("home", N("art", 40, 0, 480, 270, enterMs: 600, move: 280, o: 0.6))).Run(800, 16);

            var held = new Script("held-key-scroll").At(0, Row(0));
            for (var i = 1; i <= 12; i++)
                held.Run(i * 40 - 8, 16).At(i * 40, Row(i));
            yield return held.Run(1200, 16);

            yield return new Script("zero-size-and-negative")
                .At(0, F("home", N("glow", 960, 540, 0, 0, enter: UiEnter.None), N("off", -500, -40, 288, 432), N("tiny", 10, 10, 1, 1, enter: UiEnter.Grow)))
                .Run(100)
                .At(100, F("home", N("glow", 520, 100, 880, 880, move: 500, o: 0.34), N("off", -800, -40, 288, 432, move: 280), N("tiny", 10, 10, 3, 3))).Run(700, 16);
        }

        /// Home row after `scroll` presses of Right: cards keyed by index glide left; cards entering and leaving at the
        /// edges fade (ExitMs 160 for non-text, 0 for text), like UiLayoutBrowse.HomeRowCards.
        private static UiFrame Row(int scroll)
        {
            var f = new UiFrame { ScreenKey = "home" };
            for (var i = Math.Max(0, scroll - 1); i <= scroll + 6; i++)
            {
                var x = 96 + (i - scroll) * 320;
                var focused = i == scroll;
                var grow = focused ? 17 : 0;
                f.Nodes.Add(N("row:a:" + i + ":ring", x - 4 - grow, 300 - 4 - grow, 296 + 2 * grow, 440 + 2 * grow, exit: 160));
                f.Nodes.Add(N("row:a:" + i + ":art", x - grow, 300 - grow, 288 + 2 * grow, 432 + 2 * grow, move: 280, exit: 160));
                f.Nodes.Add(N("row:a:" + i + ":alt", x - grow, 700, 288 + 2 * grow, 40, move: 280));
                if (!focused)
                    f.Nodes.Remove(f.Nodes[f.Nodes.Count - 3]);
            }
            return f;
        }

        [Fact]
        public void WritesAnimatorTraces()
        {
            var scripts = new List<object>();
            var frames = 0;
            foreach (var script in Scripts())
            {
                var animator = new UiAnimator();
                UiFrame current = null;
                var steps = new List<object>();
                foreach (var step in script.Steps)
                {
                    animator.ReducedMotion = step.Reduced;
                    if (step.Frame != null)
                        current = step.Frame;
                    var sampled = animator.Step(current, step.T);
                    frames++;
                    steps.Add(new
                    {
                        t = step.T,
                        reduced = step.Reduced,
                        frame = step.Frame == null ? null : new
                        {
                            screen = step.Frame.ScreenKey,
                            rtl = step.Frame.Rtl,
                            nodes = step.Frame.Nodes.Select(n => new
                            {
                                key = n.Key, x = n.X, y = n.Y, w = n.W, h = n.H, o = n.Opacity, enter = (int)n.Enter, move = n.MoveMs, enterMs = n.EnterMs, exit = n.ExitMs
                            }).ToList()
                        },
                        animating = animator.IsAnimating,
                        @out = sampled.Nodes.Select(n => new { key = n.Key, x = n.X, y = n.Y, w = n.W, h = n.H, o = n.Opacity }).ToList()
                    });
                }
                scripts.Add(new { name = script.Name, steps });
            }
            // The trace file is written only for scripts/motion-parity.sh (RU7100_MOTION_TRACE); a plain test run
            // checks the trace is substantial without touching the disk.
            var json = JsonConvert.SerializeObject(new { version = 1, scripts }, Formatting.None);
            var path = Environment.GetEnvironmentVariable("RU7100_MOTION_TRACE");
            if (!string.IsNullOrEmpty(path))
                File.WriteAllText(path, json);
            Assert.True(frames > 500);
            Assert.True(json.Length > 10_000);
        }
    }
}
