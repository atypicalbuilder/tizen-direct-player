using System;
using System.Collections.Generic;
using System.Linq;
using Ru7100.Core.Ui;
using Ru7100.TvUi;
using Xunit;
using Xunit.Abstractions;

namespace Ru7100.Tests.Ui
{
    public class NuiStackOrderTests
    {
        private readonly ITestOutputHelper output;
        public NuiStackOrderTests(ITestOutputHelper output) => this.output = output;
        private readonly NuiStackOrder stack = new NuiStackOrder();

        // Replay the painter's "insert just after the previous view" operation, leaving parked views in place.
        private int Reorder(string[] before, string[] after)
        {
            var stage = before.Concat(after.Except(before)).ToList();
            stack.Begin(after.Length);
            for (var i = 0; i < after.Length; i++)
                stack.Add(i, Array.IndexOf(before, after[i]));
            var keep = stack.Finish();
            var moved = 0;
            for (var i = 0; i < after.Length; i++)
            {
                if (keep[i]) continue;
                if (before.Contains(after[i])) moved++;
                stage.Remove(after[i]);
                stage.Insert(i == 0 ? 0 : stage.IndexOf(after[i - 1]) + 1, after[i]);
            }
            Assert.Equal(after, stage.Where(after.Contains).ToArray());
            return moved;
        }

        [Fact]
        public void RaisingThePreviewLeavesTheOtherRowsInPlace()
        {
            var h = HomeLayoutAuditTests.RichHome();
            var home = new HomeViewModel();
            h.Shell.Start(home);
            h.Wait(600);
            string[] Keys() => UiLayout.Build(h.Shell).Nodes.Where(n => n.Kind != UiNodeKind.Trailer).Select(n => n.Key).ToArray();
            var row = Keys();
            h.Shell.Services.LastInteractionMs = h.Shell.NowMs;
            h.Wait(h.Shell.Services.CardPopDelayMs + 300);
            Assert.NotNull(home.PoppedTile);
            var pop = Keys();
            var count = Reorder(row, pop);
            output.WriteLine($"Reordered {count} of {pop.Intersect(row).Count()} retained views");
            Assert.InRange(count, 1, 14);
            Assert.Equal(count, Reorder(pop, row));
            Assert.Equal(0, Reorder(row, row));
        }

        [Fact]
        public void ReusedScratchHandlesReversalsInsertionsAndRemovals()
        {
            var random = new Random(42);
            var keys = Enumerable.Range(0, 48).Select(i => i.ToString()).ToArray();
            var previous = Array.Empty<string>();
            for (var i = 0; i < 100; i++)
            {
                var next = keys.OrderBy(_ => random.Next()).Take(random.Next(keys.Length)).ToArray();
                Reorder(previous, next);
                previous = next;
            }
        }
    }
}
