using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ru7100.Core.Ui;
using Xunit;

namespace Ru7100.Tests.Ui
{
    public sealed class SeekPreviewTests
    {
        private sealed class FakeSeekPreview : ISeekPreviewService
        {
            public bool Available { get; set; } = true;
            public IReadOnlyList<SeekChapter> Chapters { get; set; } = new[]
            {
                new SeekChapter { StartMs = 0, EndMs = 900_000, Title = "Opening" },
                new SeekChapter { StartMs = 900_000, Title = "Chapter 4 · Down in the Desert" }
            };
            public double BufferedFraction { get; set; } = 0.7;
            public Dictionary<long, string> Cached = new Dictionary<long, string>();
            public TaskCompletionSource<SeekPreviewResult> Pending;
            public bool Scrubbing;
            public int RequestCount;
            public event Action IndexReady;

            public void FireIndexReady() => IndexReady?.Invoke();
            public string ChapterAt(long positionMs) => Chapters.LastOrDefault(c => c.StartMs <= positionMs)?.Title;
            public void SetScrubbing(bool active) => Scrubbing = active;
            public string TryGetCached(long positionMs, out long actualTimeMs)
            {
                actualTimeMs = positionMs;
                return Cached.TryGetValue(positionMs, out var p) ? p : null;
            }
            public Task<SeekPreviewResult> RequestAsync(long positionMs, int scrubDirection, long stepMs, CancellationToken token)
            {
                RequestCount++;
                if (Cached.TryGetValue(positionMs, out var p))
                    return Task.FromResult(new SeekPreviewResult { ImagePath = p, ActualTimeMs = positionMs, ChapterTitle = ChapterAt(positionMs) });
                Pending = new TaskCompletionSource<SeekPreviewResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                return Pending.Task;
            }
        }

        [Fact]
        public async Task ScrubOverlayRendersPreviewCardChapterAndOriginMarker()
        {
            var h = new UiHarness();
            var preview = new FakeSeekPreview();
            preview.Cached[910_000] = "file:///tmp/scene-910.jpg";
            h.Shell.Services.SeekPreview = preview;
            var vm = h.StartEpisode(900_000);

            // Cached hit renders immediately with scene image, chapter title, delta, and origin dot.
            h.Press(RemoteKey.Right);
            Assert.True(vm.ScrubActive);
            Assert.True(preview.Scrubbing);
            Assert.Equal("file:///tmp/scene-910.jpg", vm.ScrubThumbnailUrl);
            Assert.False(vm.ScrubThumbnailLoading);
            Assert.Equal("Chapter 4 · Down in the Desert", vm.ScrubChapter);

            var frame = UiLayout.Build(h.Shell);
            Assert.Contains(frame.Nodes, n => n.Key == "scrub:card:img" && n.ImageUrl == "file:///tmp/scene-910.jpg");
            Assert.Contains(frame.Nodes, n => n.Key == "scrub:chapter" && n.Text == "Chapter 4 · Down in the Desert");
            Assert.Contains(frame.Nodes, n => n.Key == "scrub:bar:origin");
            Assert.Contains(frame.Nodes, n => n.Key == "scrub:bar:thumb");
            Assert.Contains(frame.Nodes, n => n.Key == "scrub:hint");
            Assert.DoesNotContain(frame.Nodes, n => n.Key == "subtitle");

            // Stepping to an uncached position shows the loading shimmer until decoded.
            h.Press(RemoteKey.Right);
            Assert.True(vm.ScrubThumbnailLoading);
            var loadingFrame = UiLayout.Build(h.Shell);
            Assert.Contains(loadingFrame.Nodes, n => n.Key == "scrub:card:loading");

            // When the decoder finishes, the card swaps straight to the decoded scene image.
            preview.Pending.SetResult(new SeekPreviewResult { ImagePath = "file:///tmp/scene-920.jpg", ActualTimeMs = 920_000, ChapterTitle = "Chapter 4 · Down in the Desert" });
            for (var i = 0; i < 100 && vm.ScrubThumbnailLoading; i++)
                await Task.Delay(20);
            h.Wait(50);
            Assert.False(vm.ScrubThumbnailLoading);
            Assert.Equal("file:///tmp/scene-920.jpg", vm.ScrubThumbnailUrl);

            // OK jumps to 920 s and exits scrub mode.
            h.Press(RemoteKey.Select);
            Assert.False(vm.ScrubActive);
            Assert.False(preview.Scrubbing);
            Assert.Contains("seek-to 920000", h.Player.Commands);
        }
    }
}
