using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using MonoTorrent;
using MonoTorrent.PiecePicking;

namespace Ru7100Probe
{
    /// The piece that holds up the player's read (the playhead's piece or the next one) can stall on a single 16 KiB
    /// block: a peer keeps the request and never sends it while it delivers other blocks (MonoTorrent drops a peer only
    /// after 40 s without any block), or it chokes us keeping fast-peer requests, or cannot cancel. Benching misses those
    /// peers, and hedging needs a peer with room in our pipeline cap, which the fast peers busy with later pieces lack.
    /// So every request for that piece is tracked per block, and once none of its blocks has arrived for RescueAfter the
    /// overdue blocks are also asked of up to RescuePeers healthy peers, past our pipeline cap (MonoTorrent's own
    /// per-peer limit still applies), at most MaxRescueCopies requests per block. A "piece stall" line names what is
    /// missing and who holds it.
    internal sealed partial class EdgeStreamingPieceRequester
    {
        /// Rescue the blocking piece's overdue blocks (off = the rules above only).
        public bool RescueStuckBlocks { get; set; } = true;
        public TimeSpan RescueAfter { get; set; } = TimeSpan.FromSeconds(3);
        public TimeSpan RescueEvery { get; set; } = TimeSpan.FromSeconds(2);
        public int RescuePeers { get; set; } = 3;
        public int MaxRescueCopies { get; set; } = 4;

        private const int TrackedPieces = 32;   // the playhead window and the buffer ahead of it
        /// Outstanding requests per block of the pieces at the playhead (who was asked, when). Engine loop only.
        private readonly Dictionary<(int Piece, int Block), List<(IRequester Peer, long At)>> outstanding = new Dictionary<(int, int), List<(IRequester, long)>>();
        private readonly Dictionary<int, HashSet<int>> receivedBlocks = new Dictionary<int, HashSet<int>>();
        private int rescuePiece = -1;
        private long rescueProgressAt, lastRescueAt = long.MinValue / 2, lastRescueLog = long.MinValue / 2;
        private int rescues;

        private bool Tracked(int piece) => piece >= HighPriorityPieceIndex && piece < HighPriorityPieceIndex + TrackedPieces;

        internal void TrackRequest(IRequester peer, PieceSegment block)
        {
            if (!Tracked(block.PieceIndex))
                return;
            var key = (block.PieceIndex, block.BlockIndex);
            if (!outstanding.TryGetValue(key, out var owners))
                outstanding[key] = owners = new List<(IRequester, long)>(2);
            owners.RemoveAll(o => o.Peer == peer);
            owners.Add((peer, Clock()));
        }

        internal void TrackCancel(IRequester peer, PieceSegment block)
        {
            var key = (block.PieceIndex, block.BlockIndex);
            if (outstanding.TryGetValue(key, out var owners) && owners.RemoveAll(o => o.Peer == peer) > 0 && owners.Count == 0)
                outstanding.Remove(key);
        }

        private void TrackReceived(PieceSegment block)
        {
            outstanding.Remove((block.PieceIndex, block.BlockIndex));
            if (!Tracked(block.PieceIndex))
                return;
            if (!receivedBlocks.TryGetValue(block.PieceIndex, out var got))
                receivedBlocks[block.PieceIndex] = got = new HashSet<int>();
            got.Add(block.BlockIndex);
            if (block.PieceIndex == rescuePiece)
                rescueProgressAt = Clock();
        }

        /// Every tick: forget pieces that are here or behind the playhead.
        private void PruneTracking()
        {
            if (outstanding.Count == 0 && receivedBlocks.Count == 0)
                return;
            var haves = GenerateAlreadyHaves();
            foreach (var key in outstanding.Keys.Where(k => k.Piece < HighPriorityPieceIndex || k.Piece >= HighPriorityPieceIndex + TrackedPieces || haves[k.Piece]).ToList())
                outstanding.Remove(key);
            foreach (var piece in receivedBlocks.Keys.Where(p => p < HighPriorityPieceIndex || p >= HighPriorityPieceIndex + TrackedPieces || haves[p]).ToList())
                receivedBlocks.Remove(piece);
        }

        private void RescueOverdueBlocks(ReadOnlySpan<(IRequester Peer, ReadOnlyBitField Available)> peers)
        {
            if (!RescueStuckBlocks || torrentData == null || enqueuer == null)
                return;
            var piece = FirstMissing(HighPriorityPieceIndex, HighPriorityPieceIndex + 1);
            var now = Clock();
            if (piece != rescuePiece)
            {
                rescuePiece = piece;
                rescueProgressAt = now;
                rescues = 0;
                return;
            }
            if (piece < 0 || now - rescueProgressAt < RescueAfter.TotalMilliseconds || now - lastRescueAt < RescueEvery.TotalMilliseconds)
                return;
            lastRescueAt = now;
            if (otherAvailableCache.Length < peers.Length)
                otherAvailableCache = new ReadOnlyBitField[peers.Length];
            for (int i = 0; i < peers.Length; i++)
                otherAvailableCache[i] = peers[i].Available;
            var others = otherAvailableCache.AsSpan(0, peers.Length);
            // Healthy peers first: they have the piece, are not choking us and delivered lately; then the fastest.
            var candidates = new List<(IRequester Peer, ReadOnlyBitField Available, bool Recent)>();
            for (int i = 0; i < peers.Length; i++)
            {
                var (peer, available) = peers[i];
                if (peer.IsChoking || !peer.CanRequestMorePieces || piece >= available.Length || !available[piece] || IsBenched(peer))
                    continue;
                var recent = delivered.TryGetValue(peer, out var at) && now - at < 5000;
                candidates.Add((peer, available, recent));
            }
            var asked = 0;
            var copies = 0;
            foreach (var c in candidates.OrderByDescending(c => c.Recent).ThenByDescending(c => c.Peer.DownloadSpeed).Take(RescuePeers))
            {
                // Blocks nobody holds a request for, then copies of the overdue ones.
                var filtered = GenerateAlreadyHaves().Not().And(c.Available);
                if (pickBuffer.Length < 4)
                    pickBuffer = new PieceSegment[16];
                var buffer = pickBuffer.AsSpan(0, 4);
                var picked = filtered[piece] ? highPriorityPicker.PickPiece(c.Peer, filtered, others, piece, piece, buffer) : 0;
                if (picked > 0)
                {
                    enqueuer.EnqueueRequests(c.Peer, buffer.Slice(0, picked));
                    asked++;
                    continue;
                }
                if (highPriorityPicker.ContinueAnyExistingRequest(c.Peer, c.Available, piece, piece, MaxRescueCopies, out var copy))
                {
                    enqueuer.EnqueueRequest(c.Peer, copy);
                    asked++;
                    copies++;
                }
            }
            if (asked == 0)
                return;
            rescues++;
            if (Log != null && now - lastRescueLog >= 10_000)
            {
                lastRescueLog = now;
                Log($"piece rescue: piece {piece} had no block for {(now - rescueProgressAt) / 1000.0:0.0} s; asked {asked} more peer(s) ({copies} copies of overdue blocks), rescue #{rescues}");
            }
        }

        /// The block-level part of a "piece stall" line: what is here, what is asked of whom since when, what nobody holds.
        private string DescribeBlocks(int piece, ReadOnlySpan<(IRequester Peer, ReadOnlyBitField Available)> peers)
        {
            var total = torrentData.SegmentsPerPiece(piece);
            var got = receivedBlocks.TryGetValue(piece, out var set) ? set.Count : 0;
            var now = Clock();
            var held = outstanding.Where(kv => kv.Key.Piece == piece).OrderBy(kv => kv.Value.Min(o => o.At)).ToList();
            var peerIndex = new Dictionary<IRequester, int>();
            for (int i = 0; i < peers.Length; i++)
                peerIndex[peers[i].Peer] = i;
            var text = new StringBuilder();
            text.Append($"blocks: {got}/{total} seen arriving, {held.Count} asked and outstanding, {Math.Max(0, total - got - held.Count)} neither");
            foreach (var kv in held.Take(4))
            {
                text.Append($"; #{kv.Key.Block} ");
                text.Append(string.Join(", ", kv.Value.Select(o =>
                {
                    var p = o.Peer;
                    var last = delivered.TryGetValue(p, out var at) ? $"{(now - at) / 1000.0:0.0} s" : "never";
                    var where = peerIndex.TryGetValue(p, out var index) ? "p" + index : "gone";
                    return $"{where} asked {(now - o.At) / 1000} s ago (choking {(p.IsChoking ? "yes" : "no")}, last block {last}, pending {p.AmRequestingPiecesCount}, cancel {(p.CanCancelRequests ? "yes" : "no")})";
                })));
            }
            if (held.Count > 4)
                text.Append($"; +{held.Count - 4} more");
            return text.ToString();
        }

        /// Records what the inner enqueuer is asked to send, for the tracking above.
        private sealed class TrackingEnqueuer : IMessageEnqueuer
        {
            private readonly IMessageEnqueuer inner;
            private readonly EdgeStreamingPieceRequester owner;
            public TrackingEnqueuer(IMessageEnqueuer inner, EdgeStreamingPieceRequester owner) { this.inner = inner; this.owner = owner; }

            public void EnqueueRequest(IRequester peer, PieceSegment block)
            {
                owner.TrackRequest(peer, block);
                inner.EnqueueRequest(peer, block);
            }

            public void EnqueueRequests(IRequester peer, Span<PieceSegment> blocks)
            {
                foreach (var block in blocks)
                    owner.TrackRequest(peer, block);
                inner.EnqueueRequests(peer, blocks);
            }

            public void EnqueueCancellation(IRequester peer, PieceSegment segment)
            {
                owner.TrackCancel(peer, segment);
                inner.EnqueueCancellation(peer, segment);
            }

            public void EnqueueCancellations(IRequester peer, Span<PieceSegment> segments)
            {
                foreach (var segment in segments)
                    owner.TrackCancel(peer, segment);
                inner.EnqueueCancellations(peer, segments);
            }
        }
    }
}
