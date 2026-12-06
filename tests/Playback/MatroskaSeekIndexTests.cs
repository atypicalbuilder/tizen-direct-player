using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Ru7100.Core;
using Ru7100.Core.Playback;
using Ru7100.Core.Playback.Matroska;
using Xunit;

namespace Ru7100.Tests.Playback
{
    public sealed class MatroskaSeekIndexTests
    {
        private sealed class MemoryMedia : IRandomAccessMedia
        {
            private readonly byte[] data;
            private readonly HashSet<int> cachedChunks = new HashSet<int>();
            public int Reads { get; private set; }
            public MemoryMedia(byte[] data, bool allCached = true)
            {
                this.data = data;
                if (allCached)
                    for (var i = 0; i <= data.Length / 1024; i++) cachedChunks.Add(i);
            }
            public long LengthBytes => data.Length;
            public string FileName => "sample.mkv";
            public double BufferedFraction => 0.65;
            public bool IsRangeCached(long offset, int count) => cachedChunks.Contains((int)(offset / 1024));
            public Task<byte[]> ReadRangeAsync(long offset, int count, CancellationToken token)
            {
                Reads++;
                if (offset < 0 || offset >= data.Length) return Task.FromResult<byte[]>(null);
                var len = (int)Math.Min(count, data.Length - offset);
                var buf = new byte[len];
                Buffer.BlockCopy(data, (int)offset, buf, 0, len);
                return Task.FromResult(buf);
            }
        }

        private sealed class FakeDecoder : ISeekFrameDecoder
        {
            public readonly List<string> DecodedKeys = new List<string>();
            public readonly List<int> MiniMkvSizes = new List<int>();
            public readonly List<string> Evicted = new List<string>();
            public int Clears;
            public Task<string> DecodeMiniMkvAsync(byte[] miniMkv, string cacheKey, CancellationToken token)
            {
                lock (DecodedKeys)
                {
                    DecodedKeys.Add(cacheKey);
                    MiniMkvSizes.Add(miniMkv.Length);
                }
                return Task.FromResult("file:///tmp/t-" + cacheKey + ".jpg");
            }
            public void Evict(string imagePath) { lock (Evicted) Evicted.Add(imagePath); }
            public void ClearSession() { Clears++; }
        }

        /// Builds a valid synthetic MKV containing SeekHead, Info, Video + Audio Tracks, 3 Clusters, Cues, and Chapters.
        private static byte[] BuildTestMkv()
        {
            byte[] Elem(uint id, byte[] payload)
            {
                var ms = new MemoryStream();
                WriteId(ms, id);
                WriteVint(ms, (ulong)payload.Length);
                ms.Write(payload, 0, payload.Length);
                return ms.ToArray();
            }
            byte[] UInt(uint id, ulong v)
            {
                var bytes = new byte[8];
                var len = 1;
                var t = v;
                while (t > 0xFF) { len++; t >>= 8; }
                for (var i = len - 1; i >= 0; i--) { bytes[i] = (byte)(v & 0xFF); v >>= 8; }
                return Elem(id, bytes.Take(len).ToArray());
            }
            byte[] Str(uint id, string s) => Elem(id, Encoding.UTF8.GetBytes(s));
            byte[] Concat(params byte[][] parts)
            {
                var ms = new MemoryStream();
                foreach (var p in parts) ms.Write(p, 0, p.Length);
                return ms.ToArray();
            }
            byte[] SimpleBlock(int track, short relMs, byte flags, byte[] payload)
            {
                var ms = new MemoryStream();
                ms.WriteByte((byte)(0x80 | track));
                ms.WriteByte((byte)((relMs >> 8) & 0xFF));
                ms.WriteByte((byte)(relMs & 0xFF));
                ms.WriteByte(flags);
                ms.Write(payload, 0, payload.Length);
                return Elem(0xA3, ms.ToArray());
            }

            var ebml = Elem(0x1A45DFA3, Concat(Str(0x4282, "matroska"), UInt(0x4287, 4), UInt(0x4285, 2)));
            var info = Elem(0x1549A966, Concat(UInt(0x2AD7B1, 1_000_000)));
            var videoTrack = Elem(0xAE, Concat(UInt(0xD7, 1), UInt(0x83, 1), Str(0x86, "V_MPEG4/ISO/AVC"), Elem(0x63A2, new byte[] { 1, 2, 3, 4 }), UInt(0x23E383, 41_708_333)));
            var audioTrack = Elem(0xAE, Concat(UInt(0xD7, 2), UInt(0x83, 2), Str(0x86, "A_AAC")));
            var tracks = Elem(0x1654AE6B, Concat(videoTrack, audioTrack));

            byte[] MakeCluster(ulong tsMs, byte marker) => Elem(0x1F43B675, Concat(
                UInt(0xE7, tsMs),
                SimpleBlock(2, 0, 0x80, new byte[] { 0xAA, 0xBB }),                 // audio: must be stripped
                SimpleBlock(1, 0, 0x80, new byte[] { marker, 1, 2, 3 }),            // keyframe
                SimpleBlock(1, 42, 0x00, new byte[] { marker, 4, 5 }),              // P-frame
                SimpleBlock(1, 84, 0x00, new byte[] { marker, 6, 7 }),              // P-frame
                SimpleBlock(1, 126, 0x00, new byte[] { marker, 8, 9 })              // P-frame
            ));

            var c0 = MakeCluster(0, 0x10);
            var c1 = MakeCluster(10_000, 0x20);
            var c2 = MakeCluster(25_000, 0x30);

            var chapters = Elem(0x1043A770, Elem(0x45B9, Concat(
                UInt(0x45DB, 1),
                Elem(0xB6, Concat(UInt(0x91, 0), UInt(0x92, 10_000_000_000UL), Elem(0x80, Concat(Str(0x85, "Opening"), Str(0x437C, "eng"))))),
                Elem(0xB6, Concat(UInt(0x91, 10_000_000_000UL), Elem(0x80, Concat(Str(0x85, "Act Two"), Str(0x437C, "eng")))))
            )));

            // Place Info + Tracks + Chapters + Clusters + Cues (with SeekHead pointing to Cues & Chapters).
            // First measure SeekHead placeholder so offsets are exact.
            byte[] BuildSegment(long cuesRelPos, long chaptersRelPos)
            {
                byte[] SeekEntry(uint targetId, long relPos)
                {
                    var idMs = new MemoryStream();
                    WriteId(idMs, targetId);
                    return Elem(0x4DBB, Concat(Elem(0x53AB, idMs.ToArray()), UInt(0x53AC, (ulong)relPos)));
                }
                var sh = Elem(0x114D9B74, Concat(SeekEntry(0x1C53BB6B, cuesRelPos), SeekEntry(0x1043A770, chaptersRelPos)));
                var c0Pos = sh.Length + info.Length + tracks.Length;
                var c1Pos = c0Pos + c0.Length;
                var c2Pos = c1Pos + c1.Length;
                byte[] Cue(ulong tMs, long clusterRel) =>
                    Elem(0xBB, Concat(UInt(0xB3, tMs), Elem(0xB7, Concat(UInt(0xF7, 1), UInt(0xF1, (ulong)clusterRel)))));
                var cues = Elem(0x1C53BB6B, Concat(Cue(0, c0Pos), Cue(10_000, c1Pos), Cue(25_000, c2Pos)));
                return Concat(sh, info, tracks, c0, c1, c2, cues, chapters);
            }

            // Converge SeekHead length (2 passes).
            long cuesPos = 100, chapPos = 200;
            byte[] segBody = null;
            for (var pass = 0; pass < 4; pass++)
            {
                segBody = BuildSegment(cuesPos, chapPos);
                // Recompute exact offsets of Cues & Chapters inside segBody.
                cuesPos = FindId(segBody, 0x1C53BB6B);
                chapPos = FindId(segBody, 0x1043A770);
            }
            segBody = BuildSegment(cuesPos, chapPos);
            return Concat(ebml, Elem(0x18538067, segBody));
        }

        private static long FindId(byte[] buf, uint id)
        {
            var b0 = (byte)((id >> 24) & 0xFF);
            var b1 = (byte)((id >> 16) & 0xFF);
            var b2 = (byte)((id >> 8) & 0xFF);
            var b3 = (byte)(id & 0xFF);
            for (var i = buf.Length - 4; i >= 0; i--)
                if (buf[i] == b0 && buf[i + 1] == b1 && buf[i + 2] == b2 && buf[i + 3] == b3)
                    return i;
            return -1;
        }

        private static void WriteId(Stream s, uint id)
        {
            if (id > 0xFFFFFF) s.WriteByte((byte)((id >> 24) & 0xFF));
            if (id > 0xFFFF) s.WriteByte((byte)((id >> 16) & 0xFF));
            if (id > 0xFF) s.WriteByte((byte)((id >> 8) & 0xFF));
            s.WriteByte((byte)(id & 0xFF));
        }

        private static void WriteVint(Stream s, ulong v)
        {
            if (v < 0x7F) s.WriteByte((byte)(0x80 | v));
            else if (v < 0x3FFF) { s.WriteByte((byte)(0x40 | (v >> 8))); s.WriteByte((byte)(v & 0xFF)); }
            else { s.WriteByte((byte)(0x20 | (v >> 16))); s.WriteByte((byte)((v >> 8) & 0xFF)); s.WriteByte((byte)(v & 0xFF)); }
        }

        [Fact]
        public async Task LoadsCuesChaptersAndBuildsValidMiniMkvForKeyframe()
        {
            var mkv = BuildTestMkv();
            var media = new MemoryMedia(mkv);
            var index = await MatroskaSeekIndex.LoadAsync(media, CancellationToken.None);

            Assert.NotNull(index);
            Assert.True(index.Ready);
            Assert.Equal(1, index.VideoTrackNumber);
            Assert.Equal(3, index.Cues.Count);
            Assert.Equal(new long[] { 0, 10_000, 25_000 }, index.Cues.Select(c => c.TimeMs).ToArray());

            Assert.Equal(2, index.Chapters.Count);
            Assert.Equal("Opening", index.ChapterAt(5_000));
            Assert.Equal("Act Two", index.ChapterAt(15_000));

            // NearestCue picks the keyframe at or before targetMs.
            var cue = index.NearestCue(14_500);
            Assert.Equal(10_000, cue.TimeMs);

            // Mini-MKV contains EBML header + Segment + Video TrackEntry + Cluster (without audio track).
            var mini = await index.BuildMiniMkvAsync(media, cue, CancellationToken.None);
            Assert.NotNull(mini);
            Assert.Equal(0x1A, mini[0]);
            Assert.Equal(0x45, mini[1]);
            Assert.Equal(0xDF, mini[2]);
            Assert.Equal(0xA3, mini[3]);
            // Verify cluster payload contains marker 0x20 (cluster 1) and does NOT contain audio marker 0xAA.
            Assert.Contains((byte)0x20, mini);
            Assert.DoesNotContain((byte)0xAA, mini);
        }

        [Fact]
        public async Task SeekPreviewServiceCachesAndPrefetchesNeighbors()
        {
            var mkv = BuildTestMkv();
            var media = new MemoryMedia(mkv);
            var decoder = new FakeDecoder();
            using (var service = new SeekPreviewService(() => media, () => 0, decoder))
            {
                var res = await service.RequestAsync(0, scrubDirection: 1, stepMs: 10_000, CancellationToken.None);
                Assert.NotNull(res);
                Assert.Equal(0, res.ActualTimeMs);
                Assert.Equal("Opening", res.ChapterTitle);
                Assert.Equal("file:///tmp/t-1-0.jpg", res.ImagePath);

                // Second lookup hits LRU synchronously in 0 ms.
                var cached = service.TryGetCached(500, out var actual);
                Assert.Equal("file:///tmp/t-1-0.jpg", cached);
                Assert.Equal(0, actual);

                // Allow speculative neighbor prefetch (+10s, +20s -> cues 10000) to settle.
                string neighbor = null;
                long neighborActual = -1;
                for (var i = 0; i < 100 && neighbor == null; i++)
                {
                    await Task.Delay(20);
                    neighbor = service.TryGetCached(10_000, out neighborActual);
                }
                Assert.NotNull(neighbor);
                Assert.Equal(10_000, neighborActual);
            }
        }

        [Fact]
        public async Task LargeCueRelativePositionJumpsDirectlyToKeyframeBlock()
        {
            byte[] Elem(uint id, byte[] payload)
            {
                var ms = new MemoryStream();
                WriteId(ms, id);
                WriteVint(ms, (ulong)payload.Length);
                ms.Write(payload, 0, payload.Length);
                return ms.ToArray();
            }
            byte[] UInt(uint id, ulong v)
            {
                var bytes = new byte[8];
                var len = 1;
                var t = v;
                while (t > 0xFF) { len++; t >>= 8; }
                for (var i = len - 1; i >= 0; i--) { bytes[i] = (byte)(v & 0xFF); v >>= 8; }
                return Elem(id, bytes.Take(len).ToArray());
            }
            byte[] Str(uint id, string s) => Elem(id, Encoding.UTF8.GetBytes(s));
            byte[] Concat(params byte[][] parts)
            {
                var ms = new MemoryStream();
                foreach (var p in parts) ms.Write(p, 0, p.Length);
                return ms.ToArray();
            }
            byte[] SimpleBlock(int track, short relMs, byte flags, byte[] payload)
            {
                var ms = new MemoryStream();
                ms.WriteByte((byte)(0x80 | track));
                ms.WriteByte((byte)((relMs >> 8) & 0xFF));
                ms.WriteByte((byte)(relMs & 0xFF));
                ms.WriteByte(flags);
                ms.Write(payload, 0, payload.Length);
                return Elem(0xA3, ms.ToArray());
            }

            // Build one large Cluster (> 250 KB) with an early keyframe (marker 0x11) and a second keyframe
            // at RelativePosition > 220 KB (marker 0x77) so a 192 KB read from Cluster start wouldn't reach it.
            var ebml = Elem(0x1A45DFA3, Concat(Str(0x4282, "matroska"), UInt(0x4287, 4), UInt(0x4285, 2)));
            var info = Elem(0x1549A966, UInt(0x2AD7B1, 1_000_000));
            var videoTrack = Elem(0xAE, Concat(UInt(0xD7, 1), UInt(0x83, 1), Str(0x86, "V_MPEG4/ISO/AVC")));
            var tracks = Elem(0x1654AE6B, videoTrack);

            var earlyBlocks = Concat(
                UInt(0xE7, 0),
                SimpleBlock(1, 0, 0x80, new byte[] { 0x11, 1, 2, 3 }),
                SimpleBlock(1, 42, 0x00, new byte[220 * 1024]));
            var relPos = earlyBlocks.Length;
            var lateBlocks = Concat(
                SimpleBlock(1, 5000, 0x80, new byte[] { 0x77, 9, 8, 7 }),
                SimpleBlock(1, 5042, 0x00, new byte[] { 0x77, 6, 5, 4 }));
            var bigCluster = Elem(0x1F43B675, Concat(earlyBlocks, lateBlocks));

            var clusterRelInSeg = info.Length + tracks.Length;
            var cues = Elem(0x1C53BB6B, Concat(
                Elem(0xBB, Concat(UInt(0xB3, 0), Elem(0xB7, Concat(UInt(0xF7, 1), UInt(0xF1, (ulong)clusterRelInSeg))))),
                Elem(0xBB, Concat(UInt(0xB3, 5000), Elem(0xB7, Concat(UInt(0xF7, 1), UInt(0xF1, (ulong)clusterRelInSeg), UInt(0xF0, (ulong)relPos)))))));

            var mkv = Concat(ebml, Elem(0x18538067, Concat(info, tracks, bigCluster, cues)));
            var media = new MemoryMedia(mkv);
            var index = await MatroskaSeekIndex.LoadAsync(media, CancellationToken.None);

            Assert.NotNull(index);
            Assert.Equal(2, index.Cues.Count);
            var lateCue = index.NearestCue(5000);
            Assert.Equal(relPos, lateCue.RelativePosition);

            var mini = await index.BuildMiniMkvAsync(media, lateCue, CancellationToken.None);
            Assert.NotNull(mini);
            // Must contain the late keyframe's marker 0x77 and NOT the cluster's first keyframe marker 0x11.
            Assert.Contains((byte)0x77, mini);
            Assert.DoesNotContain((byte)0x11, mini);
        }

        [Fact]
        public async Task RealFfmpegMkvWithBFramesChaptersAndAacProducesDecodableMiniMkvs()
        {
            if (!HasTool("ffmpeg") || !HasTool("ffprobe"))
                return;

            var tempDir = Path.Combine(Path.GetTempPath(), "ru7100-mkv-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                var metaPath = Path.Combine(tempDir, "chapters.ffmeta");
                File.WriteAllText(metaPath,
                    ";FFMETADATA1\n" +
                    "[CHAPTER]\nTIMEBASE=1/1000\nSTART=0\nEND=1500\ntitle=Opening\n" +
                    "[CHAPTER]\nTIMEBASE=1/1000\nSTART=1500\nEND=3000\ntitle=Scene Two\n",
                    new UTF8Encoding(false));

                var samplePath = Path.Combine(tempDir, "sample.mkv");
                var genArgs =
                    "-y -v error " +
                    "-f lavfi -i testsrc2=size=640x360:rate=24:duration=3 " +
                    "-f lavfi -i sine=frequency=440:sample_rate=48000:duration=3 " +
                    "-i \"" + metaPath + "\" " +
                    "-map 0:v:0 -map 1:a:0 -map_chapters 2 " +
                    "-c:v libx264 -preset ultrafast -pix_fmt yuv420p -g 24 -keyint_min 24 -sc_threshold 0 -bf 2 " +
                    "-c:a aac -b:a 64k " +
                    "\"" + samplePath + "\"";
                Assert.True(TryRunProcess("ffmpeg", genArgs, out var genExit, out var genErr), "ffmpeg failed to start");
                Assert.True(genExit == 0, "ffmpeg sample generation failed: " + genErr);

                var bytes = File.ReadAllBytes(samplePath);
                var media = new MemoryMedia(bytes);
                var index = await MatroskaSeekIndex.LoadAsync(media, CancellationToken.None);

                Assert.NotNull(index);
                Assert.True(index.Ready);
                Assert.Equal(2, index.Chapters.Count);
                Assert.Equal("Opening", index.ChapterAt(500));
                Assert.Equal("Scene Two", index.ChapterAt(2000));
                Assert.True(index.Cues.Count >= 3, "Expected at least 3 keyframe cues, got " + index.Cues.Count);

                for (var i = 0; i < index.Cues.Count; i++)
                {
                    var cue = index.Cues[i];
                    var mini = await index.BuildMiniMkvAsync(media, cue, CancellationToken.None);
                    Assert.NotNull(mini);
                    Assert.True(mini.Length > 64, "Mini-MKV too small for cue " + i);

                    var miniPath = Path.Combine(tempDir, "mini-" + i + ".mkv");
                    File.WriteAllBytes(miniPath, mini);
                    var decArgs = "-v error -i \"" + miniPath + "\" -frames:v 1 -f null -";
                    Assert.True(TryRunProcess("ffmpeg", decArgs, out var decExit, out var decErr), "ffmpeg decode failed to start");
                    Assert.True(decExit == 0 && string.IsNullOrWhiteSpace(decErr),
                        "Mini-MKV cue " + i + " (t=" + cue.TimeMs + "ms) failed ffmpeg decode: exit=" + decExit + " err=" + decErr);
                }
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch (Exception) { }
            }
        }

        private static bool HasTool(string name) =>
            TryRunProcess(name, "-version", out var code, out _) && code == 0;

        private static bool TryRunProcess(string fileName, string arguments, out int exitCode, out string stderr)
        {
            exitCode = -1;
            stderr = "";
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = arguments,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };
                using (var proc = Process.Start(psi))
                {
                    if (proc == null)
                        return false;
                    var outTask = proc.StandardOutput.ReadToEndAsync();
                    var errTask = proc.StandardError.ReadToEndAsync();
                    if (!proc.WaitForExit(15_000))
                    {
                        try { proc.Kill(); } catch (Exception) { }
                        stderr = "process timed out";
                        return true;
                    }
                    Task.WaitAll(outTask, errTask);
                    exitCode = proc.ExitCode;
                    stderr = errTask.Result;
                    return true;
                }
            }
            catch (Win32Exception)
            {
                return false;
            }
        }
    }
}
