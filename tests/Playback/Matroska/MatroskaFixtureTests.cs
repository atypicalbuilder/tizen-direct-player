using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using Ru7100.Core.Playback.Matroska;
using Xunit;

namespace Ru7100.Tests.Playback.Matroska
{
    /// MatroskaSubtitleScanner on a real file written by ffmpeg (CRC-32 first in every Cluster, as ffmpeg writes them).
    /// Fixtures/two-styles.mkv is 5 s of black 64x36 video plus the made-up Fixtures/two-styles.ass, made with:
    ///
    ///   ffmpeg -f lavfi -i color=c=black:s=64x36:r=10:d=5 -i two-styles.ass -map 0:v -map 1:s -c:v libx264 -preset ultrafast
    ///     -crf 51 -g 10 -pix_fmt yuv420p -c:s ass -metadata:s:s:0 language=eng -map_metadata -1 -fflags +bitexact
    ///     -flags:v +bitexact -cluster_time_limit 1000 two-styles.mkv
    public class MatroskaFixtureTests
    {
        private static readonly byte[] File = Read("two-styles.mkv");

        private static readonly string[] Events =
        {
            "0,0,Default,,0,0,0,,{\\i1}Made-up{\\i0} first line",
            "1,1,Sign,,0,0,0,,{\\pos(320,40)\\fad(90,0)\\c&H00FFFF&\\t(90,257,\\3c&H101010&)}Lake Road",
            "2,0,Default,,0,0,0,,Second line\\Nwith a break",
        };
        private static readonly long[] Starts = { 500, 1000, 2500 };
        private static readonly long[] Durations = { 1500, 2500, 1500 };

        private static byte[] Read(string name, [CallerFilePath] string caller = "") =>
            System.IO.File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(caller), "Fixtures", name));

        private static MatroskaSubtitleTrack OnlyTrack(MatroskaSubtitleScanner scanner) => Assert.Single(scanner.Tracks);

        private static void AssertEvents(MatroskaSubtitleScanner scanner, IEnumerable<int> which)
        {
            var track = OnlyTrack(scanner);
            var blocks = scanner.Blocks(track.Number, long.MinValue, long.MaxValue);
            var expected = which.ToList();
            Assert.Equal(expected.Select(k => Starts[k]), blocks.Select(b => b.StartMs));
            Assert.Equal(expected.Select(k => Durations[k]), blocks.Select(b => b.DurationMs));
            Assert.Equal(expected.Select(k => Events[k]), blocks.Select(b => b.Text));
        }

        [Fact]
        public void TheAssTrackAndItsHeaderAreRead()
        {
            var scanner = new MatroskaSubtitleScanner();
            scanner.Feed(0, File, 0, File.Length);

            var track = OnlyTrack(scanner);
            Assert.Equal("S_TEXT/ASS", track.CodecId);
            Assert.True(track.IsAss);
            Assert.Equal(0, track.Order);
            Assert.Equal("eng", track.Language);
            Assert.StartsWith("[Script Info]", track.Header);
            Assert.Contains("[V4+ Styles]", track.Header);
            Assert.Contains("\nStyle: Sign,Sans,18,", track.Header);
            Assert.Contains("[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text", track.Header);
            Assert.DoesNotContain("Dialogue:", track.Header);
            AssertEvents(scanner, new[] { 0, 1, 2 });
            Assert.Equal(0, scanner.RecoveredErrors);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(5)]
        [InlineData(64)]
        public void AnyChunkingGivesTheSameEvents(int chunk)
        {
            var scanner = new MatroskaSubtitleScanner();
            MatroskaSubtitleScannerTests.Feed(scanner, File, 0, File.Length, () => chunk);
            AssertEvents(scanner, new[] { 0, 1, 2 });
        }

        [Fact]
        public void AFeedFromAnyOffsetPicksUpAtTheNextCluster()
        {
            var clusters = Find(new byte[] { 0x1F, 0x43, 0xB6, 0x75 });
            Assert.Equal(5, clusters.Count);
            // Each event's cluster: the last Cluster that starts before its text.
            var eventClusters = Events.Select(text => clusters.Last(start => start < Find(Encoding.UTF8.GetBytes(text)).Single())).ToArray();

            for (var from = clusters[0] + 1; from < File.Length; from++)
            {
                var scanner = new MatroskaSubtitleScanner();
                scanner.Feed(0, File, 0, clusters[0]);
                scanner.Feed(from, File, from, File.Length - from);
                var expected = Enumerable.Range(0, Events.Length).Where(k => eventClusters[k] >= from);
                AssertEvents(scanner, expected);
            }
        }

        [Fact]
        public void AFeedFromTheMiddleInSingleBytesFindsTheCluster()
        {
            var clusters = Find(new byte[] { 0x1F, 0x43, 0xB6, 0x75 });
            var scanner = new MatroskaSubtitleScanner();
            MatroskaSubtitleScannerTests.Feed(scanner, File, 0, clusters[0], () => 1);
            MatroskaSubtitleScannerTests.Feed(scanner, File, clusters[1] - 3, File.Length, () => 1);
            AssertEvents(scanner, new[] { 2 });
        }

        private static List<int> Find(byte[] pattern)
        {
            var found = new List<int>();
            for (var k = 0; k + pattern.Length <= File.Length; k++)
            {
                var match = true;
                for (var j = 0; j < pattern.Length && match; j++)
                    match = File[k + j] == pattern[j];
                if (match)
                    found.Add(k);
            }
            return found;
        }
    }
}
