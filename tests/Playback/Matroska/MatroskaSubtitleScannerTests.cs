using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ru7100.Core.Playback.Matroska;
using Xunit;
using Xunit.Abstractions;

namespace Ru7100.Tests.Playback.Matroska
{
    /// MatroskaSubtitleScanner on a synthetic file: tracks, timings and text, any chunking, out-of-order ranges, resync,
    /// dedup, bounded memory and malformed input.
    public class MatroskaSubtitleScannerTests
    {
        private static readonly SyntheticMkv File = new SyntheticMkv();
        private static readonly int[] TextTracks = { 3, 4, 5 };
        private readonly ITestOutputHelper output;

        public MatroskaSubtitleScannerTests(ITestOutputHelper output) => this.output = output;

        // ---- Helpers ----

        /// Feeds bytes [from, to) in chunks, each copied into a scratch buffer at an odd index that is overwritten
        /// afterwards, as the media server reuses its read buffer.
        internal static void Feed(MatroskaSubtitleScanner scanner, byte[] file, long from, long to, Func<int> chunk)
        {
            var scratch = new byte[(64 << 10) + 16];
            for (var at = from; at < to;)
            {
                var n = (int)Math.Min(Math.Min(chunk(), to - at), 64 << 10);
                Buffer.BlockCopy(file, (int)at, scratch, 3, n);
                scanner.Feed(at, scratch, 3, n);
                for (var k = 3; k < 3 + n; k++)
                    scratch[k] = 0x1F;
                at += n;
            }
        }

        private static void Feed(MatroskaSubtitleScanner scanner, long from, long to, int chunk = 64 << 10) =>
            Feed(scanner, File.Bytes, from, to, () => chunk);

        private static void FeedWhole(MatroskaSubtitleScanner scanner, int chunk = 64 << 10) => Feed(scanner, 0, File.Bytes.Length, chunk);

        internal static List<string> Stored(MatroskaSubtitleScanner scanner, IEnumerable<int> tracks)
        {
            var keys = new List<string>();
            foreach (var track in tracks)
            {
                var blocks = scanner.Blocks(track, long.MinValue, long.MaxValue);
                for (var k = 1; k < blocks.Count; k++)
                    Assert.True(blocks[k - 1].StartMs <= blocks[k].StartMs, "blocks are sorted by start");
                foreach (var block in blocks)
                    keys.Add($"#{block.Track} {block.StartMs}+{block.DurationMs} {block.Text}");
            }
            keys.Sort(StringComparer.Ordinal);
            return keys;
        }

        private static List<string> Stored(MatroskaSubtitleScanner scanner) => Stored(scanner, TextTracks);

        private static List<string> Expected(Func<ExpectedBlock, bool> filter = null)
        {
            var keys = File.ExpectedKeys(filter).ToList();
            keys.Sort(StringComparer.Ordinal);
            return keys;
        }

        // ---- Whole file ----

        [Fact]
        public void TracksAreListedInFileOrderWithTheirHeaders()
        {
            var scanner = new MatroskaSubtitleScanner();
            FeedWhole(scanner);

            Assert.True(scanner.TracksKnown);
            var tracks = scanner.Tracks;
            Assert.Equal(new[] { 3, 4, 6, 5 }, tracks.Select(t => t.Number));
            Assert.Equal(new[] { 0, 1, 2, 3 }, tracks.Select(t => t.Order));

            var full = tracks[0];
            Assert.Equal("S_TEXT/ASS", full.CodecId);
            Assert.True(full.IsAss);
            Assert.False(full.IsSrt);
            Assert.Equal("eng", full.Language);
            Assert.Null(full.LanguageBcp47);
            Assert.Equal("Full", full.Name);
            Assert.True(full.IsDefault);
            Assert.False(full.IsForced);
            // zlib-compressed CodecPrivate (scope 3), CRLF turned into LF.
            Assert.Equal(SyntheticMkv.AssHeader.Replace("\r", ""), full.Header);
            Assert.Contains("[V4+ Styles]", full.Header);

            var signs = tracks[1];
            Assert.Equal("fre", signs.Language);
            Assert.Equal("fr-CA", signs.LanguageBcp47);
            Assert.Equal("Signs", signs.Name);
            Assert.False(signs.IsDefault);
            Assert.True(signs.IsForced);
            // Header stripping applies to frames only (default scope), so CodecPrivate is read as stored.
            Assert.Equal(SyntheticMkv.AssHeader.Replace("\r", ""), signs.Header);

            var bitmap = tracks[2];
            Assert.Equal("S_HDMV/PGS", bitmap.CodecId);
            Assert.False(bitmap.IsAss || bitmap.IsSrt);
            Assert.Null(bitmap.Header);
            Assert.Empty(scanner.Blocks(6, long.MinValue, long.MaxValue));

            var srt = tracks[3];
            Assert.True(srt.IsSrt);
            Assert.Equal("eng", srt.Language); // absent Language means "eng"
            Assert.True(srt.IsDefault);        // absent FlagDefault means true
            Assert.Null(srt.Name);
        }

        [Fact]
        public void EveryBlockComesOutWithItsTimesAndText()
        {
            var scanner = new MatroskaSubtitleScanner();
            FeedWhole(scanner);

            Assert.Equal(Expected(), Stored(scanner));
            Assert.Equal(0, scanner.RecoveredErrors);

            var signs = scanner.Blocks(4, long.MinValue, long.MaxValue);
            Assert.Equal(new long[] { 800, 6300 }, signs.Select(b => b.StartMs));
            Assert.Equal(new long[] { 1500, 4000 }, signs.Select(b => b.DurationMs));
            Assert.StartsWith("10,0,Sign,,0,0,0,,{\\an8\\pos(320,40)\\fs12", signs[0].Text);
            Assert.True(signs[0].Text.Length > 110, "long override-tag lines arrive whole");

            var full = scanner.Blocks(3, long.MinValue, long.MaxValue);
            Assert.Equal(5900, full.Single(b => b.Text.Contains("before its cluster")).StartMs); // negative relative timecode
            Assert.Equal("Primera línea\nsegunda línea", scanner.Blocks(5, 1200, 1200).Single().Text);
        }

        [Fact]
        public void AnUnknownSizeSegmentReadsTheSame()
        {
            var file = new SyntheticMkv(unknownSizeSegment: true);
            var scanner = new MatroskaSubtitleScanner();
            Feed(scanner, file.Bytes, 0, file.Bytes.Length, () => 4096);
            Assert.Equal(4, scanner.Tracks.Count);
            var expected = file.ExpectedKeys().ToList();
            expected.Sort(StringComparer.Ordinal);
            Assert.Equal(expected, Stored(scanner));
        }

        [Theory]
        [InlineData(1)]
        [InlineData(7)]
        [InlineData(65536)]
        public void ChunkSizeDoesNotChangeTheResult(int chunk)
        {
            var scanner = new MatroskaSubtitleScanner();
            FeedWhole(scanner, chunk);
            Assert.Equal(Expected(), Stored(scanner));
            Assert.Equal(4, scanner.Tracks.Count);
            Assert.Equal(0, scanner.RecoveredErrors);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        public void RandomChunkSizesDoNotChangeTheResult(int seed)
        {
            var random = new Random(seed);
            var scanner = new MatroskaSubtitleScanner();
            Feed(scanner, File.Bytes, 0, File.Bytes.Length, () => random.Next(4) == 0 ? random.Next(1, 16) : random.Next(1, 70000));
            Assert.Equal(Expected(), Stored(scanner));
            Assert.Equal(0, scanner.RecoveredErrors);
        }

        [Fact]
        public void VideoPayloadsAreSkippedWithoutCopying()
        {
            var scanner = new MatroskaSubtitleScanner();
            FeedWhole(scanner, 1);
            output.WriteLine($"file {File.Bytes.Length} bytes, video {File.VideoBytes}, buffered {scanner.BufferedBytes}");
            Assert.True(File.VideoBytes > 500000);
            Assert.InRange(scanner.BufferedBytes, 1, 8192);
        }

        [Fact]
        public void FeedingTheSameBytesAgainStoresNothingNew()
        {
            var scanner = new MatroskaSubtitleScanner();
            FeedWhole(scanner);
            var version = scanner.Version;
            Assert.True(version > 0);

            FeedWhole(scanner, 5000);
            Feed(scanner, File.ClusterStarts[1] - 100, File.ClusterEnds[2] + 7);

            Assert.Equal(version, scanner.Version);
            Assert.Equal(Expected(), Stored(scanner));
        }

        // ---- Out of order ----

        [Theory]
        [InlineData(1)]
        [InlineData(4096)]
        [InlineData(65536)]
        public void OutOfOrderRangesResyncAtTheNextCluster(int chunk)
        {
            var scanner = new MatroskaSubtitleScanner();
            var signs = File.Expected.Single(b => b.Track == 4 && b.Cluster == 0);
            var a = signs.EndOffset + 40000; // inside the 80 kB video block after the first sign
            Feed(scanner, 0, a, chunk);
            Assert.Equal(Expected(b => b.Cluster == 0 && b.EndOffset <= a), Stored(scanner));
            Assert.Equal(2, Stored(scanner).Count);

            // The player seeks into the middle of Cluster 1: nothing until the next Cluster (planted IDs are rejected).
            var b1 = File.ClusterStarts[1] + 50000;
            Feed(scanner, b1, File.Bytes.Length, chunk);
            Assert.Equal(Expected(b => (b.Cluster == 0 && b.EndOffset <= a) || b.Cluster >= 2), Stored(scanner));

            // Back into Cluster 0, past where the first reading stopped: Cluster 1 comes in whole, even though the last
            // video block before it ends in a Cluster ID.
            Feed(scanner, a + 20000, File.ClusterStarts[2] + 100, chunk);
            Assert.Equal(Expected(b => (b.Cluster == 0 && b.EndOffset <= a) || b.Cluster >= 1), Stored(scanner));

            FeedWhole(scanner, chunk);
            Assert.Equal(Expected(), Stored(scanner));
            Assert.Equal(0, scanner.RecoveredErrors);
        }

        [Theory]
        [InlineData(1, 1000)]
        [InlineData(4096, 1000)]
        [InlineData(65536, 1000)]
        [InlineData(65536, 0)]
        public void AReadingInterruptedByATailReadResumesWhereItStopped(int chunk, int overlap)
        {
            var scanner = new MatroskaSubtitleScanner();
            var signs = File.Expected.Single(b => b.Track == 4 && b.Cluster == 0);
            var a = signs.EndOffset + 40000;
            Feed(scanner, 0, a, chunk);
            Feed(scanner, File.CuesStart, File.Bytes.Length, chunk); // the player reads the Cues at the tail
            Feed(scanner, a - overlap, File.Bytes.Length, chunk);    // and comes back where it was
            Assert.Equal(Expected(), Stored(scanner));
        }

        [Fact]
        public void BytesBeforeTheHeaderAreIgnoredUntilTheHeaderArrives()
        {
            var scanner = new MatroskaSubtitleScanner();
            Feed(scanner, File.ClusterStarts[1] - 5000, File.Bytes.Length);
            Assert.False(scanner.TracksKnown);
            Assert.Empty(scanner.Tracks);
            Assert.Equal(0, scanner.Version);

            Feed(scanner, 0, File.ClusterStarts[0] + 10);
            Assert.True(scanner.TracksKnown);
            Assert.Empty(Stored(scanner));

            Feed(scanner, File.ClusterStarts[1] - 5000, File.Bytes.Length);
            Assert.Equal(Expected(b => b.Cluster >= 1), Stored(scanner));
        }

        [Theory]
        [InlineData(1)]
        [InlineData(65536)]
        public void ACandidateClusterIdInsideVideoIsRejected(int chunk)
        {
            Assert.Equal(6, File.FakeClusterIds.Count);
            foreach (var fake in File.FakeClusterIds)
            {
                var scanner = new MatroskaSubtitleScanner();
                Feed(scanner, 0, File.ClusterStarts[0], chunk);
                Feed(scanner, fake - 2, File.Bytes.Length, chunk);
                var next = File.ClusterStarts.First(start => start > fake);
                Assert.Equal(Expected(b => File.ClusterStarts[b.Cluster] >= next), Stored(scanner));
                Assert.Equal(0, scanner.RecoveredErrors);
            }
        }

        [Theory]
        [InlineData(1)]
        [InlineData(3)]
        [InlineData(65536)]
        public void TheClusterRightAfterARejectedCandidateIsFound(int chunk)
        {
            // The video block before Cluster 1 ends in 1F 43 B6 75: that candidate swallows the real ID as its size, fails,
            // and the bytes it consumed are scanned again.
            var scanner = new MatroskaSubtitleScanner();
            Feed(scanner, 0, File.ClusterStarts[0], chunk);
            Feed(scanner, File.ClusterStarts[1] - 10, File.Bytes.Length, chunk);
            Assert.Equal(Expected(b => b.Cluster >= 1), Stored(scanner));
        }

        [Fact]
        public void AFileThatIsNotMatroskaIsIgnoredUntilReset()
        {
            var mp4 = new byte[200000];
            new Random(5).NextBytes(mp4);
            new byte[] { 0, 0, 0, 0x20, (byte)'f', (byte)'t', (byte)'y', (byte)'p' }.CopyTo(mp4, 0);
            var scanner = new MatroskaSubtitleScanner();
            Feed(scanner, mp4, 0, mp4.Length, () => 65536);
            FeedWhole(scanner);
            Assert.False(scanner.TracksKnown);
            Assert.Equal(0, scanner.BufferedBytes);

            scanner.Reset();
            FeedWhole(scanner);
            Assert.Equal(Expected(), Stored(scanner));
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        [InlineData(6)]
        [InlineData(7)]
        [InlineData(8)]
        public void MalformedInputNeverThrowsAndAResetRecovers(int seed)
        {
            var random = new Random(seed);
            var bytes = (byte[])File.Bytes.Clone();
            // Damage the header for some seeds, the clusters for all.
            var damages = 40 + random.Next(40);
            for (var k = 0; k < damages; k++)
            {
                var at = seed % 2 == 0 && k < 5 ? random.Next(0, (int)File.ClusterStarts[0]) : random.Next(bytes.Length);
                var length = random.Next(1, 24);
                for (var j = at; j < at + length && j < bytes.Length; j++)
                    bytes[j] = (byte)random.Next(256);
            }
            var scanner = new MatroskaSubtitleScanner();
            for (var pass = 0; pass < 30; pass++)
            {
                var from = pass == 0 ? 0 : random.Next(bytes.Length);
                var to = Math.Min(bytes.Length, from + random.Next(1, 300000));
                Feed(scanner, bytes, from, to, () => random.Next(1, 9000));
                scanner.Blocks(3, 0, 100000);
            }
            output.WriteLine($"seed {seed}: tracks {scanner.Tracks.Count}, version {scanner.Version}, recovered {scanner.RecoveredErrors}");
            Assert.Equal(0, scanner.RecoveredErrors);
            foreach (var track in scanner.Tracks)
                Assert.True(scanner.Blocks(track.Number, long.MinValue, long.MaxValue).Count <= MatroskaSubtitleScanner.DefaultMaxBlocksPerTrack);

            scanner.Reset();
            FeedWhole(scanner, 9000);
            Assert.Equal(Expected(), Stored(scanner));
        }

        // ---- Queries and store ----

        [Fact]
        public void BlocksReturnsWhatShowsDuringTheWindow()
        {
            var scanner = new MatroskaSubtitleScanner();
            FeedWhole(scanner);

            // Track 3: 500+2000, 2500+1000 (twice), 3100+900, 5900+700, 6600+400, 9200+1200.
            Assert.Equal(new long[] { 2500, 2500 }, scanner.Blocks(3, 2600, 2600).Select(b => b.StartMs));
            Assert.Equal(new long[] { 2500, 2500 }, scanner.Blocks(3, 2500, 2500).Select(b => b.StartMs)); // 500 ends at 2500
            Assert.Equal(new long[] { 500 }, scanner.Blocks(3, 2499, 2499).Select(b => b.StartMs));
            Assert.Empty(scanner.Blocks(3, 4000, 5899));
            Assert.Equal(new long[] { 3100, 5900 }, scanner.Blocks(3, 3999, 5900).Select(b => b.StartMs));
            Assert.Equal(7, scanner.Blocks(3, 0, 100000).Count);
            Assert.Empty(scanner.Blocks(3, 100, 50));
            Assert.Empty(scanner.Blocks(99, 0, 100000));
        }

        [Fact]
        public void ABlockWithoutADurationLastsUntilTheNextBlockOrTenSeconds()
        {
            var scanner = new MatroskaSubtitleScanner();
            FeedWhole(scanner);
            // Track 5 SimpleBlocks: 3200 (the next block starts at 3900) and 5000 (the next starts at 12000, within 10 s).
            var first = scanner.Blocks(5, 3500, 3500).Single();
            Assert.Equal(3200, first.StartMs);
            Assert.Equal(700, first.DurationMs);
            var second = scanner.Blocks(5, 11999, 11999).Single();
            Assert.Equal(5000, second.StartMs);
            Assert.Equal(7000, second.DurationMs);
            Assert.Equal(new long[] { 12000 }, scanner.Blocks(5, 12000, 12000).Select(b => b.StartMs));
        }

        [Fact]
        public void AnUnknownDurationIsCappedAtTenSeconds()
        {
            var file = SingleTrackFile(new[] { (0L, -1L, "only"), (30000L, 1000L, "much later") }, "S_TEXT/UTF8");
            var scanner = new MatroskaSubtitleScanner();
            scanner.Feed(0, file, 0, file.Length);
            var only = scanner.Blocks(1, 0, 0).Single();
            Assert.Equal(MatroskaSubtitleScanner.UnknownDurationMs, only.DurationMs);
            Assert.Empty(scanner.Blocks(1, 10000, 29999));
        }

        [Fact]
        public void StoredBlocksPerTrackAreCapped()
        {
            var events = Enumerable.Range(0, 120).Select(k => ((long)k * 100, 50L, "cue " + k)).ToArray();
            var file = SingleTrackFile(events, "S_TEXT/UTF8");
            var scanner = new MatroskaSubtitleScanner(50);
            scanner.Feed(0, file, 0, file.Length);
            var stored = scanner.Blocks(1, long.MinValue, long.MaxValue);
            Assert.InRange(stored.Count, 40, 50);
            Assert.Equal("cue 119", stored[stored.Count - 1].Text);
            Assert.DoesNotContain(stored, b => b.Text == "cue 0");
        }

        [Fact]
        public void OversizedBlocksAndHeadersAreSkippedWithoutBuffering()
        {
            var file = SingleTrackFile(new[] { (0L, 500L, "before"), (1000L, 500L, new string('x', 300 << 10)), (2000L, 500L, "after") },
                "S_TEXT/UTF8");
            var scanner = new MatroskaSubtitleScanner();
            Feed(scanner, file, 0, file.Length, () => 7000);
            Assert.Equal(new[] { "before", "after" }, scanner.Blocks(1, long.MinValue, long.MaxValue).Select(b => b.Text));
            Assert.InRange(scanner.BufferedBytes, 1, 4096);

            // A CodecPrivate over 1 MiB: the track is listed without a header, and its blocks are still read.
            var big = SingleTrackFile(new[] { (0L, 500L, "0,0,Default,,0,0,0,,line") }, "S_TEXT/ASS", new byte[(1 << 20) + 1]);
            scanner.Reset();
            scanner.Feed(0, big, 0, big.Length);
            var track = Assert.Single(scanner.Tracks);
            Assert.True(track.IsAss);
            Assert.Null(track.Header);
            Assert.Single(scanner.Blocks(1, 0, 0));
        }

        [Fact]
        public void ResetForgetsEverything()
        {
            var scanner = new MatroskaSubtitleScanner();
            FeedWhole(scanner);
            var version = scanner.Version;
            scanner.Reset();
            Assert.False(scanner.TracksKnown);
            Assert.Empty(scanner.Tracks);
            Assert.Empty(Stored(scanner));
            Assert.True(scanner.Version > version);

            FeedWhole(scanner, 7);
            Assert.Equal(Expected(), Stored(scanner));
        }

        [Fact]
        public void TheTracksSnapshotCannotBeChanged()
        {
            var scanner = new MatroskaSubtitleScanner();
            FeedWhole(scanner);
            var tracks = scanner.Tracks;
            Assert.False(tracks is MatroskaSubtitleTrack[]);
            Assert.Throws<NotSupportedException>(() => ((IList<MatroskaSubtitleTrack>)tracks)[0] = null);
        }

        [Fact]
        public async Task QueriesWhileFeedingAreSafe()
        {
            var scanner = new MatroskaSubtitleScanner();
            var feeding = Task.Run(() =>
            {
                for (var pass = 0; pass < 3; pass++)
                {
                    FeedWhole(scanner, 4096);
                    if (pass == 1)
                        scanner.Reset();
                }
            });
            var queries = 0;
            while (!feeding.IsCompleted)
            {
                foreach (var track in scanner.Tracks)
                    scanner.Blocks(track.Number, 0, 20000);
                _ = scanner.Version;
                _ = scanner.TracksKnown;
                queries++;
                Thread.Yield();
            }
            await feeding;
            output.WriteLine($"{queries} query rounds");
            Assert.Equal(Expected(), Stored(scanner));
        }

        [Fact]
        public void FeedIgnoresBadArguments()
        {
            var scanner = new MatroskaSubtitleScanner();
            scanner.Feed(0, null, 0, 10);
            scanner.Feed(-1, new byte[10], 0, 10);
            scanner.Feed(0, new byte[10], 5, 10);
            scanner.Feed(0, new byte[10], -1, 5);
            scanner.Feed(0, new byte[10], 0, 0);
            FeedWhole(scanner);
            Assert.Equal(Expected(), Stored(scanner));
        }

        /// A minimal file with one subtitle track (number 1) and one Cluster; durations of -1 become SimpleBlocks.
        internal static byte[] SingleTrackFile((long StartMs, long DurationMs, string Text)[] events, string codec, byte[] codecPrivate = null)
        {
            var items = new List<byte[]> { MkvWriter.UInt(MkvWriter.Timestamp, 0) };
            var clusterTs = 0L;
            var clusters = new List<byte[]>();
            foreach (var e in events)
            {
                if (e.StartMs - clusterTs > 30000)
                {
                    clusters.Add(MkvWriter.Master(MkvWriter.Cluster, items.ToArray()));
                    clusterTs = e.StartMs;
                    items = new List<byte[]> { MkvWriter.UInt(MkvWriter.Timestamp, (ulong)clusterTs) };
                }
                var relative = (short)(e.StartMs - clusterTs);
                var payload = MkvWriter.Utf8(e.Text);
                items.Add(e.DurationMs < 0 ? MkvWriter.SimpleBlock(1, relative, payload) : MkvWriter.BlockGroup(1, relative, payload, e.DurationMs));
            }
            clusters.Add(MkvWriter.Master(MkvWriter.Cluster, items.ToArray()));
            var segment = new List<byte[]>
            {
                MkvWriter.Master(MkvWriter.Info, MkvWriter.Text(MkvWriter.MuxingApp, "test-writer")),
                MkvWriter.Master(MkvWriter.Tracks, MkvWriter.Master(MkvWriter.TrackEntry, MkvWriter.UInt(MkvWriter.TrackNumber, 1),
                    MkvWriter.UInt(MkvWriter.TrackType, 0x11), MkvWriter.Text(MkvWriter.CodecId, codec),
                    MkvWriter.Element(MkvWriter.CodecPrivate, codecPrivate ?? new byte[0]))),
            };
            segment.AddRange(clusters);
            return MkvWriter.Concat(MkvWriter.Master(MkvWriter.EbmlHeader, MkvWriter.Text(MkvWriter.DocType, "matroska")),
                MkvWriter.Master(MkvWriter.Segment, segment.ToArray()));
        }
    }
}
