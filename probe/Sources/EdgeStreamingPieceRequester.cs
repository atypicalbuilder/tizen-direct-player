// Based on MonoTorrent 3.0.2 StreamingPieceRequester.cs (MIT License)
// Copyright (C) 2021 Alan McGovern
//
// Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated
// documentation files (the "Software"), to deal in the Software without restriction, including without limitation the
// rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit
// persons to whom the Software is furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all copies or substantial portions of the
// Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE
// WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR
// COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR
// OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MonoTorrent;
using MonoTorrent.Client;
using MonoTorrent.PiecePicking;

namespace Ru7100Probe
{
    /// MonoTorrent's streaming requester plus "edge" ranges fetched at high priority alongside the playhead.
    ///
    /// The stock requester has a single priority index (the stream's read position), so the file's tail (MKV cues, MP4
    /// moov) is only requested when the player seeks there; AVPlay does that during prepare and then waits on the swarm,
    /// and moving the index there also cancels the head's requests. Here the tail range is requested right after the
    /// head's first pieces, last piece first, without moving the read position, and it survives seeks (never cancelled).
    /// A range stops costing anything once all its pieces are present. Request bookkeeping stays in one shared picker,
    /// so validation of received blocks is unchanged.
    internal sealed partial class EdgeStreamingPieceRequester : IStreamingPieceRequester
    {
        private struct Range
        {
            public int Start;
            public int End;
        }

        private bool refreshAfterSeeking;
        private IMessageEnqueuer enqueuer;
        private IPieceRequesterData torrentData;
        private ReadOnlyBitField[] ignoringBitfields;
        private IPiecePicker lowPriorityPicker;
        private IPiecePicker highPriorityPicker;
        private BitField temp;
        private PieceSegment[] pickBuffer = new PieceSegment[16];
        private ReadOnlyBitField[] otherAvailableCache = Array.Empty<ReadOnlyBitField>();
        private PieceSegment[] cancellationsCache = Array.Empty<PieceSegment>();
        private volatile Range[] edges = Array.Empty<Range>();

        public bool InEndgameMode => false;

        /// Piece index of the data the player is consuming.
        public int HighPriorityPieceIndex { get; private set; }

        /// Pieces kept buffered ahead of the playhead (MonoTorrent's default).
        internal int HighPriorityCount { get; set; } = 15;

        private int LowPriorityCount => HighPriorityCount * 2;

        /// How many pieces from the playhead on the torrent's storage can hold, when it is bounded (the rolling cache).
        /// Requests then stay inside that window (and the edges): the playhead windows shrink to it when it is smaller
        /// (large pieces), and nothing is fetched beyond it. The stock requester lets a peer with nothing to do in the
        /// playhead window fetch any piece of the torrent, which suits whole-file storage; in a bounded cache those
        /// pieces push out the ones about to be played and the download never reaches "buffer full". Null or zero:
        /// the whole torrent.
        public Func<int> StorageAhead { get; set; }

        /// Never fewer than two pieces: MonoTorrent's stream hands out the end of a piece only once the next piece is
        /// verified (a read that ends on, or crosses, the boundary waits for both), so a window of the playhead's piece
        /// alone would wait forever for a piece it never asks for.
        private int StorageLimit
        {
            get
            {
                var limit = StorageAhead?.Invoke() ?? 0;
                return limit > 0 ? Math.Max(2, limit) : 0;
            }
        }

        /// The high and low priority windows, no larger than the storage ahead of the playhead.
        private int HighWindow { get { var limit = StorageLimit; return limit > 0 ? Math.Min(HighPriorityCount, limit) : HighPriorityCount; } }
        private int LowWindow { get { var limit = StorageLimit; return limit > 0 ? Math.Min(LowPriorityCount, limit) : LowPriorityCount; } }

        /// Blocks to ask a picker for in one call. MonoTorrent's picker, given room for more than one piece, takes a run
        /// of consecutive pieces that may continue past the end of the range it was given; with bounded storage one
        /// piece per call keeps every request inside the range (the callers loop until the pipeline is full). The same for
        /// a prefetch, which must fetch its edges and nothing else.
        private int PickRoom(int room, int piece) => StorageLimit > 0 || EdgesOnly ? Math.Min(room, torrentData.SegmentsPerPiece(piece)) : room;

        /// Fill each peer's whole request pipeline (MonoTorrent sizes MaxPendingRequests by the peer's speed) for the
        /// playhead window and the edges. Upstream allows 2-4 outstanding 16 KiB blocks per peer there, which caps a peer
        /// at ~64 KiB per round trip: a 4 MiB first piece then takes seconds even from fast peers. Off = upstream.
        public bool FullPipeline { get; set; } = true;

        /// Ask several peers for the same block only when the player waits for it or it is stuck (see HedgePiece). Upstream
        /// does it for the first two pieces all the time: on a swarm little faster than the film that spent about a fifth
        /// of the download on copies, and the buffer never grew. Off = upstream.
        public bool LimitDuplicates { get; set; } = true;

        /// The next missing piece is asked of several peers once none of its blocks arrived for this long: a peer holds
        /// the rest and sends nothing (MonoTorrent drops such a peer only after 40 s). By then only the stuck blocks are
        /// left to copy.
        public TimeSpan HedgeAfter { get; set; } = TimeSpan.FromSeconds(2);
        /// The same once the reader has reached that piece. Not at once: while its blocks still arrive, copies of them only
        /// delay the rest of a large piece.
        public TimeSpan HedgeAfterWhenReached { get; set; } = TimeSpan.FromMilliseconds(400);
        /// For this long after a seek (and an open, which seeks) nothing is buffered and every copy may save the start:
        /// upstream's rule applies.
        public TimeSpan SettleAfter { get; set; } = TimeSpan.FromSeconds(10);
        private long soughtAt = long.MinValue / 2;
        /// Milliseconds, for the rules above (tests replace it).
        internal Func<long> Clock { get; set; } = () => TimestampToMilliseconds(System.Diagnostics.Stopwatch.GetTimestamp(), System.Diagnostics.Stopwatch.Frequency);

        /// Ticks to milliseconds without overflow: timestamp * 1000 wraps negative after ~106 days of uptime on a
        /// nanosecond clock (Linux, so Tizen), which would freeze the hedge and bench timers.
        internal static long TimestampToMilliseconds(long timestamp, long frequency) =>
            timestamp / frequency * 1000 + timestamp % frequency * 1000 / frequency;

        /// With duplicates limited, a peer that holds blocks and sends nothing for this long while others deliver gives
        /// them back to the others and sits out for BenchFor (or until it delivers), instead of every block near the
        /// playhead being asked for twice just in case.
        public TimeSpan StuckAfter { get; set; } = TimeSpan.FromSeconds(3);
        public TimeSpan BenchFor { get; set; } = TimeSpan.FromSeconds(10);
        /// When each peer last delivered a block (or was asked for its first), until when stuck ones sit out, and when any
        /// peer last delivered: after a pause (buffer full, network gone) everyone starts over. Engine loop only.
        private readonly Dictionary<IRequester, long> delivered = new Dictionary<IRequester, long>();
        private readonly Dictionary<IRequester, long> benched = new Dictionary<IRequester, long>();
        private long lastDelivery = long.MinValue / 2;
        private long resumedAt = long.MinValue / 2;

        private void Delivered(IRequester peer)
        {
            var now = Clock();
            if (now - lastDelivery >= StuckAfter.TotalMilliseconds)
                resumedAt = now;
            lastDelivery = now;
            delivered[peer] = now;
            benched.Remove(peer);
        }

        private bool IsBenched(IRequester peer) => benched.Count > 0 && benched.TryGetValue(peer, out var until) && Clock() < until;

        /// The playing cache is full: ask for nothing new except the playhead's piece and the next, and the edges. Set
        /// from any thread (the cache monitor); read on the engine loop.
        public volatile bool Paused;

        /// Diagnostics sink ("torrent: ..." on the TV); null in tests.
        public Action<string> Log { get; set; }
        private int stalledPiece = -1;
        private long stalledSince, stalledReported;

        /// Every engine tick: once the next missing piece has waited 10 s, and every 10 s after, logs who could send it
        /// and what the rules above are doing about it, so a starved playhead can be told apart from a slow swarm.
        private void ReportStalledPiece(ReadOnlySpan<(IRequester Peer, ReadOnlyBitField Available)> peers)
        {
            if (Log == null || torrentData == null)
                return;
            var piece = FirstMissing(HighPriorityPieceIndex, HighPriorityPieceIndex + 1);
            var now = Clock();
            if (piece != stalledPiece)
            {
                stalledPiece = piece;
                stalledSince = stalledReported = now;
                return;
            }
            if (piece < 0 || now - stalledSince < 10_000 || now - stalledReported < 10_000)
                return;
            stalledReported = now;
            int have = 0, haveChoking = 0, requesting = 0, requestingChoking = 0, benchedNow = 0, cantCancel = 0;
            for (int i = 0; i < peers.Length; i++)
            {
                var peer = peers[i].Peer;
                var hasIt = piece < peers[i].Available.Length && peers[i].Available[piece];
                if (hasIt) { have++; if (peer.IsChoking) haveChoking++; }
                if (peer.AmRequestingPiecesCount > 0) { requesting++; if (peer.IsChoking) requestingChoking++; if (!peer.CanCancelRequests) cantCancel++; }
                if (IsBenched(peer)) benchedNow++;
            }
            Log($"piece stall: piece {piece} missing {(now - stalledSince) / 1000} s (playhead piece {HighPriorityPieceIndex}, hedge {hedgePiece}); "
                + $"peers {peers.Length}, have it {have} ({haveChoking} choking us), with requests {requesting} ({requestingChoking} choking, {cantCancel} can't cancel), "
                + $"benched {benchedNow}, last block {(now - lastDelivery) / 1000.0:0.0} s ago; rescues {rescues}; " + DescribeBlocks(piece, peers));
        }

        /// Every engine tick: takes back what stuck peers hold of the playhead window.
        private void BenchStuckPeers(ReadOnlySpan<(IRequester Peer, ReadOnlyBitField Available)> peers)
        {
            if (!LimitDuplicates)
                return;
            var now = Clock();
            if (delivered.Count > peers.Length * 2 + 8)
            {
                delivered.Clear();   // peers come and go: forget them all now and then
                benched.Clear();
            }
            if (now - lastDelivery > 1000)
                return;   // nobody delivers: not this peer's fault
            for (int i = 0; i < peers.Length; i++)
            {
                var peer = peers[i].Peer;
                if (peer.IsChoking || peer.AmRequestingPiecesCount == 0 || !peer.CanCancelRequests || !delivered.TryGetValue(peer, out var at))
                    continue;
                if (now - Math.Max(at, resumedAt) < StuckAfter.TotalMilliseconds)
                    continue;
                benched[peer] = now + (long)BenchFor.TotalMilliseconds;
                delivered[peer] = now;
                CancelRequests(peer, HighPriorityPieceIndex, Math.Min(torrentData.PieceCount - 1, HighPriorityPieceIndex + HighWindow - 1));
            }
        }

        /// The media server reads this much at a time, and the stream answers a read only when every piece it touches,
        /// and the piece after it, is here: a missing piece this close to the read position holds the player up now.
        private const int ReadSize = 64 * 1024;

        /// Torrent offset the stream reads next.
        private long playhead;
        /// The next missing piece and when its last block arrived (or it became the next one).
        private int awaited = -1;
        private long awaitedSince;
        /// The piece duplicates are allowed for in the current call, or -1.
        private int hedgePiece = -1;

        private int Duplicates(int piece, int upstream) =>
            !LimitDuplicates || piece == hedgePiece || Clock() - soughtAt < SettleAfter.TotalMilliseconds ? upstream : 1;

        /// The first missing piece from the playhead on, when a start or a seek waits for it or it is stuck, else -1.
        private int HedgePiece()
        {
            var missing = FirstMissing(HighPriorityPieceIndex, HighPriorityPieceIndex + HighWindow - 1);
            if (missing != awaited)
            {
                awaited = missing;
                awaitedSince = Clock();
            }
            if (missing < 0 || missing == HighPriorityPieceIndex)
                return missing;
            var reached = (long)missing * torrentData.PieceLength - playhead <= ReadSize;
            return Clock() - awaitedSince >= (reached ? HedgeAfterWhenReached : HedgeAfter).TotalMilliseconds ? missing : -1;
        }

        /// The first piece of [start, end] that is neither here nor being hashed, or -1.
        private int FirstMissing(int start, int end)
        {
            end = Math.Min(end, torrentData.PieceCount - 1);
            for (var piece = Math.Max(0, start); piece <= end; piece++)
            {
                var ignored = false;
                for (int i = 0; i < ignoringBitfields.Length && !ignored; i++)
                    ignored = ignoringBitfields[i][piece];
                if (!ignored)
                    return piece;
            }
            return -1;
        }

        private int Pipeline(IRequester peer, int upstream) => FullPipeline ? Math.Max(upstream, peer.MaxPendingRequests) : upstream;

        /// Requests [start, end] (torrent piece indices, inclusive) at high priority until present. Replaces earlier edges.
        /// Thread-safe: the main loop reads a snapshot.
        public void SetEdges(params (int Start, int End)[] ranges) =>
            edges = (ranges ?? Array.Empty<(int, int)>()).Where(r => r.Start >= 0 && r.End >= r.Start)
                .Select(r => new Range { Start = r.Start, End = r.End }).ToArray();

        public void ClearEdges() => edges = Array.Empty<Range>();

        /// Adds ranges to the current edges (next-episode prefetch beside the playing file).
        public void AddEdges(params (int Start, int End)[] ranges)
        {
            lock (edgeGate)
                edges = edges.Concat((ranges ?? Array.Empty<(int, int)>()).Where(r => r.Start >= 0 && r.End >= r.Start)
                    .Select(r => new Range { Start = r.Start, End = r.End })).ToArray();
        }

        /// Removes ranges added with AddEdges (exact matches).
        public void RemoveEdges(params (int Start, int End)[] ranges)
        {
            lock (edgeGate)
                edges = edges.Where(e => !(ranges ?? Array.Empty<(int, int)>()).Any(r => r.Start == e.Start && r.End == e.End)).ToArray();
        }

        private readonly object edgeGate = new object();

        /// Called with the torrent offset the stream reads next, after every read and seek (the rolling cache keeps the
        /// pieces under it; its own once-a-second look at the stream is too late when it holds only a few pieces).
        public Action<long> PlayheadMoved { get; set; }

        /// Request only the edge ranges (a prefetched torrent with no stream): no playhead window, no background pieces,
        /// so a prefetch costs the head and tail it asked for and little more RAM. Cleared when a stream opens.
        public bool EdgesOnly { get; set; }

        public void Initialise(IPieceRequesterData torrentData, IMessageEnqueuer enqueuer, ReadOnlySpan<ReadOnlyBitField> ignoringBitfields)
        {
            this.torrentData = torrentData;
            this.enqueuer = enqueuer == null ? null : new TrackingEnqueuer(enqueuer, this);
            this.ignoringBitfields = ignoringBitfields.ToArray();
            temp = new BitField(torrentData.PieceCount);

            var standardPicker = new StandardPicker();
            highPriorityPicker = IgnoringPicker.Wrap(new PriorityPicker(standardPicker), this.ignoringBitfields);
            IPiecePicker low = new RandomisedPicker(standardPicker);
            low = new RarestFirstPicker(low);
            low = new PriorityPicker(low);
            lowPriorityPicker = IgnoringPicker.Wrap(low, this.ignoringBitfields);
            lowPriorityPicker.Initialise(torrentData);
            highPriorityPicker.Initialise(torrentData);
        }

        public void AddRequests(ReadOnlySpan<(IRequester Peer, ReadOnlyBitField Available)> peers)
        {
            if (torrentData == null || enqueuer == null)
                return;
            var probe = LoopProbe.Main.Enter("requester tick");
            try
            {
                BenchStuckPeers(peers);
                PruneTracking();
                RescueOverdueBlocks(peers);
                ReportStalledPiece(peers);
            }
            finally { LoopProbe.Main.Leave(probe); }
            if (!refreshAfterSeeking)
            {
                AskIdlePeers(peers);
                return;
            }
            refreshAfterSeeking = false;
            var allPeers = peers.ToArray().OrderBy(t => -t.Peer.DownloadSpeed).ToArray();

            var start = HighPriorityPieceIndex;
            var highWindow = HighWindow;
            var end = Math.Min(torrentData.PieceCount - 1, start + highWindow - 1);
            var bitfield = GenerateAlreadyHaves();
            if (bitfield.FirstFalse(start, end) != -1)
            {
                // Cancel what lies outside the new playhead window, except the edges.
                foreach (var peer in allPeers.Where(p => p.Peer.CanCancelRequests))
                {
                    if (HighPriorityPieceIndex > 0)
                        CancelOutsideEdges(peer.Peer, 0, HighPriorityPieceIndex - 1);
                    if (HighPriorityPieceIndex + highWindow < bitfield.Length)
                        CancelOutsideEdges(peer.Peer, HighPriorityPieceIndex + highWindow, bitfield.Length - 1);
                }
            }

            if (otherAvailableCache.Length < peers.Length)
                otherAvailableCache = new ReadOnlyBitField[peers.Length];
            var otherAvailable = otherAvailableCache.AsSpan(0, peers.Length);
            for (int i = 0; i < otherAvailable.Length; i++)
                otherAvailable[i] = peers[i].Available;
            hedgePiece = HighPriorityPieceIndex;   // a seek: everyone helps with where the player lands

            var fastestPeers = allPeers.Where(t => t.Peer.DownloadSpeed > 50 * 1024).ToArray();
            if (fastestPeers.Length == 0)
                fastestPeers = allPeers;
            var urgentEnd = Math.Min(HighPriorityPieceIndex + 1, bitfield.Length - 1);
            foreach (var supportsFastPeer in new[] { true, false })
                for (int i = 0; i < 4; i++)
                    foreach (var peer in fastestPeers.Where(p => p.Peer.SupportsFastPeer == supportsFastPeer))
                        AddRequests(peer.Peer, peer.Available, otherAvailable, HighPriorityPieceIndex,
                            urgentEnd, 4, (i + 1) * 2);

            foreach (var peer in allPeers)
                AddRequests(peer.Peer, peer.Available, otherAvailable);
        }

        /// Every engine tick. MonoTorrent asks a peer for more only when that peer sends something, and the playhead
        /// moving on sends nothing: once a bounded window (StorageAhead) or a prefetch's edges are complete, every peer
        /// has nothing outstanding, and nobody asked them again when the stream read on (with a few large pieces,
        /// playback stood still for ~50 s beside a dozen unchoked peers). Stock storage keeps peers busy in the background.
        private void AskIdlePeers(ReadOnlySpan<(IRequester Peer, ReadOnlyBitField Available)> peers)
        {
            var storageAhead = StorageLimit;
            if (!EdgesOnly && (storageAhead <= 0 || FirstMissing(HighPriorityPieceIndex, HighPriorityPieceIndex + storageAhead - 1) < 0 && !EdgesMissing()))
                return;
            if (EdgesOnly && !EdgesMissing())
                return;
            var cached = false;
            for (int i = 0; i < peers.Length; i++)
            {
                var peer = peers[i].Peer;
                if (peer.IsChoking || peer.AmRequestingPiecesCount > 1)
                    continue;
                if (!cached)
                {
                    cached = true;
                    if (otherAvailableCache.Length < peers.Length)
                        otherAvailableCache = new ReadOnlyBitField[peers.Length];
                    for (int j = 0; j < peers.Length; j++)
                        otherAvailableCache[j] = peers[j].Available;
                }
                AddRequests(peer, peers[i].Available, otherAvailableCache.AsSpan(0, peers.Length));
            }
        }

        private bool EdgesMissing()
        {
            foreach (var range in edges)
                if (FirstMissing(range.Start, range.End) >= 0)
                    return true;
            return false;
        }

        public void AddRequests(IRequester peer, ReadOnlyBitField available, ReadOnlySpan<ReadOnlyBitField> allPeers)
        {
            if (torrentData == null)
                return;
            var pieceCount = torrentData.PieceCount;
            if (EdgesOnly)
            {
                AddEdgeRequests(peer, available, allPeers);
                return;
            }
            if (IsBenched(peer))
                return;
            if (LimitDuplicates && peer.AmRequestingPiecesCount == 0)
                delivered[peer] = Clock();
            hedgePiece = LimitDuplicates ? HedgePiece() : -1;
            if (Paused)
            {
                // Buffer full: only what the read waits for (a hole at the cursor never waits for a resume), and edges.
                var waitPipeline = FullPipeline ? Math.Max(4, peer.MaxPendingRequests / 2) : 4;
                for (int i = HighPriorityPieceIndex; i < pieceCount && i <= HighPriorityPieceIndex + 1; i++)
                    if (FirstMissing(i, i) == i)
                        AddRequests(peer, available, allPeers, i, i, Duplicates(i, 2), waitPipeline);
                AddEdgeRequests(peer, available, allPeers);
                return;
            }
            // The playhead's piece and the next one (a read that reaches a piece's end waits for both) come before the
            // edges; the piece the player waits for (or the next one, when it is stuck) is requested from several peers.
            var pipeline = FullPipeline ? Math.Max(4, peer.MaxPendingRequests / 2) : 4;
            for (int i = HighPriorityPieceIndex; i < pieceCount && i <= HighPriorityPieceIndex + 1; i++)
                AddRequests(peer, available, allPeers, i, i, Duplicates(i, 2), pipeline);
            if (hedgePiece > HighPriorityPieceIndex)
                AddRequests(peer, available, allPeers, hedgePiece, hedgePiece, 2, pipeline);

            AddEdgeRequests(peer, available, allPeers);

            var lowPriorityEnd = Math.Min(pieceCount - 1, HighPriorityPieceIndex + LowWindow - 1);
            AddRequests(peer, available, allPeers, HighPriorityPieceIndex, lowPriorityEnd, 1, Pipeline(peer, 3));
            var storageAhead = StorageLimit;
            if (storageAhead <= 0)
                AddRequests(peer, available, allPeers, 0, pieceCount - 1, 1, 2);
            else if (storageAhead > LowPriorityCount)
                AddRequests(peer, available, allPeers, HighPriorityPieceIndex, Math.Min(pieceCount - 1, HighPriorityPieceIndex + storageAhead - 1), 1, 2);
        }

        /// Edge pieces, last piece of each range first, at most 4 outstanding requests per peer for them.
        private void AddEdgeRequests(IRequester peer, ReadOnlyBitField available, ReadOnlySpan<ReadOnlyBitField> allPeers)
        {
            var snapshot = edges;
            if (snapshot.Length == 0 || peer.IsChoking && !(peer.SupportsFastPeer && peer.IsAllowedFastPieces.Count > 0))
                return;
            var haves = GenerateAlreadyHaves();
            // Edges share the pipeline with the playhead: at most half of it (upstream-sized 4 without FullPipeline).
            var maxRequests = FullPipeline ? Math.Max(4, peer.MaxPendingRequests / 2 + peer.AmRequestingPiecesCount) : 4;
            foreach (var range in snapshot)
            {
                var end = Math.Min(range.End, torrentData.PieceCount - 1);
                if (range.Start > end || haves.FirstFalse(range.Start, end) == -1)
                    continue;
                for (var piece = end; piece >= range.Start; piece--)
                {
                    if (haves[piece] || !available[piece])
                        continue;
                    while (peer.CanRequestMorePieces && peer.AmRequestingPiecesCount < Math.Min(maxRequests, peer.MaxPendingRequests))
                    {
                        if (!peer.IsChoking && highPriorityPicker.ContinueAnyExistingRequest(peer, available, piece, piece, 2, out var existing))
                        {
                            enqueuer.EnqueueRequest(peer, existing);
                            continue;
                        }
                        var filtered = new BitField(haves).Not().And(available);
                        var room = PickRoom(Math.Min(maxRequests, peer.MaxPendingRequests) - peer.AmRequestingPiecesCount, piece);
                        if (room <= 0)
                            break;
                        if (pickBuffer.Length < room)
                            pickBuffer = new PieceSegment[room];
                        var buffer = pickBuffer.AsSpan(0, room);
                        var requested = highPriorityPicker.PickPiece(peer, filtered, allPeers, piece, piece, buffer);
                        if (requested <= 0)
                            break;
                        enqueuer.EnqueueRequests(peer, buffer.Slice(0, requested));
                    }
                    if (!peer.CanRequestMorePieces || peer.AmRequestingPiecesCount >= Math.Min(maxRequests, peer.MaxPendingRequests))
                        return;
                }
            }
        }

        private void AddRequests(IRequester peer, ReadOnlyBitField available, ReadOnlySpan<ReadOnlyBitField> allPeers, int startPieceIndex, int endPieceIndex, int maxDuplicates, int preferredMaxRequests)
        {
            if (!peer.CanRequestMorePieces || torrentData == null || enqueuer == null)
                return;
            int maxTotalRequests = Math.Min(preferredMaxRequests, peer.MaxPendingRequests);
            if (!peer.IsChoking)
            {
                while (peer.CanRequestMorePieces && peer.AmRequestingPiecesCount < maxTotalRequests)
                {
                    if (lowPriorityPicker.ContinueAnyExistingRequest(peer, available, startPieceIndex, endPieceIndex, maxDuplicates, out PieceSegment request))
                        enqueuer.EnqueueRequest(peer, request);
                    else
                        break;
                }
            }
            if (peer.SupportsFastPeer && peer.IsChoking)
            {
                while (peer.CanRequestMorePieces && peer.AmRequestingPiecesCount < maxTotalRequests)
                {
                    if (lowPriorityPicker.ContinueExistingRequest(peer, startPieceIndex, endPieceIndex, out PieceSegment segment))
                        enqueuer.EnqueueRequest(peer, segment);
                    else
                        break;
                }
            }
            if (!peer.IsChoking || (peer.SupportsFastPeer && peer.IsAllowedFastPieces.Count > 0))
            {
                BitField filtered = null;
                while (peer.CanRequestMorePieces && peer.AmRequestingPiecesCount < maxTotalRequests)
                {
                    if (filtered == null)
                        filtered = GenerateAlreadyHaves().Not().And(available);
                    var room = PickRoom(maxTotalRequests - peer.AmRequestingPiecesCount, startPieceIndex);
                    if (pickBuffer.Length < room)
                        pickBuffer = new PieceSegment[room];
                    var buffer = pickBuffer.AsSpan(0, room);
                    int requested = PriorityPick(peer, filtered, allPeers, startPieceIndex, endPieceIndex, buffer);
                    if (requested > 0)
                        enqueuer.EnqueueRequests(peer, buffer.Slice(0, requested));
                    else
                        break;
                }
            }
        }

        private BitField GenerateAlreadyHaves()
        {
            temp.From(ignoringBitfields[0]);
            for (int i = 1; i < ignoringBitfields.Length; i++)
                temp.Or(ignoringBitfields[i]);
            return temp;
        }

        private int PriorityPick(IRequester peer, ReadOnlyBitField available, ReadOnlySpan<ReadOnlyBitField> otherPeers, int startIndex, int endIndex, Span<PieceSegment> requests)
        {
            int requestCount;
            if (HighPriorityPieceIndex >= startIndex && HighPriorityPieceIndex <= endIndex)
            {
                var start = HighPriorityPieceIndex;
                var end = Math.Min(endIndex, HighPriorityPieceIndex + HighWindow - 1);
                for (int prioritised = start; prioritised <= start + 1 && prioritised <= end; prioritised++)
                {
                    if (available[prioritised])
                    {
                        if ((requestCount = highPriorityPicker.PickPiece(peer, available, otherPeers, prioritised, prioritised, requests)) > 0)
                            return requestCount;
                        if (highPriorityPicker.ContinueAnyExistingRequest(peer, available, prioritised, prioritised, Duplicates(prioritised, 3), out requests[0]))
                            return 1;
                    }
                }
                if ((requestCount = highPriorityPicker.PickPiece(peer, available, otherPeers, start, end, requests)) > 0)
                    return requestCount;
            }
            var lowPriorityEndIndex = Math.Min(StorageLimit > 0 ? HighPriorityPieceIndex + LowWindow - 1 : HighPriorityPieceIndex + LowPriorityCount, endIndex);
            if ((requestCount = lowPriorityPicker.PickPiece(peer, available, otherPeers, HighPriorityPieceIndex, lowPriorityEndIndex, requests)) > 0)
                return requestCount;
            if (peer.AmRequestingPiecesCount < 2)
                return lowPriorityPicker.PickPiece(peer, available, otherPeers, startIndex, endIndex, requests);
            return 0;
        }

        public void SeekToPosition(ITorrentManagerFile file, long position)
        {
            var oldIndex = HighPriorityPieceIndex;
            soughtAt = Clock();
            ReadToPosition(file, position);
            refreshAfterSeeking |= oldIndex != HighPriorityPieceIndex;
        }

        public void ReadToPosition(ITorrentManagerFile file, long position)
        {
            playhead = file.OffsetInTorrent + Math.Min(position, file.Length);
            if (torrentData != null)
                HighPriorityPieceIndex = position >= file.Length
                    ? file.EndPieceIndex
                    : torrentData.ByteOffsetToPieceIndex(position + file.OffsetInTorrent);
            try { PlayheadMoved?.Invoke(file.OffsetInTorrent + Math.Min(position, file.Length)); }
            catch (Exception) { }
        }

        public bool ValidatePiece(IRequester peer, PieceSegment blockInfo, out bool pieceComplete, HashSet<IRequester> peersInvolved)
        {
            var probe = LoopProbe.Main.Enter("requester ValidatePiece");
            bool valid;
            try { valid = highPriorityPicker.ValidatePiece(peer, blockInfo, out pieceComplete, peersInvolved); }
            finally { LoopProbe.Main.Leave(probe); }
            if (valid)
                TrackReceived(blockInfo);
            if (valid && LimitDuplicates)
                Delivered(peer);
            if (valid && blockInfo.PieceIndex == awaited)
                awaitedSince = Clock();
            return valid;
        }

        public bool IsInteresting(IRequester peer, ReadOnlyBitField bitfield)
            => highPriorityPicker.IsInteresting(peer, bitfield);

        /// Cancels [startIndex, endIndex] minus the edge ranges.
        private void CancelOutsideEdges(IRequester peer, int startIndex, int endIndex)
        {
            var from = startIndex;
            foreach (var range in edges.OrderBy(r => r.Start))
            {
                if (range.End < from || range.Start > endIndex)
                    continue;
                if (range.Start > from)
                    CancelRequests(peer, from, range.Start - 1);
                from = range.End + 1;
            }
            if (from <= endIndex)
                CancelRequests(peer, from, endIndex);
        }

        public void CancelRequests(IRequester peer, int startIndex, int endIndex)
        {
            if (highPriorityPicker == null || enqueuer == null)
                return;
            if (cancellationsCache.Length < peer.AmRequestingPiecesCount)
                cancellationsCache = new PieceSegment[peer.AmRequestingPiecesCount];
            var cancellations = cancellationsCache.AsSpan(0, peer.AmRequestingPiecesCount);
            var cancelled = highPriorityPicker.CancelRequests(peer, startIndex, endIndex, cancellations);
            enqueuer.EnqueueCancellations(peer, cancellations.Slice(0, cancelled));
        }

        public void RequestRejected(IRequester peer, PieceSegment blockInfo)
        {
            TrackCancel(peer, blockInfo);
            highPriorityPicker.RequestRejected(peer, blockInfo);
        }

        public int CurrentRequestCount()
            => highPriorityPicker.CurrentRequestCount();

        /// The requester behind a manager's StreamProvider (a private property in MonoTorrent 3.0.2), or null.
        public static EdgeStreamingPieceRequester Of(TorrentManager manager)
        {
            try
            {
                var provider = manager?.StreamProvider;
                var property = provider?.GetType().GetProperty("PieceRequester", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                return property?.GetValue(provider) as EdgeStreamingPieceRequester;
            }
            catch (Exception) { return null; }
        }
    }
}
