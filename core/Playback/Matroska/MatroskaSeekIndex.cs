using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Ru7100.Core.Playback.Matroska
{
    /// One video keyframe entry from a Matroska Cues index.
    public sealed class MatroskaCuePoint
    {
        public long TimeMs { get; set; }
        /// Byte offset of the Cluster from the start of the file.
        public long ClusterFileOffset { get; set; }
        /// Optional relative byte offset of the keyframe block inside the Cluster's data payload (-1 if absent).
        public long RelativePosition { get; set; } = -1;
    }

    /// One chapter from a Matroska Chapters element.
    public sealed class MatroskaChapter
    {
        public long StartMs { get; set; }
        public long? EndMs { get; set; }
        public string Title { get; set; }
    }

    /// Parses a Matroska file's SeekHead, Info, primary video TrackEntry, Cues (keyframe seek table), and Chapters
    /// from random-access byte reads, and slices any single keyframe cluster into a tiny self-contained mini-MKV
    /// (~50-150 KB, 4 video frames) that Tizen's ThumbnailExtractor decodes in ~140 ms without touching the main player.
    public sealed class MatroskaSeekIndex
    {
        // Additional EBML element IDs beyond Ebml in MatroskaHeader.cs.
        private const uint IdSeek = 0x4DBB;
        private const uint IdSeekId = 0x53AB;
        private const uint IdSeekPosition = 0x53AC;
        private const uint IdDuration = 0x4489;
        private const uint IdDefaultDuration = 0x23E383;
        private const uint IdCuePoint = 0xBB;
        private const uint IdCueTime = 0xB3;
        private const uint IdCueTrackPositions = 0xB7;
        private const uint IdCueTrack = 0xF7;
        private const uint IdCueClusterPosition = 0xF1;
        private const uint IdCueRelativePosition = 0xF0;
        private const uint IdEditionEntry = 0x45B9;
        private const uint IdEditionFlagDefault = 0x45DB;
        private const uint IdChapterAtom = 0xB6;
        private const uint IdChapterTimeStart = 0x91;
        private const uint IdChapterTimeEnd = 0x92;
        private const uint IdChapterFlagHidden = 0x98;
        private const uint IdChapterDisplay = 0x80;
        private const uint IdChapString = 0x85;
        private const uint IdChapLanguage = 0x437C;

        private const int TrackTypeVideo = 1;
        private const int HeaderReadBytes = 256 * 1024;
        private const int SectionReadBytes = 512 * 1024;
        private const int ClusterReadInitialBytes = 192 * 1024;
        private const int ClusterReadBytes = 512 * 1024;
        private const int ClusterReadLargeBytes = 1536 * 1024;
        private const int TargetVideoFrames = 4;

        public long SegmentDataOffset { get; private set; }
        public long TimestampScaleNs { get; private set; } = 1_000_000;
        public long DurationMs { get; private set; }
        public int VideoTrackNumber { get; private set; }
        public int DefaultFrameMs { get; private set; } = 42;
        /// Exact raw TrackEntry payload (including its 0xAE header + size) for the primary video track.
        public byte[] RawVideoTrackEntry { get; private set; }
        public IReadOnlyList<MatroskaCuePoint> Cues { get; private set; } = Array.Empty<MatroskaCuePoint>();
        public IReadOnlyList<MatroskaChapter> Chapters { get; private set; } = Array.Empty<MatroskaChapter>();

        public bool Ready => RawVideoTrackEntry != null && VideoTrackNumber > 0 && Cues.Count > 0;

        /// Reads the Matroska header, Cues, and Chapters from `media` (almost always from already-pinned head/tail
        /// pieces in RAM). Returns null when the file is not Matroska or lacks a video track / Cues table.
        public static async Task<MatroskaSeekIndex> LoadAsync(IRandomAccessMedia media, CancellationToken token)
        {
            if (media == null || media.LengthBytes < 64)
                return null;
            var headLen = (int)Math.Min(HeaderReadBytes, media.LengthBytes);
            var head = await media.ReadRangeAsync(0, headLen, token).ConfigureAwait(false);
            if (head == null || head.Length < 32)
                return null;

            // Verify EBML header at byte 0.
            var pos = 0;
            if (!ReadElementHeader(head, ref pos, head.Length, out var rootId, out var rootSize) || rootId != Ebml.EbmlHeader)
                return null;
            if (rootSize < 0 || pos + rootSize >= head.Length)
                return null;
            pos += (int)rootSize;

            // Locate Segment element.
            if (!ReadElementHeader(head, ref pos, head.Length, out var segId, out _) || segId != Ebml.Segment)
                return null;

            var index = new MatroskaSeekIndex { SegmentDataOffset = pos };
            var seekPositions = new Dictionary<uint, List<long>>();
            var parsedTracks = false;
            var parsedInfo = false;
            var parsedCues = false;
            var parsedChapters = false;

            // Walk top-level Segment children that sit inside the initial head read.
            var scan = pos;
            while (scan < head.Length)
            {
                var elemStart = scan;
                if (!ReadElementHeader(head, ref scan, head.Length, out var id, out var size))
                    break;
                if (id == Ebml.Cluster)
                    break;   // media clusters started; remaining metadata is located via SeekHead or tail
                if (size < 0 || scan + size > head.Length)
                    break;
                var end = scan + (int)size;
                switch (id)
                {
                    case Ebml.SeekHead:
                        ParseSeekHead(head, scan, end, seekPositions);
                        break;
                    case Ebml.Info:
                        index.ParseInfo(head, scan, end);
                        parsedInfo = true;
                        break;
                    case Ebml.Tracks:
                        index.ParseTracks(head, scan, end);
                        parsedTracks = true;
                        break;
                    case Ebml.Cues:
                        index.ParseCues(head, scan, end);
                        parsedCues = index.Cues.Count > 0;
                        break;
                    case Ebml.Chapters:
                        index.ParseChapters(head, scan, end);
                        parsedChapters = index.Chapters.Count > 0;
                        break;
                }
                scan = end;
            }

            // Follow any secondary SeekHead (mkvmerge often places a second SeekHead at the end).
            if (seekPositions.TryGetValue(Ebml.SeekHead, out var extraHeads))
            {
                foreach (var rel in extraHeads.Take(2))
                {
                    var abs = index.SegmentDataOffset + rel;
                    if (abs <= 0 || abs >= media.LengthBytes) continue;
                    var sec = await media.ReadRangeAsync(abs, (int)Math.Min(64 * 1024, media.LengthBytes - abs), token).ConfigureAwait(false);
                    if (sec == null) continue;
                    var p = 0;
                    if (ReadElementHeader(sec, ref p, sec.Length, out var id, out var sz) && id == Ebml.SeekHead && sz > 0)
                        ParseSeekHead(sec, p, (int)Math.Min(sec.Length, p + sz), seekPositions);
                }
            }

            // Fetch Info or Tracks if they weren't inside the first 256 KB.
            if (!parsedInfo && TryFirstSeek(seekPositions, Ebml.Info, out var infoRel))
                await index.ReadSectionAsync(media, index.SegmentDataOffset + infoRel, Ebml.Info, index.ParseInfo, token).ConfigureAwait(false);
            if (!parsedTracks && TryFirstSeek(seekPositions, Ebml.Tracks, out var tracksRel))
                await index.ReadSectionAsync(media, index.SegmentDataOffset + tracksRel, Ebml.Tracks, index.ParseTracks, token).ConfigureAwait(false);
            if (index.RawVideoTrackEntry == null || index.VideoTrackNumber <= 0)
                return null;

            // Fetch Chapters if referenced by SeekHead.
            if (!parsedChapters && TryFirstSeek(seekPositions, Ebml.Chapters, out var chapRel))
                await index.ReadSectionAsync(media, index.SegmentDataOffset + chapRel, Ebml.Chapters, index.ParseChapters, token).ConfigureAwait(false);

            // Fetch Cues from SeekHead position, else scan the last 512 KB of the file.
            if (!parsedCues && TryFirstSeek(seekPositions, Ebml.Cues, out var cuesRel))
            {
                await index.ReadSectionAsync(media, index.SegmentDataOffset + cuesRel, Ebml.Cues, index.ParseCues, token).ConfigureAwait(false);
                parsedCues = index.Cues.Count > 0;
            }
            if (!parsedCues)
            {
                byte[] tail;
                if (media.LengthBytes <= headLen)
                {
                    tail = head;
                }
                else
                {
                    var tailLen = (int)Math.Min(SectionReadBytes, media.LengthBytes);
                    tail = await media.ReadRangeAsync(media.LengthBytes - tailLen, tailLen, token).ConfigureAwait(false);
                }
                if (tail != null)
                {
                    var found = FindElementId(tail, Ebml.Cues);
                    if (found >= 0)
                    {
                        var p = found;
                        if (ReadElementHeader(tail, ref p, tail.Length, out var id, out var sz) && id == Ebml.Cues && sz > 0)
                            index.ParseCues(tail, p, (int)Math.Min(tail.Length, p + sz));
                    }
                }
            }

            return index.Ready ? index : null;
        }

        private async Task ReadSectionAsync(IRandomAccessMedia media, long absOffset, uint expectedId, Action<byte[], int, int> parse, CancellationToken token)
        {
            if (absOffset < 0 || absOffset >= media.LengthBytes)
                return;
            var len = (int)Math.Min(SectionReadBytes, media.LengthBytes - absOffset);
            var buf = await media.ReadRangeAsync(absOffset, len, token).ConfigureAwait(false);
            if (buf == null || buf.Length < 4)
                return;
            var p = 0;
            if (!ReadElementHeader(buf, ref p, buf.Length, out var id, out var sz) || id != expectedId || sz <= 0)
                return;
            // If the element is larger than our initial read (e.g. very long movie Cues), extend once up to 2 MB.
            if (p + sz > buf.Length && p + sz <= 2 * 1024 * 1024 && absOffset + p + sz <= media.LengthBytes)
            {
                var full = await media.ReadRangeAsync(absOffset, (int)(p + sz), token).ConfigureAwait(false);
                if (full != null)
                {
                    buf = full;
                    p = 0;
                    if (!ReadElementHeader(buf, ref p, buf.Length, out id, out sz) || id != expectedId || sz <= 0)
                        return;
                }
            }
            parse(buf, p, (int)Math.Min(buf.Length, p + sz));
        }

        /// Nearest keyframe cue at or before `targetMs` (clamped to first/last cue).
        public MatroskaCuePoint NearestCue(long targetMs)
        {
            if (Cues.Count == 0)
                return null;
            var lo = 0;
            var hi = Cues.Count - 1;
            while (lo < hi)
            {
                var mid = (lo + hi + 1) / 2;
                if (Cues[mid].TimeMs <= targetMs) lo = mid;
                else hi = mid - 1;
            }
            return Cues[lo];
        }

        /// Chapter title covering `positionMs`, or null when the file has no chapters.
        public string ChapterAt(long positionMs)
        {
            if (Chapters.Count == 0)
                return null;
            MatroskaChapter active = null;
            for (var i = 0; i < Chapters.Count; i++)
            {
                var c = Chapters[i];
                if (c.StartMs <= positionMs && (!c.EndMs.HasValue || positionMs < c.EndMs.Value))
                    active = c;
                else if (c.StartMs > positionMs)
                    break;
            }
            return active?.Title;
        }

        /// True when the cluster bytes for `cue` are already in RAM / cache (0 ms read).
        public bool IsCueCached(IRandomAccessMedia media, MatroskaCuePoint cue)
        {
            if (media == null || cue == null || cue.ClusterFileOffset < 0 || cue.ClusterFileOffset >= media.LengthBytes)
                return false;
            var offset = cue.RelativePosition > 64 * 1024
                ? Math.Min(media.LengthBytes - 1, cue.ClusterFileOffset + cue.RelativePosition)
                : cue.ClusterFileOffset;
            var len = (int)Math.Min(ClusterReadInitialBytes, media.LengthBytes - offset);
            return media.IsRangeCached(offset, len);
        }

        /// Reads the keyframe cluster for `cue` from `media` and wraps up to 4 video frames into a tiny
        /// self-contained Matroska file (~50-150 KB) ready for ThumbnailExtractor / MetadataExtractor.
        public async Task<byte[]> BuildMiniMkvAsync(IRandomAccessMedia media, MatroskaCuePoint cue, CancellationToken token)
        {
            if (!Ready || media == null || cue == null || cue.ClusterFileOffset < 0 || cue.ClusterFileOffset >= media.LengthBytes)
                return null;

            // When CueRelativePosition places the keyframe far inside a large multi-keyframe Cluster (> 64 KB),
            // read just the 16-byte Cluster header and jump straight to the keyframe's byte offset so we never
            // read megabytes of earlier cluster payload or accidentally decode the cluster's first keyframe.
            if (cue.RelativePosition > 64 * 1024)
            {
                var hdrLen = (int)Math.Min(16, media.LengthBytes - cue.ClusterFileOffset);
                var hdr = await media.ReadRangeAsync(cue.ClusterFileOffset, hdrLen, token).ConfigureAwait(false);
                if (hdr != null && hdr.Length >= 5)
                {
                    var hp = 0;
                    if (ReadElementHeader(hdr, ref hp, hdr.Length, out var cid, out var csz) && cid == Ebml.Cluster)
                    {
                        var blockOffset = cue.ClusterFileOffset + hp + cue.RelativePosition;
                        var clusterLimit = csz > 0 ? Math.Min(media.LengthBytes, cue.ClusterFileOffset + hp + csz) : media.LengthBytes;
                        if (blockOffset < clusterLimit)
                        {
                            var directFrames = await ReadAndExtractAsync(media, blockOffset, clusterLimit - blockOffset, expectClusterHeader: false, relativePosition: 0, token).ConfigureAwait(false);
                            if (directFrames != null && directFrames.Count > 0)
                                return AssembleMiniMkv(directFrames);
                        }
                    }
                }
            }

            var frames = await ReadAndExtractAsync(media, cue.ClusterFileOffset, media.LengthBytes - cue.ClusterFileOffset, expectClusterHeader: true, cue.RelativePosition, token).ConfigureAwait(false);
            if (frames == null || frames.Count == 0)
                return null;

            return AssembleMiniMkv(frames);
        }

        private async Task<List<VideoFrame>> ReadAndExtractAsync(IRandomAccessMedia media, long startOffset, long maxAvailable, bool expectClusterHeader, long relativePosition, CancellationToken token)
        {
            // Start with 192 KB (almost always fits in 1 torrent piece and holds 4 frames of 1080p video),
            // widening only when needed for high-bitrate keyframes.
            var readSizes = new[] { ClusterReadInitialBytes, ClusterReadBytes, ClusterReadLargeBytes };
            var lastTried = 0;
            foreach (var target in readSizes)
            {
                var readLen = (int)Math.Min(target, maxAvailable);
                if (readLen <= lastTried || readLen < 16)
                    break;
                lastTried = readLen;
                var chunk = await media.ReadRangeAsync(startOffset, readLen, token).ConfigureAwait(false);
                if (chunk == null || chunk.Length < 16)
                    return null;
                var frames = ExtractVideoFrames(chunk, expectClusterHeader, relativePosition);
                if (frames.Count > 0)
                    return frames;
                // If the media only had a partial piece ready (fewer bytes than requested), don't widen redundantly unless the piece boundary was short.
                if (chunk.Length < readLen && readLen >= ClusterReadBytes)
                    break;
            }
            return null;
        }

        private sealed class VideoFrame
        {
            public short RelTimeMs;
            public byte Flags;
            public byte[] Data;   // raw frame bytes after the SimpleBlock/Block header (track + timecode + flags)
        }

        /// Extracts the keyframe plus up to 3 following video frames from a Cluster (or direct block) byte buffer.
        private List<VideoFrame> ExtractVideoFrames(byte[] clusterBuf, bool expectClusterHeader, long relativePosition)
        {
            var frames = new List<VideoFrame>(TargetVideoFrames);
            int scan;
            int clusterEnd;
            if (expectClusterHeader)
            {
                var pos = 0;
                if (!ReadElementHeader(clusterBuf, ref pos, clusterBuf.Length, out var id, out var size) || id != Ebml.Cluster)
                    return frames;
                var clusterDataStart = pos;
                clusterEnd = size > 0 ? (int)Math.Min(clusterBuf.Length, clusterDataStart + size) : clusterBuf.Length;
                scan = clusterDataStart;
                if (relativePosition > 0 && clusterDataStart + relativePosition < clusterEnd)
                    scan = (int)(clusterDataStart + relativePosition);
            }
            else
            {
                scan = 0;
                clusterEnd = clusterBuf.Length;
            }

            var foundStart = false;
            while (scan < clusterEnd && frames.Count < TargetVideoFrames)
            {
                if (!ReadElementHeader(clusterBuf, ref scan, clusterEnd, out var childId, out var childSize))
                    break;
                if (Ebml.IsSegmentChild(childId))
                    break;
                if (childSize < 0 || scan + childSize > clusterEnd)
                    break;   // truncated trailing block at end of our read window
                var childEnd = scan + (int)childSize;

                if (childId == Ebml.SimpleBlock)
                {
                    if (TryParseBlock(clusterBuf, scan, childEnd, out var track, out var relTs, out var flags, out var payloadOffset, out var payloadLen)
                        && track == VideoTrackNumber && payloadLen > 0)
                    {
                        var isKeyframe = (flags & 0x80) != 0;
                        if (!foundStart)
                        {
                            // At the start of a Cue cluster the first video block is almost always the keyframe;
                            // accept it if flagged keyframe or if we're already at/after CueRelativePosition.
                            if (isKeyframe || relativePosition >= 0 || frames.Count == 0)
                                foundStart = true;
                        }
                        if (foundStart)
                        {
                            var copy = new byte[payloadLen];
                            Buffer.BlockCopy(clusterBuf, payloadOffset, copy, 0, payloadLen);
                            var relMs = (short)Math.Max(-32000, Math.Min(32000, relTs * TimestampScaleNs / 1_000_000));
                            frames.Add(new VideoFrame { RelTimeMs = relMs, Flags = (byte)(frames.Count == 0 ? (flags | 0x80) : (flags & 0x06)), Data = copy });
                        }
                    }
                }
                else if (childId == Ebml.BlockGroup)
                {
                    var bp = scan;
                    while (bp < childEnd)
                    {
                        if (!ReadElementHeader(clusterBuf, ref bp, childEnd, out var bid, out var bsz) || bsz < 0 || bp + bsz > childEnd)
                            break;
                        if (bid == Ebml.Block && TryParseBlock(clusterBuf, bp, bp + (int)bsz, out var track, out var relTs, out var flags, out var payloadOffset, out var payloadLen)
                            && track == VideoTrackNumber && payloadLen > 0)
                        {
                            foundStart = true;
                            var copy = new byte[payloadLen];
                            Buffer.BlockCopy(clusterBuf, payloadOffset, copy, 0, payloadLen);
                            var relMs = (short)Math.Max(-32000, Math.Min(32000, relTs * TimestampScaleNs / 1_000_000));
                            frames.Add(new VideoFrame { RelTimeMs = relMs, Flags = (byte)(frames.Count == 0 ? 0x80 : (flags & 0x06)), Data = copy });
                            break;
                        }
                        bp += (int)bsz;
                    }
                }
                scan = childEnd;
            }
            return frames;
        }

        private static bool TryParseBlock(byte[] buf, int start, int end, out int track, out short relTimecode, out byte flags, out int payloadOffset, out int payloadLen)
        {
            track = 0; relTimecode = 0; flags = 0; payloadOffset = 0; payloadLen = 0;
            if (start >= end) return false;
            var tLen = Ebml.VintLength(buf[start]);
            if (tLen == 0 || start + tLen + 3 > end) return false;
            var tVal = Ebml.VintValue(buf, start, tLen);
            if (tVal <= 0 || tVal > int.MaxValue) return false;
            track = (int)tVal;
            relTimecode = (short)((buf[start + tLen] << 8) | buf[start + tLen + 1]);
            flags = buf[start + tLen + 2];
            payloadOffset = start + tLen + 3;
            payloadLen = end - payloadOffset;
            return payloadLen > 0;
        }

        /// Builds a valid, minimal Matroska file containing just the primary video TrackEntry and 4 video SimpleBlocks.
        private byte[] AssembleMiniMkv(List<VideoFrame> frames)
        {
            // Shift relative timestamps so the earliest PTS is 0 (preserving B-frame reorder offsets).
            var minTs = frames.Min(f => f.RelTimeMs);
            var stepMs = Math.Max(20, Math.Min(100, DefaultFrameMs));
            var normalized = new List<VideoFrame>(TargetVideoFrames);
            var maxTs = 0;
            foreach (var f in frames)
            {
                var t = Math.Max(0, f.RelTimeMs - minTs);
                if (t > maxTs) maxTs = t;
                normalized.Add(new VideoFrame { RelTimeMs = (short)Math.Min(30000, t), Flags = f.Flags, Data = f.Data });
            }
            // Pad to 4 frames if the cluster ended early (Tizen ThumbnailExtractor rejects 1-frame clips).
            while (normalized.Count < TargetVideoFrames)
            {
                maxTs += stepMs;
                var first = normalized[0];
                normalized.Add(new VideoFrame { RelTimeMs = (short)Math.Min(30000, maxTs), Flags = 0x80, Data = first.Data });
            }
            var totalDurationMs = Math.Max(160, maxTs + stepMs);

            // 1. EBML header
            var ebmlBody = new MemoryStream();
            WriteUIntElement(ebmlBody, 0x4286, 1);        // EBMLVersion
            WriteUIntElement(ebmlBody, 0x42F7, 1);        // EBMLReadVersion
            WriteUIntElement(ebmlBody, 0x42F2, 4);        // EBMLMaxIDLength
            WriteUIntElement(ebmlBody, 0x42F3, 8);        // EBMLMaxSizeLength
            WriteStringElement(ebmlBody, 0x4282, "matroska");
            WriteUIntElement(ebmlBody, 0x4287, 4);        // DocTypeVersion
            WriteUIntElement(ebmlBody, 0x4285, 2);        // DocTypeReadVersion

            // 2. Info
            var infoBody = new MemoryStream();
            WriteUIntElement(infoBody, Ebml.TimestampScale, 1_000_000);   // 1 ms ticks
            WriteFloat64Element(infoBody, IdDuration, totalDurationMs);

            // 3. Tracks (exact original TrackEntry bytes!)
            var tracksBody = RawVideoTrackEntry;

            // 4. Cluster (Timestamp = 0 + SimpleBlocks)
            var clusterBody = new MemoryStream();
            WriteUIntElement(clusterBody, Ebml.Timestamp, 0);
            var trackVint = EncodeVint((ulong)VideoTrackNumber);
            foreach (var f in normalized)
            {
                var blockSize = trackVint.Length + 3 + f.Data.Length;
                WriteId(clusterBody, Ebml.SimpleBlock);
                WriteSizeVint(clusterBody, blockSize);
                clusterBody.Write(trackVint, 0, trackVint.Length);
                clusterBody.WriteByte((byte)((f.RelTimeMs >> 8) & 0xFF));
                clusterBody.WriteByte((byte)(f.RelTimeMs & 0xFF));
                clusterBody.WriteByte(f.Flags);
                clusterBody.Write(f.Data, 0, f.Data.Length);
            }

            // 5. Segment
            var segBody = new MemoryStream();
            WriteElement(segBody, Ebml.Info, infoBody.ToArray());
            WriteElement(segBody, Ebml.Tracks, tracksBody);
            WriteElement(segBody, Ebml.Cluster, clusterBody.ToArray());

            var output = new MemoryStream((int)(ebmlBody.Length + segBody.Length + 64));
            WriteElement(output, Ebml.EbmlHeader, ebmlBody.ToArray());
            WriteElement(output, Ebml.Segment, segBody.ToArray());
            return output.ToArray();
        }

        // ---------------- section parsers ----------------

        private static void ParseSeekHead(byte[] buf, int start, int end, Dictionary<uint, List<long>> positions)
        {
            var p = start;
            while (p < end)
            {
                if (!ReadElementHeader(buf, ref p, end, out var id, out var sz) || sz < 0 || p + sz > end)
                    break;
                var elemEnd = p + (int)sz;
                if (id == IdSeek)
                {
                    uint seekId = 0;
                    long seekPos = -1;
                    var sp = p;
                    while (sp < elemEnd)
                    {
                        if (!ReadElementHeader(buf, ref sp, elemEnd, out var cid, out var csz) || csz < 0 || sp + csz > elemEnd)
                            break;
                        if (cid == IdSeekId && csz >= 1 && csz <= 4)
                            seekId = Ebml.IdValue(buf, sp, (int)csz);
                        else if (cid == IdSeekPosition && csz >= 0 && csz <= 8)
                            seekPos = (long)Ebml.UInt(buf, sp, (int)csz);
                        sp += (int)csz;
                    }
                    if (seekId != 0 && seekPos >= 0)
                    {
                        if (!positions.TryGetValue(seekId, out var list))
                            positions[seekId] = list = new List<long>();
                        if (!list.Contains(seekPos))
                            list.Add(seekPos);
                    }
                }
                p = elemEnd;
            }
        }

        private static bool TryFirstSeek(Dictionary<uint, List<long>> positions, uint id, out long offset)
        {
            if (positions.TryGetValue(id, out var list) && list.Count > 0)
            {
                offset = list[0];
                return true;
            }
            offset = 0;
            return false;
        }

        private void ParseInfo(byte[] buf, int start, int end)
        {
            var p = start;
            double? rawDuration = null;
            while (p < end)
            {
                if (!ReadElementHeader(buf, ref p, end, out var id, out var sz) || sz < 0 || p + sz > end)
                    break;
                if (id == Ebml.TimestampScale && sz > 0 && sz <= 8)
                {
                    var scale = (long)Ebml.UInt(buf, p, (int)sz);
                    if (scale > 0) TimestampScaleNs = scale;
                }
                else if (id == IdDuration && (sz == 4 || sz == 8))
                {
                    rawDuration = ReadFloat(buf, p, (int)sz);
                }
                p += (int)sz;
            }
            if (rawDuration.HasValue && rawDuration.Value > 0)
                DurationMs = (long)Math.Round(rawDuration.Value * TimestampScaleNs / 1_000_000.0);
        }

        private void ParseTracks(byte[] buf, int start, int end)
        {
            var p = start;
            byte[] fallbackEntry = null;
            int fallbackTrack = 0;
            int fallbackFrameMs = 42;

            while (p < end)
            {
                var entryStart = p;
                if (!ReadElementHeader(buf, ref p, end, out var id, out var sz) || sz < 0 || p + sz > end)
                    break;
                var entryEnd = p + (int)sz;
                if (id == Ebml.TrackEntry)
                {
                    int trackNum = 0, trackType = 0;
                    bool isDefault = true;
                    int frameMs = 42;
                    var tp = p;
                    while (tp < entryEnd)
                    {
                        if (!ReadElementHeader(buf, ref tp, entryEnd, out var cid, out var csz) || csz < 0 || tp + csz > entryEnd)
                            break;
                        if (cid == Ebml.TrackNumber && csz > 0)
                            trackNum = (int)Ebml.UInt(buf, tp, (int)csz);
                        else if (cid == Ebml.TrackType && csz > 0)
                            trackType = (int)Ebml.UInt(buf, tp, (int)csz);
                        else if (cid == Ebml.FlagDefault && csz > 0)
                            isDefault = Ebml.UInt(buf, tp, (int)csz) != 0;
                        else if (cid == IdDefaultDuration && csz > 0)
                        {
                            var ns = Ebml.UInt(buf, tp, (int)csz);
                            if (ns >= 8_000_000 && ns <= 200_000_000)
                                frameMs = (int)Math.Round(ns / 1_000_000.0);
                        }
                        tp += (int)csz;
                    }
                    if (trackType == TrackTypeVideo && trackNum > 0)
                    {
                        var raw = new byte[entryEnd - entryStart];
                        Buffer.BlockCopy(buf, entryStart, raw, 0, raw.Length);
                        if (isDefault && RawVideoTrackEntry == null)
                        {
                            VideoTrackNumber = trackNum;
                            DefaultFrameMs = frameMs;
                            RawVideoTrackEntry = raw;
                        }
                        else if (fallbackEntry == null)
                        {
                            fallbackTrack = trackNum;
                            fallbackFrameMs = frameMs;
                            fallbackEntry = raw;
                        }
                    }
                }
                p = entryEnd;
            }
            if (RawVideoTrackEntry == null && fallbackEntry != null)
            {
                VideoTrackNumber = fallbackTrack;
                DefaultFrameMs = fallbackFrameMs;
                RawVideoTrackEntry = fallbackEntry;
            }
        }

        private void ParseCues(byte[] buf, int start, int end)
        {
            var list = new List<MatroskaCuePoint>();
            var p = start;
            while (p < end)
            {
                if (!ReadElementHeader(buf, ref p, end, out var id, out var sz) || sz < 0 || p + sz > end)
                    break;
                var elemEnd = p + (int)sz;
                if (id == IdCuePoint)
                {
                    long? cueTime = null;
                    long matchedCluster = -1, matchedRel = -1;
                    long anyCluster = -1, anyRel = -1;
                    var cp = p;
                    while (cp < elemEnd)
                    {
                        if (!ReadElementHeader(buf, ref cp, elemEnd, out var cid, out var csz) || csz < 0 || cp + csz > elemEnd)
                            break;
                        var cEnd = cp + (int)csz;
                        if (cid == IdCueTime && csz >= 0)
                            cueTime = (long)Ebml.UInt(buf, cp, (int)csz);
                        else if (cid == IdCueTrackPositions)
                        {
                            int track = 0;
                            long clusterPos = -1, relPos = -1;
                            var tp = cp;
                            while (tp < cEnd)
                            {
                                if (!ReadElementHeader(buf, ref tp, cEnd, out var tid, out var tsz) || tsz < 0 || tp + tsz > cEnd)
                                    break;
                                if (tid == IdCueTrack && tsz > 0) track = (int)Ebml.UInt(buf, tp, (int)tsz);
                                else if (tid == IdCueClusterPosition && tsz >= 0) clusterPos = (long)Ebml.UInt(buf, tp, (int)tsz);
                                else if (tid == IdCueRelativePosition && tsz >= 0) relPos = (long)Ebml.UInt(buf, tp, (int)tsz);
                                tp += (int)tsz;
                            }
                            if (clusterPos >= 0)
                            {
                                if (track == VideoTrackNumber && matchedCluster < 0)
                                {
                                    matchedCluster = clusterPos;
                                    matchedRel = relPos;
                                }
                                if (anyCluster < 0)
                                {
                                    anyCluster = clusterPos;
                                    anyRel = relPos;
                                }
                            }
                        }
                        cp = cEnd;
                    }
                    var chosenCluster = matchedCluster >= 0 ? matchedCluster : anyCluster;
                    var chosenRel = matchedCluster >= 0 ? matchedRel : anyRel;
                    if (cueTime.HasValue && chosenCluster >= 0)
                    {
                        var ms = cueTime.Value * TimestampScaleNs / 1_000_000;
                        list.Add(new MatroskaCuePoint
                        {
                            TimeMs = ms,
                            ClusterFileOffset = SegmentDataOffset + chosenCluster,
                            RelativePosition = chosenRel,
                        });
                    }
                }
                p = elemEnd;
            }
            if (list.Count > 0)
            {
                list.Sort((a, b) => a.TimeMs.CompareTo(b.TimeMs));
                Cues = list;
            }
        }

        private void ParseChapters(byte[] buf, int start, int end)
        {
            List<MatroskaChapter> best = null;
            var p = start;
            while (p < end)
            {
                if (!ReadElementHeader(buf, ref p, end, out var id, out var sz) || sz < 0 || p + sz > end)
                    break;
                var edEnd = p + (int)sz;
                if (id == IdEditionEntry)
                {
                    var chapters = new List<MatroskaChapter>();
                    var isDefault = false;
                    var ep = p;
                    while (ep < edEnd)
                    {
                        if (!ReadElementHeader(buf, ref ep, edEnd, out var cid, out var csz) || csz < 0 || ep + csz > edEnd)
                            break;
                        var cEnd = ep + (int)csz;
                        if (cid == IdEditionFlagDefault && csz > 0)
                            isDefault = Ebml.UInt(buf, ep, (int)csz) != 0;
                        else if (cid == IdChapterAtom)
                        {
                            var ch = ParseChapterAtom(buf, ep, cEnd);
                            if (ch != null) chapters.Add(ch);
                        }
                        ep = cEnd;
                    }
                    if (chapters.Count > 0 && (best == null || isDefault))
                        best = chapters;
                }
                p = edEnd;
            }
            if (best != null && best.Count > 0)
            {
                best.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));
                Chapters = best;
            }
        }

        private static MatroskaChapter ParseChapterAtom(byte[] buf, int start, int end)
        {
            long? startMs = null, endMs = null;
            var hidden = false;
            string engTitle = null, anyTitle = null;
            var p = start;
            while (p < end)
            {
                if (!ReadElementHeader(buf, ref p, end, out var id, out var sz) || sz < 0 || p + sz > end)
                    break;
                var elemEnd = p + (int)sz;
                if (id == IdChapterTimeStart && sz >= 0)
                    startMs = (long)(Ebml.UInt(buf, p, (int)sz) / 1_000_000UL);
                else if (id == IdChapterTimeEnd && sz >= 0)
                    endMs = (long)(Ebml.UInt(buf, p, (int)sz) / 1_000_000UL);
                else if (id == IdChapterFlagHidden && sz > 0)
                    hidden = Ebml.UInt(buf, p, (int)sz) != 0;
                else if (id == IdChapterDisplay)
                {
                    string title = null, lang = null;
                    var dp = p;
                    while (dp < elemEnd)
                    {
                        if (!ReadElementHeader(buf, ref dp, elemEnd, out var did, out var dsz) || dsz < 0 || dp + dsz > elemEnd)
                            break;
                        if (did == IdChapString && dsz > 0) title = Ebml.Text(buf, dp, (int)dsz).Trim();
                        else if (did == IdChapLanguage && dsz > 0) lang = Ebml.Text(buf, dp, (int)dsz).Trim();
                        dp += (int)dsz;
                    }
                    if (!string.IsNullOrEmpty(title))
                    {
                        if (anyTitle == null) anyTitle = title;
                        if (engTitle == null && (string.IsNullOrEmpty(lang) || lang.Equals("eng", StringComparison.OrdinalIgnoreCase) || lang.Equals("en", StringComparison.OrdinalIgnoreCase)))
                            engTitle = title;
                    }
                }
                p = elemEnd;
            }
            var chosen = engTitle ?? anyTitle;
            if (hidden || !startMs.HasValue || string.IsNullOrEmpty(chosen))
                return null;
            return new MatroskaChapter { StartMs = startMs.Value, EndMs = endMs, Title = chosen };
        }

        // ---------------- EBML read/write helpers ----------------

        private static bool ReadElementHeader(byte[] bytes, ref int position, int end, out uint id, out long size)
        {
            id = 0; size = 0;
            if (position >= end) return false;
            var idLen = Ebml.IdLength(bytes[position]);
            if (idLen == 0 || position + idLen >= end) return false;
            id = Ebml.IdValue(bytes, position, idLen);
            position += idLen;
            var szLen = Ebml.VintLength(bytes[position]);
            if (szLen == 0 || position + szLen > end) return false;
            size = Ebml.VintValue(bytes, position, szLen);
            position += szLen;
            return true;
        }

        private static int FindElementId(byte[] buf, uint id)
        {
            var b0 = (byte)((id >> 24) & 0xFF);
            var b1 = (byte)((id >> 16) & 0xFF);
            var b2 = (byte)((id >> 8) & 0xFF);
            var b3 = (byte)(id & 0xFF);
            for (var i = 0; i <= buf.Length - 5; i++)
            {
                if (buf[i] == b0 && buf[i + 1] == b1 && buf[i + 2] == b2 && buf[i + 3] == b3)
                {
                    var p = i;
                    if (ReadElementHeader(buf, ref p, buf.Length, out var parsed, out var sz) && parsed == id && sz > 0 && sz <= buf.Length)
                        return i;
                }
            }
            return -1;
        }

        private static double ReadFloat(byte[] buf, int offset, int length)
        {
            var tmp = new byte[length];
            for (var i = 0; i < length; i++)
                tmp[i] = buf[offset + (length - 1 - i)];
            return length == 4 ? BitConverter.ToSingle(tmp, 0) : BitConverter.ToDouble(tmp, 0);
        }

        private static void WriteId(Stream s, uint id)
        {
            if (id > 0xFFFFFF) s.WriteByte((byte)((id >> 24) & 0xFF));
            if (id > 0xFFFF) s.WriteByte((byte)((id >> 16) & 0xFF));
            if (id > 0xFF) s.WriteByte((byte)((id >> 8) & 0xFF));
            s.WriteByte((byte)(id & 0xFF));
        }

        private static byte[] EncodeVint(ulong value)
        {
            if (value < 0x7F) return new[] { (byte)(0x80 | value) };
            if (value < 0x3FFF) return new[] { (byte)(0x40 | (value >> 8)), (byte)(value & 0xFF) };
            if (value < 0x1FFFFF) return new[] { (byte)(0x20 | (value >> 16)), (byte)((value >> 8) & 0xFF), (byte)(value & 0xFF) };
            return new[] { (byte)(0x10 | (value >> 24)), (byte)((value >> 16) & 0xFF), (byte)((value >> 8) & 0xFF), (byte)(value & 0xFF) };
        }

        private static void WriteSizeVint(Stream s, long size)
        {
            var v = EncodeVint((ulong)size);
            s.Write(v, 0, v.Length);
        }

        private static void WriteElement(Stream s, uint id, byte[] payload)
        {
            WriteId(s, id);
            WriteSizeVint(s, payload.Length);
            s.Write(payload, 0, payload.Length);
        }

        private static void WriteUIntElement(Stream s, uint id, ulong value)
        {
            var bytes = new byte[8];
            var len = 1;
            var v = value;
            while (v > 0xFF) { len++; v >>= 8; }
            for (var i = len - 1; i >= 0; i--) { bytes[i] = (byte)(value & 0xFF); value >>= 8; }
            WriteId(s, id);
            WriteSizeVint(s, len);
            s.Write(bytes, 0, len);
        }

        private static void WriteStringElement(Stream s, uint id, string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            WriteElement(s, id, bytes);
        }

        private static void WriteFloat64Element(Stream s, uint id, double value)
        {
            var bytes = BitConverter.GetBytes(value);
            Array.Reverse(bytes);
            WriteElement(s, id, bytes);
        }
    }
}
