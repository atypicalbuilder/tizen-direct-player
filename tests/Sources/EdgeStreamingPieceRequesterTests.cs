using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MonoTorrent;
using MonoTorrent.PiecePicking;
using Ru7100Probe;
using Xunit;

namespace Ru7100.Tests.Sources
{
    public class EdgeStreamingPieceRequesterTests
    {
        private const int Pieces = 400;
        private const int Head = 50;

        private sealed class Data : IPieceRequesterData
        {
            public IList<ITorrentManagerFile> Files { get; set; }
            public int PieceCount => Pieces;
            public int PieceLength => 4 * 16384;
            public int SegmentsPerPiece(int piece) => 4;
            public int ByteOffsetToPieceIndex(long byteOffset) => (int)(byteOffset / PieceLength);
            public int BytesPerPiece(int piece) => PieceLength;
        }

        private sealed class Enqueuer : IMessageEnqueuer
        {
            public readonly List<int> Requested = new List<int>();
            public readonly List<(int Piece, int Block)> Blocks = new List<(int, int)>();
            /// Count what each peer has outstanding, as the engine does (most tests leave peers idle).
            public bool CountOutstanding;
            public void EnqueueRequest(IRequester peer, PieceSegment block)
            {
                Requested.Add(block.PieceIndex);
                Blocks.Add((block.PieceIndex, block.BlockIndex));
                if (CountOutstanding)
                    ((Peer)peer).AmRequestingPiecesCount++;
            }
            public void EnqueueRequests(IRequester peer, Span<PieceSegment> blocks) { foreach (var block in blocks) EnqueueRequest(peer, block); }
            public int Cancelled;
            public void EnqueueCancellation(IRequester peer, PieceSegment segment) => Cancelled++;
            public void EnqueueCancellations(IRequester peer, Span<PieceSegment> segments) => Cancelled += segments.Length;
        }

        private sealed class Peer : IRequester
        {
            public int AmRequestingPiecesCount { get; set; }
            public bool CanRequestMorePieces => true;
            public long DownloadSpeed => 0;
            public List<int> IsAllowedFastPieces { get; } = new List<int>();
            public bool IsChoking { get; set; }
            public int MaxPendingRequests { get; set; } = 250;
            public int RepeatedHashFails => 0;
            public List<int> SuggestedPieces { get; } = new List<int>();
            public bool SupportsFastPeer => true;
            public bool CanCancelRequests => true;
            public int PreferredRequestAmount(int pieceLength) => 1;
        }

        /// Forty idle peers that have everything, while the playhead window (the next 30 pieces) is already here: what
        /// they are asked for is what the requester fetches "in the background".
        private static Task<List<int>> BackgroundRequestsAsync(Func<int> storageAhead) => RequestsAsync(storageAhead, 30);

        /// What forty peers that have everything are asked for, with the first <paramref name="present"/> pieces from
        /// the playhead already here.
        private static async Task<List<int>> RequestsAsync(Func<int> storageAhead, int present)
        {
            using var torrent = await TestTorrent.CreateAsync(4 * 16384, Pieces, 4 * 16384);
            var have = new BitField(Pieces);
            for (var piece = Head; piece < Head + present; piece++)
                have.Set(piece, true);
            var enqueuer = new Enqueuer();
            var requester = new EdgeStreamingPieceRequester { StorageAhead = storageAhead };
            requester.Initialise(new Data { Files = torrent.Manager.Files.ToList() }, enqueuer, new ReadOnlyBitField[] { have });
            typeof(EdgeStreamingPieceRequester).GetProperty(nameof(EdgeStreamingPieceRequester.HighPriorityPieceIndex))
                .SetValue(requester, Head);
            var everything = new BitField(Pieces).SetAll(true);
            var peers = Enumerable.Range(0, 40).Select(_ => new Peer()).ToArray();
            var others = peers.Select(_ => (ReadOnlyBitField)everything).ToArray();
            foreach (var peer in peers)
                requester.AddRequests(peer, everything, others);
            return enqueuer.Requested;
        }

        [Fact]
        public async Task WholeFileStorageFetchesAnyPieceInTheBackground()
        {
            var requested = await BackgroundRequestsAsync(null);
            Assert.NotEmpty(requested);
            Assert.Contains(requested, piece => piece < Head || piece >= Head + 60);
        }

        [Fact]
        public async Task BoundedStorageOnlyFetchesWhatItCanHoldAheadOfThePlayhead()
        {
            var requested = await BackgroundRequestsAsync(() => 60);
            Assert.NotEmpty(requested);
            Assert.All(requested, piece => Assert.InRange(piece, Head + 30, Head + 59));
        }

        /// Large pieces: the cache holds fewer pieces ahead than the stock 15 + 30 piece windows.
        [Fact]
        public async Task ThePlayheadWindowsShrinkToStorageSmallerThanThem()
        {
            var requested = await RequestsAsync(() => 10, present: 0);
            Assert.Contains(Head, requested);
            Assert.Contains(Head + 9, requested);
            Assert.All(requested, piece => Assert.InRange(piece, Head, Head + 9));
        }

        /// MonoTorrent's stream cannot hand out the end of a piece before the next piece is verified (a read that ends
        /// on, or crosses, the piece boundary waits for both). A cache of a few very large pieces reports room for one
        /// piece ahead; a window of only the playhead's piece then never asks for the piece the stream is waiting for.
        [Fact]
        public async Task ThePieceAfterThePlayheadIsAlwaysFetchedHoweverSmallTheStorage()
        {
            var requested = await RequestsAsync(() => 1, present: 1);
            Assert.Contains(Head + 1, requested);
            Assert.All(requested, piece => Assert.Equal(Head + 1, piece));
        }

        /// The cache protects the pieces under the playhead from eviction. It learned the playhead once a second; in
        /// a cache of a few large pieces that is late: the requester already asks for the piece after the next, and its
        /// first block found every slot protected.
        [Fact]
        public async Task EveryReadAndSeekOfTheStreamReportsThePlayhead()
        {
            using var torrent = await TestTorrent.CreateAsync(4 * 16384, Pieces, 4 * 16384);
            var reported = new List<long>();
            var requester = new EdgeStreamingPieceRequester { PlayheadMoved = reported.Add };
            requester.Initialise(new Data { Files = torrent.Manager.Files.ToList() }, new Enqueuer(), new ReadOnlyBitField[] { new BitField(Pieces) });
            requester.SeekToPosition(torrent.File, 5L * 4 * 16384);
            requester.ReadToPosition(torrent.File, 5L * 4 * 16384 + 65536);
            Assert.Equal(new[] { 5L * 4 * 16384, 5L * 4 * 16384 + 65536 }, reported);
            Assert.Equal(6, requester.HighPriorityPieceIndex);
        }

        [Fact]
        public async Task WholeFileStorageKeepsTheStockPlayheadWindows()
        {
            var requested = await RequestsAsync(null, present: 0);
            Assert.Contains(requested, piece => piece >= Head + 10 && piece < Head + 30);
        }

        [Fact]
        public async Task StorageNoLargerThanThePlayheadWindowFetchesNothingInTheBackground()
        {
            Assert.Empty(await BackgroundRequestsAsync(() => 30));
        }

        // ---------------- idle peers ----------------

        /// The engine's tick (AddRequests over all peers) after the stream read on from a full window: every peer has
        /// nothing left to send, so no block arrives that would make the engine ask it for more.
        private static async Task<Enqueuer> TickAfterReadingOnAsync(Action<EdgeStreamingPieceRequester, TestTorrent, Peer[], BitField> arrange)
        {
            using var torrent = await TestTorrent.CreateAsync(4 * 16384, Pieces, 4 * 16384);
            var have = new BitField(Pieces);
            for (var piece = Head; piece < Head + 3; piece++)
                have.Set(piece, true);
            var enqueuer = new Enqueuer();
            var requester = new EdgeStreamingPieceRequester { StorageAhead = () => 3 };
            requester.Initialise(new Data { Files = torrent.Manager.Files.ToList() }, enqueuer, new ReadOnlyBitField[] { have });
            typeof(EdgeStreamingPieceRequester).GetProperty(nameof(EdgeStreamingPieceRequester.HighPriorityPieceIndex))
                .SetValue(requester, Head);
            var everything = new BitField(Pieces).SetAll(true);
            var peers = Enumerable.Range(0, 4).Select(_ => new Peer()).ToArray();
            arrange(requester, torrent, peers, have);
            requester.AddRequests(peers.Select(p => ((IRequester)p, (ReadOnlyBitField)everything)).ToArray());
            return enqueuer;
        }

        private static void ReadOnToTheNextPiece(EdgeStreamingPieceRequester requester, TestTorrent torrent) =>
            requester.ReadToPosition(torrent.File, (Head + 1) * 4L * 16384);

        [Fact]
        public async Task IdlePeersAreAskedForTheNextPieceWhenTheStreamReadsOn()
        {
            var enqueuer = await TickAfterReadingOnAsync((requester, torrent, peers, have) => ReadOnToTheNextPiece(requester, torrent));
            Assert.Contains(Head + 3, enqueuer.Requested);
            Assert.All(enqueuer.Requested, piece => Assert.Equal(Head + 3, piece));
        }

        [Fact]
        public async Task IdlePeersAreLeftAloneWhileTheWindowIsFull()
        {
            var enqueuer = await TickAfterReadingOnAsync((requester, torrent, peers, have) => { });
            Assert.Empty(enqueuer.Requested);
        }

        [Fact]
        public async Task ChokingAndBusyPeersAreNotAskedOnTheTick()
        {
            var enqueuer = await TickAfterReadingOnAsync((requester, torrent, peers, have) =>
            {
                ReadOnToTheNextPiece(requester, torrent);
                peers[0].IsChoking = peers[1].IsChoking = true;
                peers[2].AmRequestingPiecesCount = peers[3].AmRequestingPiecesCount = 40;
            });
            Assert.Empty(enqueuer.Requested);
        }

        /// A prefetched torrent asks only for its edges; its peers were connected, and idle, before it was prefetched.
        [Fact]
        public async Task IdlePeersOfAPrefetchedTorrentAreAskedForItsEdges()
        {
            var enqueuer = await TickAfterReadingOnAsync((requester, torrent, peers, have) =>
            {
                requester.StorageAhead = null;
                requester.EdgesOnly = true;
                requester.SetEdges((200, 201));
            });
            Assert.Equal(new[] { 200, 201 }, enqueuer.Requested.Distinct().OrderBy(p => p));
        }

        // ---------------- duplicate requests ----------------

        /// Ten peers that have everything fill the window twice, <paramref name="waitMs"/> apart; the pieces with a block
        /// asked for more than once. arrived: a block of the next piece arrives just before the second round.
        private static async Task<List<int>> DuplicatedPiecesAsync(bool playheadPieceHere, int waitMs = 0, bool arrived = false, bool limit = true, int piecesHere = 2, int sinceSeekMs = 60_000)
        {
            using var torrent = await TestTorrent.CreateAsync(4 * 16384, Pieces, 4 * 16384);
            var have = new BitField(Pieces);
            for (var piece = Head; piece < Head + piecesHere && playheadPieceHere; piece++)
                have.Set(piece, true);
            var next = Head + (playheadPieceHere ? piecesHere : 0);
            var enqueuer = new Enqueuer();
            long now = 0;
            var requester = new EdgeStreamingPieceRequester { StorageAhead = () => 10, LimitDuplicates = limit, Clock = () => now };
            requester.Initialise(new Data { Files = torrent.Manager.Files.ToList() }, enqueuer, new ReadOnlyBitField[] { have });
            requester.SeekToPosition(torrent.File, Head * 4L * 16384);
            now += sinceSeekMs;
            var everything = new BitField(Pieces).SetAll(true);
            var peers = Enumerable.Range(0, 10).Select(_ => new Peer()).ToArray();
            var others = peers.Select(_ => (ReadOnlyBitField)everything).ToArray();
            void Round()
            {
                foreach (var peer in peers)
                    requester.AddRequests(peer, everything, others);
            }
            Round();
            now += waitMs;
            if (arrived)
            {
                var valid = false;   // from whichever peer was asked for it
                foreach (var peer in peers)
                    valid = valid || requester.ValidatePiece(peer, new PieceSegment(next, 0), out _, new HashSet<IRequester>());
                Assert.True(valid);
            }
            Round();
            return enqueuer.Blocks.GroupBy(b => b).Where(g => g.Count() > 1).Select(g => g.Key.Piece).Distinct().OrderBy(p => p).ToList();
        }

        [Fact]
        public async Task ThePieceThePlayerWaitsForIsAskedOfSeveralPeers()
        {
            Assert.Equal(new[] { Head }, await DuplicatedPiecesAsync(playheadPieceHere: false));
        }

        [Fact]
        public async Task PiecesThatKeepArrivingAreAskedOfOnePeer()
        {
            Assert.Empty(await DuplicatedPiecesAsync(playheadPieceHere: true));
            Assert.Empty(await DuplicatedPiecesAsync(playheadPieceHere: true, waitMs: 1900));
            Assert.Empty(await DuplicatedPiecesAsync(playheadPieceHere: true, waitMs: 2500, arrived: true));
        }

        /// A peer sits on the last blocks of the next piece: the stream cannot even finish the playhead's piece without it.
        [Fact]
        public async Task ANextPieceThatStopsArrivingIsAskedOfSeveralPeers()
        {
            Assert.Equal(new[] { Head + 2 }, await DuplicatedPiecesAsync(playheadPieceHere: true, waitMs: 2500));
        }

        /// The player read everything before the missing piece (its 64 KiB read touches it): less patience, but copies
        /// only once its blocks stop arriving.
        [Fact]
        public async Task ANextPieceTheReaderHasReachedIsHedgedSooner()
        {
            Assert.Equal(new[] { Head + 1 }, await DuplicatedPiecesAsync(playheadPieceHere: true, waitMs: 500, piecesHere: 1));
            Assert.Empty(await DuplicatedPiecesAsync(playheadPieceHere: true, waitMs: 500, arrived: true, piecesHere: 1));
        }

        /// Right after a seek or an open nothing is buffered: copies of the first two pieces may save the start.
        [Fact]
        public async Task AfterASeekTheFirstTwoPiecesAreAskedOfSeveralPeers()
        {
            Assert.Equal(new[] { Head, Head + 1 }, await DuplicatedPiecesAsync(playheadPieceHere: false, sinceSeekMs: 1000));
        }

        [Fact]
        public async Task WithoutTheLimitTheFirstTwoPiecesAreAlwaysAskedOfSeveralPeers()
        {
            Assert.Equal(new[] { Head, Head + 1 }, await DuplicatedPiecesAsync(playheadPieceHere: false, limit: false));
        }

        // ---------------- stuck peers ----------------

        /// One peer was asked for the next pieces and sends nothing while another delivers; then a tick.
        private static async Task<(Enqueuer Asked, int Cancelled)> StuckPeerAsync(int silentMs, bool othersDeliver, bool throttledBefore = false)
        {
            using var torrent = await TestTorrent.CreateAsync(4 * 16384, Pieces, 4 * 16384);
            var have = new BitField(Pieces);
            have.Set(Head, true);
            var enqueuer = new Enqueuer { CountOutstanding = true };
            long now = 0;
            var requester = new EdgeStreamingPieceRequester { StorageAhead = () => 3, Clock = () => now };
            requester.Initialise(new Data { Files = torrent.Manager.Files.ToList() }, enqueuer, new ReadOnlyBitField[] { have });
            requester.SeekToPosition(torrent.File, Head * 4L * 16384);
            requester.AddRequests(Array.Empty<(IRequester, ReadOnlyBitField)>());   // the seek's refresh
            now += 60_000;
            var everything = new BitField(Pieces).SetAll(true);
            var stuck = new Peer { MaxPendingRequests = 4 };
            var other = new Peer { MaxPendingRequests = 4 };
            var others = new ReadOnlyBitField[] { everything, everything };
            requester.AddRequests(stuck, everything, others);     // Head + 1
            requester.AddRequests(other, everything, others);     // Head + 2
            void Deliver(int block) => Assert.True(requester.ValidatePiece(other, new PieceSegment(Head + 2, block), out _, new HashSet<IRequester>()));
            if (throttledBefore)
                now += 60_000;   // buffer full: nobody delivered for a minute
            if (othersDeliver || throttledBefore)
                Deliver(0);
            for (int step = 1; step <= 3; step++)
            {
                now += silentMs / 3;
                if (othersDeliver)
                    Deliver(step);
            }
            enqueuer.Requested.Clear();
            other.AmRequestingPiecesCount = 0;
            requester.AddRequests(new (IRequester, ReadOnlyBitField)[] { (stuck, everything), (other, everything) });
            return (enqueuer, enqueuer.Cancelled);
        }

        // ---------------- paused (buffer full) ----------------

        /// Ten idle peers that have everything, the first <paramref name="present"/> pieces from the playhead here, the
        /// download paused: what they are asked for.
        private static async Task<List<int>> PausedRequestsAsync(int present)
        {
            using var torrent = await TestTorrent.CreateAsync(4 * 16384, Pieces, 4 * 16384);
            var have = new BitField(Pieces);
            for (var piece = Head; piece < Head + present; piece++)
                have.Set(piece, true);
            var enqueuer = new Enqueuer();
            var requester = new EdgeStreamingPieceRequester { StorageAhead = () => 10, Paused = true };
            requester.Initialise(new Data { Files = torrent.Manager.Files.ToList() }, enqueuer, new ReadOnlyBitField[] { have });
            typeof(EdgeStreamingPieceRequester).GetProperty(nameof(EdgeStreamingPieceRequester.HighPriorityPieceIndex))
                .SetValue(requester, Head);
            var everything = new BitField(Pieces).SetAll(true);
            var peers = Enumerable.Range(0, 10).Select(_ => new Peer()).ToArray();
            var others = peers.Select(_ => (ReadOnlyBitField)everything).ToArray();
            foreach (var peer in peers)
                requester.AddRequests(peer, everything, others);
            return enqueuer.Requested.Distinct().OrderBy(p => p).ToList();
        }

        [Fact]
        public async Task APausedDownloadAsksOnlyForWhatTheReadWaitsFor()
        {
            Assert.Empty(await PausedRequestsAsync(present: 2));                       // the window is full: nothing
            Assert.Equal(new[] { Head + 1 }, await PausedRequestsAsync(present: 1));   // the next piece is missing
            Assert.Equal(new[] { Head, Head + 1 }, await PausedRequestsAsync(present: 0));
        }

        // ---------------- rescue of the blocking piece ----------------

        /// The peer asked for the playhead's piece sends three of its four blocks and sits on the last; the only other
        /// peer is busy (its pipeline past our cap), so neither benching nor hedging reaches the block. Then a tick.
        private static async Task<int> LastBlockRequestsAsync(bool rescue, int silentMs)
        {
            using var torrent = await TestTorrent.CreateAsync(4 * 16384, Pieces, 4 * 16384);
            var have = new BitField(Pieces);
            var enqueuer = new Enqueuer { CountOutstanding = true };
            long now = 0;
            var requester = new EdgeStreamingPieceRequester { StorageAhead = () => 3, Clock = () => now, RescueStuckBlocks = rescue };
            requester.Initialise(new Data { Files = torrent.Manager.Files.ToList() }, enqueuer, new ReadOnlyBitField[] { have });
            requester.SeekToPosition(torrent.File, Head * 4L * 16384);
            requester.AddRequests(Array.Empty<(IRequester, ReadOnlyBitField)>());   // the seek's refresh
            now += 60_000;
            var everything = new BitField(Pieces).SetAll(true);
            var holder = new Peer { MaxPendingRequests = 4 };
            var busy = new Peer { MaxPendingRequests = 250, AmRequestingPiecesCount = 40 };
            var others = new ReadOnlyBitField[] { everything, everything };
            requester.AddRequests(holder, everything, others);   // the playhead's four blocks
            Assert.Equal(4, enqueuer.Blocks.Count(b => b.Piece == Head));
            for (var block = 0; block < 3; block++)
            {
                Assert.True(requester.ValidatePiece(holder, new PieceSegment(Head, block), out _, new HashSet<IRequester>()));
                holder.AmRequestingPiecesCount--;
            }
            requester.AddRequests(new (IRequester, ReadOnlyBitField)[] { (holder, everything), (busy, everything) });   // the piece starts waiting
            now += silentMs;
            requester.AddRequests(new (IRequester, ReadOnlyBitField)[] { (holder, everything), (busy, everything) });
            return enqueuer.Blocks.Count(b => b == (Head, 3));
        }

        [Fact]
        public async Task ABlockAPeerSitsOnIsAlsoAskedOfAnotherPeerOnceThePieceStalls()
        {
            Assert.Equal(2, await LastBlockRequestsAsync(rescue: true, silentMs: 4000));
            Assert.Equal(1, await LastBlockRequestsAsync(rescue: true, silentMs: 1000));    // not yet overdue
            Assert.Equal(1, await LastBlockRequestsAsync(rescue: false, silentMs: 4000));   // the gap the rescue closes
        }

        [Fact]
        public async Task AStuckPeersBlocksGoToThePeersThatDeliver()
        {
            var (asked, cancelled) = await StuckPeerAsync(3500, othersDeliver: true);
            Assert.Equal(4, cancelled);
            Assert.Contains(Head + 1, asked.Requested);
        }

        [Fact]
        public async Task APeerIsNotStuckBeforeItsTimeOrWhenNobodyDeliversOrRightAfterAPause()
        {
            Assert.Equal(0, (await StuckPeerAsync(2500, othersDeliver: true)).Cancelled);
            Assert.Equal(0, (await StuckPeerAsync(3500, othersDeliver: false)).Cancelled);
            Assert.Equal(0, (await StuckPeerAsync(500, othersDeliver: false, throttledBefore: true)).Cancelled);
        }
    }
}
