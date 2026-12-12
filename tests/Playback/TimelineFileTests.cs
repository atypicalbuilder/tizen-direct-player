using System;
using System.IO;
using System.Linq;
using Ru7100.Core.Playback;
using Xunit;

namespace Ru7100.Tests.Playback
{
    public class TimelineFileTests : IDisposable
    {
        private readonly string dir = Path.Combine(Path.GetTempPath(), "timeline-file-" + Guid.NewGuid().ToString("N"));

        public TimelineFileTests() => Directory.CreateDirectory(dir);
        public void Dispose() { try { Directory.Delete(dir, true); } catch (Exception) { } }

        [Fact]
        public void EntriesReachTheDiskWithTheirDateAndSurviveANewInstance()
        {
            var path = Path.Combine(dir, "trace.log");
            var timeline = new PlaybackTimeline(16) { File = new TimelineFile(path) };
            timeline.Add("recovery", "replace stalled source a at 610000");
            timeline.Add("open", "reason=stream_recovery resume=610000 landed=515000");
            timeline.File.Dispose();

            var again = new TimelineFile(path);
            again.Enqueue("2026-11-21T20:00:00.000Z run start pid=2");
            var lines = again.Tail(10);
            Assert.Equal(3, lines.Count);
            Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z recovery replace stalled source a at 610000$", lines[0]);
            Assert.EndsWith("open reason=stream_recovery resume=610000 landed=515000", lines[1]);
            Assert.Equal("run start pid=2", lines[2].Split(new[] { ' ' }, 2)[1]);
            Assert.Equal(new[] { lines[1] }, again.Tail(10, "open"));
        }

        [Theory]
        [InlineData("home")]
        [InlineData("preview")]
        public void NavigationReachesDiskBeforeTheRoutineFlush(string kind)
        {
            var path = Path.Combine(dir, "trace.log");
            using var file = new TimelineFile(path, flushEvery: TimeSpan.FromMinutes(1));
            var timeline = new PlaybackTimeline(16) { File = file };
            timeline.Add(kind, "transition");
            Assert.True(System.Threading.SpinWait.SpinUntil(() =>
                File.Exists(path) && File.ReadAllText(path).Contains(kind + " transition"), 3000));
        }

        [Fact]
        public void PastTheSizeLimitTheFileRotatesAndOnlyTwoFilesAreKept()
        {
            var path = Path.Combine(dir, "trace.log");
            var file = new TimelineFile(path, maxBytes: 4096);
            for (var i = 0; i < 300; i++)
            {
                file.Enqueue($"2026-11-21T20:00:00.000Z sample n={i} " + new string('x', 40));
                file.Flush();
            }
            Assert.True(File.Exists(path + ".previous"));
            Assert.Equal(2, Directory.GetFiles(dir).Length);
            Assert.True(new FileInfo(path).Length <= 4096);
            var tail = file.Tail(1000);
            Assert.EndsWith("n=299 " + new string('x', 40), tail.Last());
            // Newest lines in order across the two files, no gaps.
            var numbers = tail.Select(l => int.Parse(l.Split(' ')[2].Substring(2))).ToList();
            Assert.Equal(Enumerable.Range(numbers[0], numbers.Count), numbers);
        }

        [Fact]
        public void AFullQueueDropsTheOldestLinesAndCountsThem()
        {
            var file = new TimelineFile(Path.Combine(dir, "trace.log"));
            for (var i = 0; i < TimelineFile.MaxPending + 7; i++)
                file.Enqueue("2026-11-21T20:00:00.000Z sample n=" + i);
            Assert.Equal(7, file.Dropped);
            Assert.EndsWith("n=7", file.Tail(TimelineFile.MaxPending).First());
        }

        [Fact]
        public void AnUnwritableFileNeverThrows()
        {
            var file = new TimelineFile(Path.Combine(dir, "missing", "trace.log"));
            file.Enqueue("2026-11-21T20:00:00.000Z run start");
            file.Flush();
            Assert.Equal(1, file.Dropped);
            Assert.Empty(file.Tail(10));
        }
    }
}
