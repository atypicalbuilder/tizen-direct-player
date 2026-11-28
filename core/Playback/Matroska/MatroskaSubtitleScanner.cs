using System;
using System.Collections.Generic;

namespace Ru7100.Core.Playback.Matroska
{
    /// Reads the text subtitle tracks (ASS/SSA and SRT) of a Matroska file from the bytes the player fetches, pushed in as
    /// chunks at absolute file offsets: in order, out of order, overlapping or repeated.
    ///
    /// Feed is called by one reader at a time; the queries may run on any thread at the same time. The header (EBML header,
    /// Segment, Info, Tracks) is read when the file is fed from offset 0 and stays known after that. Blocks are stored once
    /// the tracks are known. A feed that does not continue the previous one resumes a reading it interrupted earlier when
    /// it covers that point; otherwise it resyncs at the next Cluster. A file that does not start with an EBML header is
    /// ignored until Reset.
    public sealed class MatroskaSubtitleScanner
    {
        /// Stored blocks per track; past this the earliest (by start) are dropped.
        public const int DefaultMaxBlocksPerTrack = 20000;
        /// A CodecPrivate larger than this (before or after decompression) leaves the track without a header.
        public const int MaxCodecPrivateBytes = 1 << 20;
        /// A subtitle block larger than this (before or after decompression) is skipped.
        public const int MaxBlockBytes = 256 << 10;
        /// How long a block without a BlockDuration lasts at most (it ends earlier when the next block starts).
        public const long UnknownDurationMs = 10000;

        private const int MaxInfoBytes = 1 << 20;
        private const int MaxTracksBytes = 4 << 20;
        private const long MaxClusterBytes = 1L << 32;
        private const long DefaultTimestampScale = 1000000;
        private const long MaxDurationMs = 24L * 3600 * 1000;
        private const int MaxDepth = 4;
        private static readonly byte[] ClusterId = { 0x1F, 0x43, 0xB6, 0x75 };
        private static readonly byte[] EbmlMagic = { 0x1A, 0x45, 0xDF, 0xA3 };
        private static readonly IReadOnlyList<MatroskaSubtitleTrack> NoTracks = Array.AsReadOnly(new MatroskaSubtitleTrack[0]);

        private readonly int maxBlocksPerTrack;

        // Store: guarded by storeLock, read by the queries.
        private readonly object storeLock = new object();
        private readonly Dictionary<int, TrackStore> stores = new Dictionary<int, TrackStore>();
        private IReadOnlyList<MatroskaSubtitleTrack> tracks = NoTracks;
        private bool tracksKnown;
        private long version;

        // Reader: guarded by feedLock (Feed and Reset only).
        private readonly object feedLock = new object();
        private readonly Dictionary<long, ContentDecoder> textTracks = new Dictionary<long, ContentDecoder>();
        private readonly ParseState[] stash = new ParseState[2];
        private ParseState current;
        private bool inert;
        private bool haveTracks;
        private bool haveInfo;
        private long timestampScale = DefaultTimestampScale;

        /// Creates an empty scanner.
        public MatroskaSubtitleScanner() : this(DefaultMaxBlocksPerTrack) { }

        internal MatroskaSubtitleScanner(int maxBlocksPerTrack) => this.maxBlocksPerTrack = Math.Max(1, maxBlocksPerTrack);

        /// Bytes copied into element buffers so far (header elements and subtitle blocks; never video or audio payloads).
        internal long BufferedBytes { get; private set; }

        /// Feeds that hit an unexpected exception and fell back to a resync.
        internal int RecoveredErrors { get; private set; }

        /// The subtitle tracks in file order (an immutable snapshot); empty until the Tracks element has been read.
        public IReadOnlyList<MatroskaSubtitleTrack> Tracks { get { lock (storeLock) return tracks; } }

        /// True once the Tracks element has been read.
        public bool TracksKnown { get { lock (storeLock) return tracksKnown; } }

        /// Increases whenever the tracks or the stored blocks change.
        public long Version { get { lock (storeLock) return version; } }

        /// Feeds file bytes buffer[index, index + count) that start at the absolute file offset. Never throws.
        public void Feed(long offset, byte[] buffer, int index, int count)
        {
            if (buffer == null || offset < 0 || index < 0 || count <= 0 || index > buffer.Length - count)
                return;
            lock (feedLock)
            {
                if (inert)
                    return;
                try
                {
                    FeedLocked(offset, buffer, index, count);
                }
                catch (Exception)
                {
                    // Malformed input that the checks missed: drop the reading state and resync on the next feed.
                    RecoveredErrors++;
                    current = null;
                }
            }
        }

        /// Blocks of a track showing at some moment in [fromMs, toMs], sorted by start. A block without a BlockDuration
        /// lasts until the next block of its track starts, at most UnknownDurationMs, and is returned with that duration.
        public IReadOnlyList<MatroskaSubtitleBlock> Blocks(int trackNumber, long fromMs, long toMs)
        {
            if (toMs < fromMs)
                return Array.Empty<MatroskaSubtitleBlock>();
            lock (storeLock)
            {
                if (!stores.TryGetValue(trackNumber, out var store) || store.Items.Count == 0)
                    return Array.Empty<MatroskaSubtitleBlock>();
                var items = store.Items;
                var reach = store.MaxSpanMs;
                var firstStart = fromMs > long.MinValue + reach + 1 ? fromMs - reach + 1 : long.MinValue;
                List<MatroskaSubtitleBlock> result = null;
                for (var k = store.LowerBound(firstStart); k < items.Count; k++)
                {
                    var block = items[k];
                    if (block.StartMs > toMs)
                        break;
                    var end = block.DurationMs > 0 ? block.StartMs + block.DurationMs : store.ResolvedEnd(k);
                    if (end <= fromMs)
                        continue;
                    if (block.DurationMs <= 0)
                        block = new MatroskaSubtitleBlock(block.Track, block.StartMs, end - block.StartMs, block.Text);
                    (result ??= new List<MatroskaSubtitleBlock>()).Add(block);
                }
                return (IReadOnlyList<MatroskaSubtitleBlock>)result ?? Array.Empty<MatroskaSubtitleBlock>();
            }
        }

        /// Forgets everything, for a new file.
        public void Reset()
        {
            lock (feedLock)
            {
                current = null;
                stash[0] = stash[1] = null;
                inert = false;
                haveTracks = false;
                haveInfo = false;
                timestampScale = DefaultTimestampScale;
                textTracks.Clear();
                lock (storeLock)
                {
                    stores.Clear();
                    tracks = NoTracks;
                    tracksKnown = false;
                    version++;
                }
            }
        }

        // ---- Feeding ----

        private void FeedLocked(long offset, byte[] buffer, int index, int count)
        {
            var end = offset + count;
            var state = current;
            if (state != null && state.Position > offset && state.Position < end)
            {
                // Overlap: the same file bytes again, so keep reading from where this state stands.
                Trim(ref offset, ref index, ref count, state.Position);
            }
            else if (state == null || state.Position != offset)
            {
                if (state != null && state.Synced)
                    Stash(state);
                state = TakeStash(offset, end);
                if (state != null)
                    Trim(ref offset, ref index, ref count, state.Position);
                else if (offset == 0)
                {
                    if (!haveTracks && !StartsLikeEbml(buffer, index, count))
                    {
                        inert = true;
                        current = null;
                        return;
                    }
                    state = new ParseState(0);
                }
                else if (haveTracks)
                    state = ParseState.Scanning(offset);
                else
                {
                    // Nothing to read here before the header: wait for offset 0 or the continuation of a stashed reading.
                    current = null;
                    return;
                }
                current = state;
            }
            if (!state.Synced)
            {
                // Scanning for a Cluster: a stashed reading this feed runs through is better.
                var resumed = TakeStash(offset, end);
                if (resumed != null)
                {
                    state = current = resumed;
                    Trim(ref offset, ref index, ref count, state.Position);
                }
            }
            if (state.Synced)
                DropStashesWithin(offset, end);
            Run(state, buffer, index, index + count, offset);
        }

        private static void Trim(ref long offset, ref int index, ref int count, long position)
        {
            var skip = (int)(position - offset);
            index += skip;
            count -= skip;
            offset = position;
        }

        private static bool StartsLikeEbml(byte[] buffer, int index, int count)
        {
            for (var k = 0; k < 4 && k < count; k++)
                if (buffer[index + k] != EbmlMagic[k])
                    return false;
            return true;
        }

        private void Stash(ParseState state)
        {
            for (var k = 0; k < stash.Length; k++)
                if (stash[k] != null && stash[k].Position == state.Position)
                {
                    stash[k] = state;
                    return;
                }
            // Keep the two most recent readings: the older one moves out.
            stash[1] = stash[0];
            stash[0] = state;
        }

        private ParseState TakeStash(long offset, long end)
        {
            for (var k = 0; k < stash.Length; k++)
            {
                var candidate = stash[k];
                if (candidate != null && candidate.Position >= offset && candidate.Position < end)
                {
                    stash[k] = null;
                    return candidate;
                }
            }
            return null;
        }

        private void DropStashesWithin(long offset, long end)
        {
            // A synced reading that runs through a stashed position makes that stash redundant.
            for (var k = 0; k < stash.Length; k++)
                if (stash[k] != null && stash[k].Position >= offset && stash[k].Position <= end)
                    stash[k] = null;
        }

        private void Run(ParseState s, byte[] buffer, int i, int end, long offset)
        {
            var baseAt = offset - i; // file offset of buffer[0]
            while (i < end)
            {
                switch (s.Mode)
                {
                    case Mode.Skip:
                    {
                        long available = end - i;
                        if (s.SkipRemaining > available)
                        {
                            if (s.Probation)
                                Record(s, buffer, i, end - i);
                            s.SkipRemaining -= available;
                            i = end;
                            break;
                        }
                        var n = (int)s.SkipRemaining;
                        if (s.Probation)
                            Record(s, buffer, i, n);
                        i += n;
                        s.SkipRemaining = 0;
                        ElementDone(s, baseAt + i);
                        break;
                    }
                    case Mode.Header:
                    {
                        var b = buffer[i++];
                        if (s.Probation)
                            Record(s, buffer, i - 1, 1);
                        if (s.HeaderLength == 0)
                        {
                            s.IdLength = Ebml.IdLength(b);
                            if (s.IdLength == 0)
                            {
                                Fail(s, 0);
                                break;
                            }
                        }
                        s.Header[s.HeaderLength++] = b;
                        if (s.HeaderLength == s.IdLength + 1)
                        {
                            s.SizeLength = Ebml.VintLength(b);
                            if (s.SizeLength == 0)
                            {
                                Fail(s, s.HeaderLength);
                                break;
                            }
                        }
                        if (s.HeaderLength > s.IdLength && s.HeaderLength == s.IdLength + s.SizeLength)
                        {
                            var id = Ebml.IdValue(s.Header, 0, s.IdLength);
                            var size = Ebml.VintValue(s.Header, s.IdLength, s.SizeLength);
                            var headerLength = s.HeaderLength;
                            s.HeaderLength = 0;
                            OnHeader(s, id, size, baseAt + i, headerLength);
                        }
                        break;
                    }
                    case Mode.Collect:
                    {
                        var n = Math.Min(s.CollectTarget - s.CollectLength, end - i);
                        Buffer.BlockCopy(buffer, i, s.Collect, s.CollectLength, n);
                        if (s.Probation)
                            Record(s, buffer, i, n);
                        s.CollectLength += n;
                        BufferedBytes += n;
                        i += n;
                        if (s.CollectLength == s.CollectTarget)
                            OnCollected(s, baseAt + i);
                        break;
                    }
                    case Mode.BlockPrefix:
                    {
                        var b = buffer[i++];
                        s.Prefix[s.PrefixLength++] = b;
                        if (s.PrefixLength == 1)
                        {
                            var length = Ebml.VintLength(b);
                            if (length == 0 || length + 3 > s.BlockSize)
                            {
                                Skip(s, s.BlockSize - 1, baseAt + i);
                                break;
                            }
                            s.PrefixNeed = length + 3;
                        }
                        if (s.PrefixLength == s.PrefixNeed)
                            OnBlockPrefix(s, baseAt + i);
                        break;
                    }
                    case Mode.Scan:
                    {
                        if (s.Matched == 0)
                        {
                            var k = i;
                            while (k < end && buffer[k] != 0x1F)
                                k++;
                            if (k == end)
                            {
                                i = end;
                                break;
                            }
                            s.Matched = 1;
                            i = k + 1;
                        }
                        else if (buffer[i] == ClusterId[s.Matched])
                        {
                            i++;
                            if (++s.Matched == 4)
                                BeginProbation(s);
                        }
                        else
                            s.Matched = 0; // look at this byte again as a possible start
                        break;
                    }
                    default:
                        i = end;
                        break;
                }
                if (s.Replay != null)
                {
                    // Bytes already consumed that a real Cluster may start in: scan them again before going on.
                    var replay = s.Replay;
                    s.Replay = null;
                    Run(s, replay, 0, replay.Length, baseAt + i - replay.Length);
                }
            }
            s.Position = baseAt + end;
        }

        private static void Record(ParseState s, byte[] buffer, int index, int count)
        {
            // A Cluster candidate is at most ~42 bytes long before its Timestamp is read.
            if (s.ProbeLength + count > s.Probe.Length)
                count = s.Probe.Length - s.ProbeLength;
            if (count <= 0)
                return;
            Buffer.BlockCopy(buffer, index, s.Probe, s.ProbeLength, count);
            s.ProbeLength += count;
        }

        private void OnHeader(ParseState s, uint id, long size, long dataStart, int headerLength)
        {
            var elementStart = dataStart - headerLength;
            // An unknown-size Cluster ends at the next Segment child, an unknown-size Segment at the next EBML header.
            while (s.Depth > 0)
            {
                var top = s.Depth - 1;
                if (s.FrameEnd[top] >= 0)
                    break;
                var parentId = s.FrameId[top];
                if ((parentId == Ebml.Cluster && (Ebml.IsSegmentChild(id) || id == Ebml.EbmlHeader))
                    || (parentId == Ebml.Segment && id == Ebml.EbmlHeader))
                    s.Depth--;
                else
                    break;
            }
            var parent = s.Depth == 0 ? 0u : s.FrameId[s.Depth - 1];
            var parentEnd = s.Depth == 0 ? -1L : s.FrameEnd[s.Depth - 1];
            if (size >= 0 && parentEnd >= 0 && dataStart + size > parentEnd)
            {
                Fail(s, headerLength);
                return;
            }
            if (s.Probation && !ProbationAccepts(s, id, size))
            {
                Fail(s, 0);
                return;
            }
            if (parent == 0)
            {
                if (elementStart == 0 && id != Ebml.EbmlHeader && !haveTracks)
                {
                    inert = true;
                    s.Mode = Mode.Lost;
                }
                else if (id == Ebml.EbmlHeader && size >= 0)
                    Skip(s, size, dataStart);
                else if (id == Ebml.Segment)
                    Push(s, id, size, dataStart);
                else if (id == Ebml.Void && size >= 0)
                    Skip(s, size, dataStart);
                else
                    Fail(s, headerLength);
                return;
            }
            if (size < 0 && !(parent == Ebml.Segment && id == Ebml.Cluster))
            {
                Fail(s, headerLength);
                return;
            }
            switch (parent)
            {
                case Ebml.Segment:
                    switch (id)
                    {
                        case Ebml.Cluster:
                            if (size > MaxClusterBytes)
                            {
                                Fail(s, headerLength);
                                return;
                            }
                            s.ClusterTimestampKnown = false;
                            Push(s, id, size, dataStart);
                            return;
                        case Ebml.Info:
                            if (haveInfo || size > MaxInfoBytes)
                                Skip(s, size, dataStart);
                            else
                                Collect(s, Purpose.Info, (int)size, dataStart);
                            return;
                        case Ebml.Tracks:
                            if (haveTracks || size > MaxTracksBytes)
                                Skip(s, size, dataStart);
                            else
                                Collect(s, Purpose.Tracks, (int)size, dataStart);
                            return;
                        case Ebml.SeekHead:
                        case Ebml.Cues:
                        case Ebml.Chapters:
                        case Ebml.Tags:
                        case Ebml.Attachments:
                        case Ebml.Void:
                        case Ebml.Crc32:
                            Skip(s, size, dataStart);
                            return;
                        default:
                            // Not a Segment child: the reading is off track, so do not trust the size.
                            Fail(s, headerLength);
                            return;
                    }
                case Ebml.Cluster:
                    switch (id)
                    {
                        case Ebml.Timestamp:
                            if (size > 8)
                                Fail(s, headerLength);
                            else
                                Collect(s, Purpose.Timestamp, (int)size, dataStart);
                            return;
                        case Ebml.SimpleBlock:
                            BeginBlock(s, size, false, dataStart);
                            return;
                        case Ebml.BlockGroup:
                            s.GroupHasBlock = false;
                            s.GroupDuration = 0;
                            s.GroupText = null;
                            Push(s, id, size, dataStart);
                            return;
                        case Ebml.Position:
                        case Ebml.PrevSize:
                        case Ebml.SilentTracks:
                        case Ebml.EncryptedBlock:
                        case Ebml.Void:
                        case Ebml.Crc32:
                            Skip(s, size, dataStart);
                            return;
                        default:
                            if (parentEnd >= 0)
                                Skip(s, size, dataStart); // an unknown child, bounded by its Cluster
                            else
                                Fail(s, headerLength);
                            return;
                    }
                case Ebml.BlockGroup:
                    if (id == Ebml.Block)
                        BeginBlock(s, size, true, dataStart);
                    else if (id == Ebml.BlockDuration && size <= 8)
                        Collect(s, Purpose.BlockDuration, (int)size, dataStart);
                    else
                        Skip(s, size, dataStart);
                    return;
                default:
                    Fail(s, headerLength);
                    return;
            }
        }

        private static bool ProbationAccepts(ParseState s, uint id, long size)
        {
            switch (s.ProbationStep)
            {
                case 0:
                    s.ProbationStep = 1;
                    return id == Ebml.Cluster && (size < 0 || (size >= 3 && size <= MaxClusterBytes));
                case 1:
                    if (id == Ebml.Crc32 && size == 4)
                    {
                        s.ProbationStep = 2;
                        return true;
                    }
                    return id == Ebml.Timestamp && size >= 1 && size <= 8;
                default:
                    return id == Ebml.Timestamp && size >= 1 && size <= 8;
            }
        }

        private void BeginProbation(ParseState s)
        {
            s.Matched = 0;
            s.Depth = 0;
            s.FrameId[0] = Ebml.Segment; // stands for the Segment around the Cluster, its end unknown
            s.FrameEnd[0] = -1;
            s.Depth = 1;
            s.Mode = Mode.Header;
            for (var k = 0; k < 4; k++)
                s.Header[k] = ClusterId[k];
            s.HeaderLength = 4;
            s.IdLength = 4;
            for (var k = 0; k < 4; k++)
                s.Probe[k] = ClusterId[k];
            s.ProbeLength = 4;
            s.Probation = true;
            s.ProbationStep = 0;
        }

        private void Push(ParseState s, uint id, long size, long dataStart)
        {
            if (s.Depth == MaxDepth)
            {
                Fail(s, 0);
                return;
            }
            s.FrameId[s.Depth] = id;
            s.FrameEnd[s.Depth] = size < 0 ? -1 : dataStart + size;
            s.Depth++;
            ElementDone(s, dataStart);
        }

        private void Skip(ParseState s, long size, long dataStart)
        {
            if (size <= 0)
            {
                ElementDone(s, dataStart);
                return;
            }
            s.Mode = Mode.Skip;
            s.SkipRemaining = size;
        }

        private void Collect(ParseState s, Purpose purpose, int size, long dataStart)
        {
            if (s.Collect == null || s.Collect.Length < size)
                s.Collect = new byte[Math.Max(size, 4096)];
            s.Purpose = purpose;
            s.CollectLength = 0;
            s.CollectTarget = size;
            s.Mode = Mode.Collect;
            if (size == 0)
                OnCollected(s, dataStart);
        }

        private void BeginBlock(ParseState s, long size, bool inGroup, long dataStart)
        {
            if (size < 4 || textTracks.Count == 0 || !s.ClusterTimestampKnown)
            {
                Skip(s, size, dataStart);
                return;
            }
            s.Mode = Mode.BlockPrefix;
            s.BlockSize = size;
            s.InGroup = inGroup;
            s.PrefixLength = 0;
            s.PrefixNeed = 1;
        }

        private void OnBlockPrefix(ParseState s, long position)
        {
            var trackLength = s.PrefixNeed - 3;
            var track = Ebml.VintValue(s.Prefix, 0, trackLength);
            var relative = (short)((s.Prefix[trackLength] << 8) | s.Prefix[trackLength + 1]);
            var flags = s.Prefix[trackLength + 2];
            var remaining = s.BlockSize - s.PrefixNeed;
            // Laced subtitle blocks do not occur in practice and are skipped.
            if ((flags & 0x06) == 0 && remaining <= MaxBlockBytes && track > 0 && textTracks.ContainsKey(track))
            {
                s.BlockTrack = track;
                s.BlockTicks = s.ClusterTimestamp + relative;
                Collect(s, Purpose.BlockPayload, (int)remaining, position);
            }
            else
                Skip(s, remaining, position);
        }

        private void OnCollected(ParseState s, long position)
        {
            switch (s.Purpose)
            {
                case Purpose.Info:
                    var scale = MatroskaHeader.ReadTimestampScale(s.Collect, s.CollectLength);
                    if (scale > 0)
                        timestampScale = scale;
                    haveInfo = true;
                    break;
                case Purpose.Tracks:
                    ReadTracks(s.Collect, s.CollectLength);
                    break;
                case Purpose.Timestamp:
                    s.ClusterTimestamp = (long)Ebml.UInt(s.Collect, 0, s.CollectLength);
                    s.ClusterTimestampKnown = true;
                    s.Probation = false;
                    s.ProbeLength = 0;
                    break;
                case Purpose.BlockDuration:
                    s.GroupDuration = (long)Math.Min(Ebml.UInt(s.Collect, 0, s.CollectLength), long.MaxValue / 2);
                    break;
                case Purpose.BlockPayload:
                    var text = DecodeBlock(s.BlockTrack, s.Collect, s.CollectLength);
                    if (text != null)
                    {
                        if (s.InGroup)
                        {
                            s.GroupHasBlock = true;
                            s.GroupTrack = s.BlockTrack;
                            s.GroupTicks = s.BlockTicks;
                            s.GroupText = text;
                        }
                        else
                            Publish(s.BlockTrack, s.BlockTicks, 0, text);
                    }
                    break;
            }
            if (s.Collect.Length > MaxBlockBytes)
                s.Collect = null; // do not hold a large header buffer for the rest of the file
            ElementDone(s, position);
        }

        private void ElementDone(ParseState s, long position)
        {
            s.Mode = Mode.Header;
            s.HeaderLength = 0;
            while (s.Depth > 0)
            {
                var top = s.Depth - 1;
                var end = s.FrameEnd[top];
                if (end < 0 || position < end)
                    return;
                if (position > end)
                {
                    Fail(s, 0);
                    return;
                }
                if (s.FrameId[top] == Ebml.BlockGroup && s.GroupHasBlock)
                {
                    s.GroupHasBlock = false;
                    Publish(s.GroupTrack, s.GroupTicks, s.GroupDuration, s.GroupText);
                }
                s.Depth--;
            }
        }

        /// The reading lost track of the elements: scan for the next Cluster. headerBytes: how many bytes of the element
        /// header just read (still in s.Header) to scan again after their first; a rejected Cluster candidate scans again
        /// every byte after its ID's first.
        private void Fail(ParseState s, int headerBytes)
        {
            byte[] replay = null;
            if (s.Probation && s.ProbeLength > 1)
            {
                replay = new byte[s.ProbeLength - 1];
                Buffer.BlockCopy(s.Probe, 1, replay, 0, replay.Length);
            }
            else if (!s.Probation && headerBytes > 1)
            {
                replay = new byte[headerBytes - 1];
                Buffer.BlockCopy(s.Header, 1, replay, 0, replay.Length);
            }
            s.Depth = 0;
            s.HeaderLength = 0;
            s.Probation = false;
            s.ProbeLength = 0;
            s.GroupHasBlock = false;
            s.Matched = 0;
            if (haveTracks && !inert)
            {
                s.Mode = Mode.Scan;
                s.Replay = replay;
            }
            else
                s.Mode = Mode.Lost;
        }

        // ---- Header and blocks ----

        private void ReadTracks(byte[] bytes, int length)
        {
            var entries = MatroskaHeader.ReadTracks(bytes, length, MaxCodecPrivateBytes);
            if (entries == null)
                return;
            var list = new List<MatroskaSubtitleTrack>();
            var newStores = new Dictionary<int, TrackStore>();
            textTracks.Clear();
            foreach (var entry in entries)
            {
                if (!entry.IsSubtitle || entry.Number <= 0 || entry.Number > int.MaxValue)
                    continue;
                string header = null;
                if (entry.IsText && entry.CodecPrivate != null)
                {
                    var privateDecoder = ContentDecoder.ForPrivate(entry.Encodings);
                    var raw = privateDecoder == null ? entry.CodecPrivate
                        : privateDecoder.Decode(entry.CodecPrivate, 0, entry.CodecPrivate.Length, MaxCodecPrivateBytes);
                    if (raw != null)
                        header = MatroskaHeader.CleanText(raw, 0, raw.Length);
                }
                var track = new MatroskaSubtitleTrack((int)entry.Number, list.Count, entry.CodecId, entry.Language, entry.LanguageBcp47,
                    entry.Name, entry.FlagDefault, entry.FlagForced, header);
                list.Add(track);
                var frames = ContentDecoder.ForFrames(entry.Encodings);
                if ((track.IsAss || track.IsSrt) && (frames == null || frames.Supported) && !textTracks.ContainsKey(entry.Number))
                {
                    textTracks[entry.Number] = frames;
                    newStores[track.Number] = new TrackStore();
                }
            }
            haveTracks = true;
            lock (storeLock)
            {
                stores.Clear();
                foreach (var pair in newStores)
                    stores[pair.Key] = pair.Value;
                tracks = Array.AsReadOnly(list.ToArray());
                tracksKnown = true;
                version++;
            }
        }

        private string DecodeBlock(long track, byte[] bytes, int length)
        {
            if (!textTracks.TryGetValue(track, out var decoder))
                return null;
            if (decoder == null)
                return MatroskaHeader.CleanText(bytes, 0, length);
            var decoded = decoder.Decode(bytes, 0, length, MaxBlockBytes);
            return decoded == null ? null : MatroskaHeader.CleanText(decoded, 0, decoded.Length);
        }

        private long ToMs(long ticks) => (long)Math.Round(ticks * (double)timestampScale / 1000000.0, MidpointRounding.AwayFromZero);

        private void Publish(long track, long ticks, long durationTicks, string text)
        {
            var start = ToMs(ticks);
            var duration = durationTicks > 0 ? ToMs(ticks + durationTicks) - start : 0;
            if (duration < 0 || duration > MaxDurationMs)
                duration = 0; // nonsense from a damaged file: treat it as unknown
            lock (storeLock)
            {
                if (stores.TryGetValue((int)track, out var store) && store.Add(new MatroskaSubtitleBlock((int)track, start, duration, text), maxBlocksPerTrack))
                    version++;
            }
        }

        // ---- State ----

        private enum Mode { Header, Skip, Collect, BlockPrefix, Scan, Lost }

        private enum Purpose { Info, Tracks, Timestamp, BlockDuration, BlockPayload }

        /// Where one reading of the file stands; a jump elsewhere stashes it so a later feed can resume it.
        private sealed class ParseState
        {
            public long Position;
            public Mode Mode;
            public long SkipRemaining;
            public byte[] Replay;

            public readonly uint[] FrameId = new uint[MaxDepth];
            public readonly long[] FrameEnd = new long[MaxDepth];
            public int Depth;

            public readonly byte[] Header = new byte[12];
            public int HeaderLength, IdLength, SizeLength;

            public byte[] Collect;
            public int CollectLength, CollectTarget;
            public Purpose Purpose;

            public readonly byte[] Prefix = new byte[11];
            public int PrefixLength, PrefixNeed;
            public long BlockSize;
            public bool InGroup;
            public long BlockTrack, BlockTicks;

            public long ClusterTimestamp;
            public bool ClusterTimestampKnown;

            public bool GroupHasBlock;
            public long GroupTrack, GroupTicks, GroupDuration;
            public string GroupText;

            public bool Probation;
            public int ProbationStep;
            public readonly byte[] Probe = new byte[48];
            public int ProbeLength;

            public int Matched;

            public ParseState(long position)
            {
                Position = position;
                Mode = Mode.Header;
            }

            public static ParseState Scanning(long position) => new ParseState(position) { Mode = Mode.Scan };

            /// Reading elements in step with the file (not scanning, lost or checking a Cluster candidate).
            public bool Synced => !Probation && Mode != Mode.Scan && Mode != Mode.Lost;
        }

        /// One track's blocks sorted by start (ties keep arrival order).
        private sealed class TrackStore
        {
            public readonly List<MatroskaSubtitleBlock> Items = new List<MatroskaSubtitleBlock>();
            /// The longest time any stored block shows, so a query knows how far back to look.
            public long MaxSpanMs = UnknownDurationMs;

            /// Index of the first block starting at or after startMs.
            public int LowerBound(long startMs)
            {
                int lo = 0, hi = Items.Count;
                while (lo < hi)
                {
                    var mid = (lo + hi) >> 1;
                    if (Items[mid].StartMs < startMs)
                        lo = mid + 1;
                    else
                        hi = mid;
                }
                return lo;
            }

            /// Stores the block unless the same text already starts at the same time; false for a duplicate.
            public bool Add(MatroskaSubtitleBlock block, int max)
            {
                var k = Items.Count;
                if (k > 0 && Items[k - 1].StartMs > block.StartMs)
                    k = LowerBound(block.StartMs);
                else
                    while (k > 0 && Items[k - 1].StartMs == block.StartMs)
                        k--;
                while (k < Items.Count && Items[k].StartMs == block.StartMs)
                {
                    if (Items[k].Text == block.Text)
                        return false;
                    k++;
                }
                Items.Insert(k, block);
                if (block.DurationMs > MaxSpanMs)
                    MaxSpanMs = block.DurationMs;
                if (Items.Count > max)
                    Items.RemoveRange(0, Items.Count - max + max / 20); // trim in batches, not one block at a time
                return true;
            }

            /// Where a block without a duration ends: the next later start in its track, at most UnknownDurationMs on.
            public long ResolvedEnd(int index)
            {
                var start = Items[index].StartMs;
                var limit = start + UnknownDurationMs;
                for (var k = index + 1; k < Items.Count; k++)
                    if (Items[k].StartMs > start)
                        return Math.Min(Items[k].StartMs, limit);
                return limit;
            }
        }
    }
}
