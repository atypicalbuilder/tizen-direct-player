using System;
using System.Linq;
using Ru7100.Core.Ui;
using Xunit;

namespace Ru7100.Tests.Ui
{
    public class HomeTransitionTests
    {
        private static (UiHarness H, HomeViewModel Home, UiAnimator Animator) Start()
        {
            var h = LayoutGridTests.FullHome();
            var home = new HomeViewModel();
            h.Shell.Start(home);
            h.Wait(600);
            var animator = new UiAnimator();
            var target = UiLayout.Build(h.Shell);
            animator.Step(target, -600);
            animator.Step(target, 0);
            return (h, home, animator);
        }

        [Fact]
        public void HeadingTravelsWithItsRowWhenReturningFromThePeek()
        {
            var (h, home, animator) = Start();
            h.Press(RemoteKey.Down);
            var lower = UiLayout.Build(h.Shell);
            animator.Step(lower, 0);
            animator.Step(lower, 500);
            h.Press(RemoteKey.Up);
            var upper = UiLayout.Build(h.Shell);
            for (var ms = 0; ms <= 200; ms += 8)
            {
                var frame = animator.Step(upper, 500 + ms);
                var title = frame.Nodes.Single(n => n.Key == "row:continue:title");
                var card = frame.Nodes.Single(n => n.Key == "row:continue:0:ph");
                Assert.True(title.Y + title.H <= card.Y, $"at {ms}ms heading ends at {title.Y + title.H}, card starts at {card.Y}");
            }
        }

        [Fact]
        public void FocusBackingStaysUnderTheMovingCardEvenWhenReversing()
        {
            var (h, home, animator) = Start();
            var now = 0;
            foreach (var key in new[] { RemoteKey.Down, RemoteKey.Right, RemoteKey.Right, RemoteKey.Left, RemoteKey.Up })
            {
                h.Shell.HandleKey(key);
                var target = UiLayout.Build(h.Shell);
                for (var i = 0; i < 10; i++, now += 8)
                {
                    var frame = animator.Step(target, now);
                    foreach (var ring in frame.Nodes.Where(n => n.Key.StartsWith("row:") && n.Key.EndsWith(":ring") && n.Opacity > 0.01))
                    {
                        var card = frame.Nodes.Single(n => n.Key == ring.Key.Substring(0, ring.Key.Length - 4) + "ph");
                        Assert.True(Math.Abs(ring.X + UiScale.FocusRing - card.X) <= 1 && Math.Abs(ring.Y + UiScale.FocusRing - card.Y) <= 1
                            && Math.Abs(ring.W - 2 * UiScale.FocusRing - card.W) <= 1 && Math.Abs(ring.H - 2 * UiScale.FocusRing - card.H) <= 1,
                            $"{key} at {now}ms {ring.Key} at {ring.X},{ring.Y}, card at {card.X},{card.Y}");
                    }
                }
            }
        }

        [Fact]
        public void PreviewNeverCoversHeadingOrDrawsControlsOutsideItsPanel()
        {
            var (h, home, animator) = Start();
            h.Shell.Services.LastInteractionMs = h.Shell.NowMs;
            for (var tick = 0; home.PoppedTile == null && tick < 30; tick++) h.Wait(100);
            Assert.NotNull(home.PoppedTile);
            var target = UiLayout.Build(h.Shell);
            for (var ms = 0; ms <= 400; ms += 8)
            {
                if (ms == 200)
                {
                    h.Wait(200);
                    target = UiLayout.Build(h.Shell);
                }
                var frame = animator.Step(target, ms);
                var title = frame.Nodes.Single(n => n.Key == "row:continue:title");
                var card = frame.Nodes.Single(n => n.Key == "row:continue:0:ph");
                Assert.True(title.Y + title.H <= card.Y, $"at {ms}ms heading ends at {title.Y + title.H}, preview starts at {card.Y}");
                foreach (var part in frame.Nodes.Where(n => n.Key.StartsWith("row:continue:0:card:") && n.Opacity > 0.01))
                    Assert.True(part.X >= card.X && part.X + part.W <= card.X + card.W && part.Y >= card.Y && part.Y + part.H <= card.Y + card.H,
                        $"{part.Key} outside preview at {ms}ms");
            }
            Assert.Contains(target.Nodes, n => n.Key == "row:continue:0:card:play");
        }
    }
}
