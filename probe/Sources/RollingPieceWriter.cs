using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using MonoTorrent;
using MonoTorrent.Client;
using MonoTorrent.PieceWriter;
using ReusableTasks;

namespace Ru7100Probe
{
    internal static class TorrentFileEdges
    {
        public static int HeadEnd(ITorrentManagerFile file, long bytes, int pieceLength)
        {
            var headBytes = Math.Min(file.Length, Math.Max(1, bytes));
            return (int)((file.OffsetInTorrent + headBytes - 1) / pieceLength);
        }

        public static int TailStart(ITorrentManagerFile file, long bytes, int pieceLength)
        {
            var start = Math.Max(0, file.Length - Math.Max(1, bytes));
            return (int)((file.OffsetInTorrent + start) / pieceLength);
        }
    }

    /// Bounded storage for streaming torrents on the TV, whose internal storage is too small for a whole movie.
    ///
    /// MonoTorrent's default writer stores every downloaded byte at its file offset, so a 6 GB movie needs 6 GB.
    /// This writer keeps each registered torrent in ONE cache file of fixed size, cut into piece-sized slots, and
    /// maps torrent pieces to slots on demand. When the cache is full it evicts the piece that matters least for
    /// playback (already watched, far behind the playhead; else furthest ahead), and clears that piece from the
    /// torrent's "have" bitfields so MonoTorrent downloads it again if the player seeks back to it.
    ///
    /// MonoTorrent hashes a piece from its blocks as they arrive and does not read the stored piece back, so this
    /// writer is the only check on what it stores: each slot records which bytes were written since the slot was given
    /// to its piece, and a read stops at the first byte that was not. A piece that lost its slot while it was still
    /// downloading (its later blocks then land in a slot another piece used) therefore reads short, its "have" bit is
    /// cleared and MonoTorrent downloads it again, instead of the player getting the other piece's bytes.
    ///
    /// The playhead is the global byte offset the player last read (set through <see cref="Cache.ReadPosition"/>).
    /// The first and last pieces of the file being played are pinned: MKV/MP4 keep their index there.
    ///
    /// Torrents that are not registered (by download directory) go to the fallback writer unchanged.
    internal sealed class RollingPieceWriter : IPieceWriter
    {
        private readonly IPieceWriter fallback;
        private readonly Action<string> log;
        private readonly List<Cache> caches = new List<Cache>();

        public RollingPieceWriter(IPieceWriter fallback, Action<string> log = null)
        {
            this.fallback = fallback ?? throw new ArgumentNullException(nameof(fallback));
            this.log = log;
        }

        public int OpenFiles => fallback.OpenFiles;
        public int MaximumOpenFiles => fallback.MaximumOpenFiles;

        /// Routes every file under <paramref name="directory"/> to a bounded cache file at <paramref name="cachePath"/>.
        /// The torrent's piece geometry is read from <paramref name="manager"/> when the first block arrives (after metadata).
        public Cache Register(string directory, TorrentManager manager, string cachePath, long capacityBytes)
        {
            var cache = new Cache(this, Normalize(directory), manager, cachePath, capacityBytes);
            lock (caches)
                caches.Add(cache);
            return cache;
        }

        public void Unregister(Cache cache)
        {
            if (cache == null)
                return;
            lock (caches)
                caches.Remove(cache);
            cache.Dispose();
        }

        private Cache Find(ITorrentManagerFile file)
        {
            var path = file?.FullPath;
            if (path == null)
                return null;
            lock (caches)
                foreach (var cache in caches)
                    if (path.StartsWith(cache.Directory, StringComparison.Ordinal))
                        return cache;
            return null;
        }

        private static string Normalize(string directory) =>
            directory.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal) ? directory : directory + Path.DirectorySeparatorChar;

        public async ReusableTask WriteAsync(ITorrentManagerFile file, long offset, ReadOnlyMemory<byte> buffer)
        {
            var cache = Find(file);
            if (cache == null)
            {
                await fallback.WriteAsync(file, offset, buffer);
                return;
            }
            var probe = LoopProbe.Disk.Enter("cache write");
            try { cache.Write(file, offset, buffer); }
            finally { LoopProbe.Disk.Leave(probe); }
        }

        public async ReusableTask<int> ReadAsync(ITorrentManagerFile file, long offset, Memory<byte> buffer)
        {
            var cache = Find(file);
            if (cache == null)
                return await fallback.ReadAsync(file, offset, buffer);
            var probe = LoopProbe.Disk.Enter("cache read");
            try { return cache.Read(file, offset, buffer); }
            finally { LoopProbe.Disk.Leave(probe); }
        }

        public async ReusableTask<bool> ExistsAsync(ITorrentManagerFile file)
        {
            var cache = Find(file);
            if (cache == null)
                return await fallback.ExistsAsync(file);
            var probe = LoopProbe.Disk.Enter("cache exists");
            try { return cache.HasData; }
            finally { LoopProbe.Disk.Leave(probe); }
        }

        public async ReusableTask CloseAsync(ITorrentManagerFile file)
        {
            if (Find(file) == null)
                await fallback.CloseAsync(file);
        }

        public async ReusableTask FlushAsync(ITorrentManagerFile file)
        {
            var cache = Find(file);
            if (cache == null)
                await fallback.FlushAsync(file);
            else
                cache.Flush();
        }

        public async ReusableTask MoveAsync(ITorrentManagerFile file, string fullPath, bool overwrite)
        {
            // Streaming torrents never move their files; keep the fallback's behaviour for everything else.
            if (Find(file) == null)
                await fallback.MoveAsync(file, fullPath, overwrite);
        }

        public ReusableTask SetMaximumOpenFilesAsync(int maximumOpenFiles) => fallback.SetMaximumOpenFilesAsync(maximumOpenFiles);

        public void Dispose()
        {
            lock (caches)
            {
                foreach (var cache in caches)
                    cache.Dispose();
                caches.Clear();
            }
            fallback.Dispose();
        }

        private void Log(string message) => log?.Invoke("cache: " + message);

        // ---------------- one torrent ----------------

        internal sealed class Cache : IDisposable
        {
            private readonly RollingPieceWriter owner;
            private readonly TorrentManager manager;
            private readonly string path;
            private readonly long capacityBytes;
            private readonly object gate = new object();
            private FileStream stream;      // disk-backed when a path is given
            private byte[][] memory;        // RAM-backed otherwise (one buffer per slot, allocated on first use)
            private int pieceLength;
            private int slotCount;
            private int[] slotPiece;                 // slot -> piece (-1 free)
            private List<int>[] written;             // slot -> byte ranges written for its piece: start, end, start, end ... (sorted, merged)
            private Dictionary<int, int> pieceSlot;  // piece -> slot
            private Stack<int> free;
            private readonly HashSet<int> pinned = new HashSet<int>();
            private readonly HashSet<int> prefetched = new HashSet<int>();
            private readonly HashSet<int> transient = new HashSet<int>();
            private CancellationToken prefetchHold;
            private long readPosition = -1;
            private int lastWritten = -1;
            private bool disposed;

            public Cache(RollingPieceWriter owner, string directory, TorrentManager manager, string path, long capacityBytes)
            {
                this.owner = owner;
                Directory = directory;
                this.manager = manager;
                this.path = path;
                this.capacityBytes = capacityBytes;
            }

            public string Directory { get; }

            /// Global byte offset (torrent space) the player last read; -1 until playback starts.
            public long ReadPosition
            {
                get => Interlocked.Read(ref readPosition);
                set => Interlocked.Exchange(ref readPosition, value);
            }

            /// Bytes kept behind the playhead for quick rewinds; the rest of the cache buffers ahead.
            public long BehindBytes { get; set; } = 256L * 1024 * 1024;

            public long CapacityBytes => capacityBytes;
            public int Evictions { get; private set; }
            public int Refetches { get; private set; }
            /// Reads of a verified piece that stopped at bytes never written to its slot (it lost a slot while downloading).
            public int IncompleteReads { get; private set; }
            /// Reads of a piece that is marked present but has no slot (see Read).
            public int OrphanReads { get; private set; }

            public bool HasData { get { lock (gate) return pieceSlot != null && pieceSlot.Count > 0; } }

            /// Stall watch: whether the cache lock is free right now, and the thread that last took it at a marked site.
            internal bool GateFree()
            {
                if (!Monitor.TryEnter(gate))
                    return false;
                Monitor.Exit(gate);
                return true;
            }
            internal volatile string GateHolder = "?";
            private void Took(string site) => GateHolder = site + " on thread " + Environment.CurrentManagedThreadId + LoopProbe.Where();

            /// Bytes this cache holds right now: allocated RAM slot buffers (they are reused, not freed, on eviction), or
            /// stored pieces in disk mode.
            public long AllocatedBytes
            {
                get
                {
                    lock (gate)
                    {
                        Took("AllocatedBytes");
                        if (pieceLength == 0)
                            return 0;
                        if (memory != null)
                            return (long)memory.Count(slot => slot != null) * pieceLength;
                        return (long)(pieceSlot?.Count ?? 0) * pieceLength;
                    }
                }
            }

            /// Pieces currently stored, and stored pieces at or ahead of the playhead.
            public (int stored, int ahead, int slots) Occupancy()
            {
                lock (gate)
                {
                    Took("Occupancy");
                    if (pieceSlot == null)
                        return (0, 0, 0);
                    var head = PlayheadPiece();
                    return (pieceSlot.Count, head < 0 ? pieceSlot.Count : pieceSlot.Keys.Count(p => p >= head), slotCount);
                }
            }

            /// Slots available for buffering ahead of the playhead (capacity minus the rewind window and pins). Never
            /// fewer than two: the stream needs the piece after the playhead's before it can finish the playhead's.
            public int AheadSlots
            {
                get
                {
                    lock (gate)
                    {
                        Took("AheadSlots");
                            return pieceLength == 0 ? 0 : AheadSlotsLocked();
                    }
                }
            }

            /// Keeps the first and last <paramref name="bytes"/> of the file being played (container index), and moves
            /// the playhead to the file's start: a cache that still holds the pieces of an earlier position (a replay,
            /// a resume, the next file of a pack) must rank them by where this play begins, not where the last one ended.
            public void Pin(ITorrentManagerFile file, long bytes)
            {
                lock (gate)
                {
                    Took("Pin");
                    prefetched.Clear();
                    pinned.Clear();
                    ReadPosition = file.OffsetInTorrent;
                    PinEdges(file, bytes, pinned);
                }
            }

            public void PinPrefetch(ITorrentManagerFile file, long bytes, bool shared, CancellationToken hold)
            {
                lock (gate)
                {
                    Took("PinPrefetch");
                    if (hold.IsCancellationRequested)
                        return;
                    if (!shared)
                    {
                        pinned.Clear();
                        ReadPosition = file.OffsetInTorrent;
                    }
                    prefetchHold = hold;
                    prefetched.Clear();
                    PinEdges(file, bytes, prefetched);
                    prefetched.ExceptWith(pinned);
                }
            }

            private void PinEdges(ITorrentManagerFile file, long bytes, HashSet<int> target)
            {
                EnsureGeometry();
                var headEnd = TorrentFileEdges.HeadEnd(file, bytes, pieceLength);
                for (var piece = file.StartPieceIndex; piece <= headEnd; piece++)
                    target.Add(piece);
                var tailStart = TorrentFileEdges.TailStart(file, bytes, pieceLength);
                for (var piece = tailStart; piece <= file.EndPieceIndex; piece++)
                    target.Add(piece);
            }

            public bool HasPiece(int piece)
            {
                lock (gate)
                    return !disposed && pieceSlot != null && pieceSlot.ContainsKey(piece);
            }

            /// Temporarily protects a 1-2 piece range (e.g., an uncached seek-preview keyframe) from eviction while it downloads.
            public void SetTransientPins(int firstPiece, int lastPiece)
            {
                lock (gate)
                {
                    transient.Clear();
                    for (var p = firstPiece; p <= lastPiece; p++)
                        transient.Add(p);
                }
            }

            public void ClearTransientPins()
            {
                lock (gate)
                    transient.Clear();
            }

            private bool IsPinned(int piece) =>
                pinned.Contains(piece) || transient.Contains(piece) || (!prefetchHold.IsCancellationRequested && prefetched.Contains(piece));

            public void Write(ITorrentManagerFile file, long offset, ReadOnlyMemory<byte> buffer)
            {
                lock (gate)
                {
                    Took("Write");
                    if (disposed)
                        return;
                    EnsureGeometry();
                    var global = file.OffsetInTorrent + offset;
                    var data = AsArray(buffer, out var start, out var length);
                    while (length > 0)
                    {
                        var piece = (int)(global / pieceLength);
                        var inPiece = (int)(global % pieceLength);
                        var chunk = Math.Min(length, pieceLength - inPiece);
                        var slot = SlotFor(piece);
                        if (memory != null)
                            Buffer.BlockCopy(data, start, memory[slot] ?? (memory[slot] = new byte[pieceLength]), inPiece, chunk);
                        else
                        {
                            stream.Seek((long)slot * pieceLength + inPiece, SeekOrigin.Begin);
                            stream.Write(data, start, chunk);
                        }
                        MarkWritten(slot, inPiece, inPiece + chunk);
                        lastWritten = piece;
                        global += chunk;
                        start += chunk;
                        length -= chunk;
                    }
                }
            }

            public int Read(ITorrentManagerFile file, long offset, Memory<byte> buffer)
            {
                lock (gate)
                {
                    Took("Read");
                    var total = ReadLocked(file.OffsetInTorrent + offset, buffer, out var missing, out var incomplete);
                    if (incomplete && MarkedPresent(missing))
                    {
                        // The slot holds this piece, but not these bytes, and MonoTorrent counts the piece as verified:
                        // it lost an earlier slot while it was downloading, and its hash was taken from the arriving
                        // blocks. Forget it here. (A piece that is still downloading reads short without this.)
                        IncompleteReads++;
                        Note($"piece {missing} has bytes missing in its slot (it lost a slot while downloading); fetching it again");
                        BitfieldAccess.ClearPiece(manager, missing, owner.Log);
                    }
                    else if (missing >= 0)
                    {
                        // Evicted (or never written): the bitfield is cleared on the engine thread; the short read
                        // makes a hash check fail, or the stream wait for the piece again.
                        Refetches++;
                        if (!incomplete && MarkedPresent(missing))
                        {
                            // No slot, yet marked present: the piece lost its slot after its last block was stored
                            // and before its hash result reached the engine's loop, so the eviction's clear ran first
                            // and the result then marked it present. Nothing else would ever clear it: the stream
                            // would fail on it at every attempt and the requester would never ask for it again.
                            OrphanReads++;
                            Note($"piece {missing} is marked present but is not stored (it lost its slot before it was verified); fetching it again");
                            BitfieldAccess.ClearPiece(manager, missing, owner.Log);
                        }
                    }
                    return total;
                }
            }

            /// Rare cache events that reset a piece: logged, and kept in the playback timeline for stall diagnosis.
            private void Note(string message)
            {
                owner.Log(message);
                Ru7100.Core.Playback.PlaybackTimeline.Shared.Add("watch", "cache: " + message);
            }

            private bool MarkedPresent(int piece)
            {
                try { return manager.Bitfield[piece]; }
                catch (Exception) { return true; }
            }

            /// Diagnostics: the whole piece, only when every byte of it was written to its slot. No side effects.
            internal bool TryReadComplete(int piece, Memory<byte> buffer)
            {
                lock (gate)
                {
                    Took("TryReadComplete");
                        return pieceLength != 0 && ReadLocked((long)piece * pieceLength, buffer, out _, out _) == buffer.Length;
                }
            }

            // Must hold gate. Copies bytes from global offset until the buffer is full or the first byte that is not
            // stored; then `missing` is that byte's piece and `incomplete` tells a slot with a hole from no slot at all.
            private int ReadLocked(long global, Memory<byte> buffer, out int missing, out bool incomplete)
            {
                missing = -1;
                incomplete = false;
                if (disposed || pieceSlot == null)
                    return 0;
                var total = 0;
                var remaining = buffer.Length;
                // Disk mode only: RAM mode copies straight from the piece buffers (no per-read allocation under the lock).
                var scratch = memory == null ? new byte[Math.Min(remaining, pieceLength)] : null;
                while (remaining > 0)
                {
                    var piece = (int)(global / pieceLength);
                    if (!pieceSlot.TryGetValue(piece, out var slot))
                    {
                        missing = piece;
                        return total;
                    }
                    var inPiece = (int)(global % pieceLength);
                    var chunk = Math.Min(remaining, pieceLength - inPiece);
                    var stored = Math.Min(chunk, WrittenFrom(slot, inPiece));
                    int read;
                    if (memory != null)
                    {
                        memory[slot].AsSpan(inPiece, stored).CopyTo(buffer.Span.Slice(total));
                        read = stored;
                    }
                    else
                    {
                        stream.Seek((long)slot * pieceLength + inPiece, SeekOrigin.Begin);
                        read = ReadFully(stream, scratch, stored);
                        scratch.AsSpan(0, read).CopyTo(buffer.Span.Slice(total));
                    }
                    total += read;
                    if (read < chunk)
                    {
                        missing = piece;
                        incomplete = true;
                        return total;
                    }
                    global += chunk;
                    remaining -= chunk;
                }
                return total;
            }

            public void Flush()
            {
                lock (gate)
                {
                    Took("Flush");
                        stream?.Flush();
                }
            }

            /// Forgets every stored piece (the torrent's bitfield is cleared so they are downloaded again) and frees the
            /// slot buffers or cache file, but stays registered: the next play of this torrent refills it. Used for a
            /// stopped torrent kept for a quick replay. Call only while the torrent is stopped (no writes in flight).
            public void Release()
            {
                lock (gate)
                {
                    Took("Release");
                    if (disposed || pieceSlot == null)
                        return;
                    foreach (var piece in pieceSlot.Keys.ToList())
                        BitfieldAccess.ClearPiece(manager, piece, owner.Log);
                    pieceSlot = null;
                    slotPiece = null;
                    written = null;
                    free = null;
                    memory = null;
                    pinned.Clear();
                    prefetched.Clear();
                    pieceLength = 0;
                    slotCount = 0;
                    lastWritten = -1;
                    Interlocked.Exchange(ref readPosition, -1);
                    try { stream?.Dispose(); } catch (Exception) { }
                    stream = null;
                    if (path != null)
                        try { File.Delete(path); } catch (Exception) { }
                }
            }

            public void Dispose()
            {
                lock (gate)
                {
                    Took("Dispose");
                    if (disposed)
                        return;
                    disposed = true;
                    memory = null;
                    try { stream?.Dispose(); } catch (Exception) { }
                    if (path != null)
                        try { File.Delete(path); } catch (Exception) { }
                }
            }

            // Must hold gate.
            private void EnsureGeometry()
            {
                if (pieceLength != 0)
                    return;
                var torrent = manager.Torrent ?? throw new InvalidOperationException("Torrent metadata is not available yet.");
                pieceLength = torrent.PieceLength;
                var pieces = (int)((torrent.Size + pieceLength - 1) / pieceLength);
                slotCount = (int)Math.Max(4, Math.Min(pieces, capacityBytes / pieceLength));
                slotPiece = Enumerable.Repeat(-1, slotCount).ToArray();
                written = new List<int>[slotCount];
                pieceSlot = new Dictionary<int, int>();
                free = new Stack<int>(Enumerable.Range(0, slotCount).Reverse());
                if (path == null)
                    memory = new byte[slotCount][];   // RAM: the TV's app partition is ~1 GB with ~100 MB free
                else
                {
                    System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path));
                    // Sparse: disk use grows with the slots written, never past the capacity.
                    stream = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 64 * 1024);
                    stream.SetLength((long)slotCount * pieceLength);
                }
                owner.Log($"{Path.GetFileName(Directory.TrimEnd(Path.DirectorySeparatorChar))} {(memory != null ? "memory" : "disk")} piece={pieceLength} slots={slotCount} capacity={(long)slotCount * pieceLength / (1024 * 1024)} MB (torrent {torrent.Size / (1024 * 1024)} MB)");
            }

            // Must hold gate.
            private int SlotFor(int piece)
            {
                if (pieceSlot.TryGetValue(piece, out var slot))
                    return slot;
                if (free.Count == 0)
                    Evict(Victim(piece));
                slot = free.Pop();
                slotPiece[slot] = piece;
                pieceSlot[piece] = slot;
                written[slot]?.Clear();   // the buffer still holds the last piece's bytes: none of them count
                return slot;
            }

            // Must hold gate. Records [start, end) of the slot as written for its current piece.
            private void MarkWritten(int slot, int start, int end)
            {
                var ranges = written[slot] ?? (written[slot] = new List<int>(4));
                var last = ranges.Count - 2;
                if (last >= 0 && start >= ranges[last] && start <= ranges[last + 1])
                {
                    // The usual case: the next block in order.
                    if (end > ranges[last + 1])
                        ranges[last + 1] = end;
                    return;
                }
                var at = 0;
                while (at < ranges.Count && ranges[at + 1] < start)
                    at += 2;
                while (at < ranges.Count && ranges[at] <= end)
                {
                    start = Math.Min(start, ranges[at]);
                    end = Math.Max(end, ranges[at + 1]);
                    ranges.RemoveRange(at, 2);
                }
                ranges.Insert(at, end);
                ranges.Insert(at, start);
            }

            // Must hold gate. Bytes written in a row from this offset of the slot (0 when it is not written).
            private int WrittenFrom(int slot, int from)
            {
                var ranges = written[slot];
                if (ranges == null)
                    return 0;
                for (var at = 0; at < ranges.Count; at += 2)
                    if (from >= ranges[at] && from < ranges[at + 1])
                        return ranges[at + 1] - from;
                return 0;
            }

            // Must hold gate.
            private int PlayheadPiece()
            {
                var position = ReadPosition;
                return position < 0 || pieceLength == 0 ? -1 : (int)(position / pieceLength);
            }

            /// The stored piece that matters least: furthest behind the rewind window, then furthest ahead of the
            /// buffer, then the furthest behind the playhead. Pinned pieces and the piece being written are kept.
            // Must hold gate.
            private int Victim(int incoming)
            {
                var head = PlayheadPiece();
                if (head < 0)
                    head = incoming;
                var behindPieces = BehindSlotsLocked();
                var aheadSlots = AheadSlotsLocked();
                var bits = manager?.Bitfield;
                var best = -1;
                long bestScore = long.MinValue;
                foreach (var piece in pieceSlot.Keys)
                {
                    // The pieces under the read cursor are never evicted: a reader may have passed the bitfield check
                    // already, and the bit is cleared only later on the engine's loop.
                    if (IsPinned(piece) || piece == lastWritten || piece == incoming || (piece >= head && piece <= head + 1))
                        continue;
                    long score;
                    if (piece < head - behindPieces)
                        score = 3_000_000L + (head - piece);       // watched long ago
                    else if (piece > head + aheadSlots)
                        score = 2_000_000L + (piece - head);       // beyond the buffer
                    else if (piece < head)
                        score = 1_000_000L + (head - piece);       // inside the rewind window
                    else if (bits != null && piece >= 0 && piece < bits.Length && !bits[piece])
                        // In-progress (unverified) piece inside the playhead buffer: evicting it causes a guaranteed
                        // SHA-1 hash failure once its remaining blocks arrive, so protect it ahead of verified pieces.
                        score = -1_000_000L + (piece - head);
                    else
                        score = piece - head;                      // verified in the buffer: furthest first
                    if (score > bestScore)
                    {
                        bestScore = score;
                        best = piece;
                    }
                }
                if (best < 0)
                {
                    // Even when every slot is protected, preserve the two pieces needed by the outstanding read.
                    // There are at least four slots. Sacrifice the last write before a pin, then the most distant pin.
                    best = pieceSlot.Keys.Where(p => p < head || p > head + 1)
                        .OrderBy(IsPinned).ThenByDescending(p => Math.Abs((long)p - head)).First();
                }
                return best;
            }

            // Must hold gate.
            private int ActivePinsLocked()
            {
                var pins = pinned.Count + (prefetchHold.IsCancellationRequested ? 0 : prefetched.Count);
                if (IsPinned(PlayheadPiece()))
                    pins--;   // the cursor already occupies the first slot of the request window
                return Math.Max(0, pins);
            }

            // Must hold gate.
            private int BehindSlotsLocked()
            {
                var remaining = Math.Max(0, slotCount - ActivePinsLocked() - 2);
                var maxBehind = Math.Min(slotCount * 3 / 8, Math.Max(0, remaining - Math.Max(3, remaining / 2)));
                return (int)Math.Min(maxBehind, BehindBytes / pieceLength);
            }

            // Must hold gate.
            private int AheadSlotsLocked()
            {
                return Math.Max(2, slotCount - BehindSlotsLocked() - ActivePinsLocked() - 2);
            }

            // Must hold gate.
            private void Evict(int piece)
            {
                var slot = pieceSlot[piece];
                // RAM slots keep their buffer for the next piece (no reallocation churn).
                pieceSlot.Remove(piece);
                slotPiece[slot] = -1;
                free.Push(slot);
                Evictions++;
                BitfieldAccess.ClearPiece(manager, piece, owner.Log);
            }

            private static byte[] AsArray(ReadOnlyMemory<byte> buffer, out int start, out int length)
            {
                if (MemoryMarshal.TryGetArray(buffer, out var segment))
                {
                    start = segment.Offset;
                    length = segment.Count;
                    return segment.Array;
                }
                start = 0;
                length = buffer.Length;
                return buffer.ToArray();
            }

            private static int ReadFully(Stream stream, byte[] buffer, int count)
            {
                var total = 0;
                while (total < count)
                {
                    var read = stream.Read(buffer, total, count - total);
                    if (read == 0)
                        break;
                    total += read;
                }
                return total;
            }
        }

        // ---------------- MonoTorrent internals ----------------

        /// MonoTorrent 3.0.2 has no public way to "forget" a verified piece. Its torrent-wide and per-file bitfields
        /// are reachable by reflection and must change on the engine's main loop (a SynchronizationContext).
        internal static class BitfieldAccess
        {
            private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            private static readonly PropertyInfo TorrentBits = typeof(TorrentManager).GetProperty("MutableBitField", Any);
            private static readonly FieldInfo MainLoop = typeof(ClientEngine).GetField("MainLoop", Any);
            private static readonly Type FileInfoType = typeof(TorrentManager).Assembly.GetType("MonoTorrent.Client.TorrentFileInfo");
            private static readonly PropertyInfo FileBits = FileInfoType?.GetProperty("BitField", Any);

            public static bool Available => TorrentBits != null && MainLoop != null && FileBits != null;

            public static void ClearPiece(TorrentManager manager, int piece, Action<string> log)
            {
                if (!Available)
                {
                    log?.Invoke("bitfield internals missing; evicted piece " + piece + " stays marked as present");
                    return;
                }
                void Clear(object _)
                {
                    var probe = LoopProbe.Main.Enter("cache clears evicted piece bits");
                    try
                    {
                        if (TorrentBits.GetValue(manager) is BitField bits && piece < bits.Length)
                            bits.Set(piece, false);
                        foreach (var file in manager.Files)
                        {
                            if (piece < file.StartPieceIndex || piece > file.EndPieceIndex || !FileInfoType.IsInstanceOfType(file))
                                continue;
                            if (FileBits.GetValue(file) is BitField fileBits)
                            {
                                var index = piece - file.StartPieceIndex;
                                if (index >= 0 && index < fileBits.Length)
                                    fileBits.Set(index, false);
                            }
                        }
                    }
                    catch (Exception error) { log?.Invoke("clear piece " + piece + ": " + error.Message); }
                    finally { LoopProbe.Main.Leave(probe); }
                }
                if (MainLoop.GetValue(null) is SynchronizationContext loop)
                    loop.Post(Clear, null);
                else
                    Clear(null);
            }
        }
    }
}
