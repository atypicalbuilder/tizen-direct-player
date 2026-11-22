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
            public void EnqueueRequest(IRequester peer, PieceSegment block) => Requested.Add(block.PieceIndex);
            public void EnqueueRequests(IRequester peer, Span<PieceSegment> blocks) { foreach (var block in blocks) Requested.Add(block.PieceIndex); }
            public void EnqueueCancellation(IRequester peer, PieceSegment segment) { }
            public void EnqueueCancellations(IRequester peer, Span<PieceSegment> segments) { }
        }

        private sealed class Peer : IRequester
        {
            public int AmRequestingPiecesCount { get; set; }
            public bool CanRequestMorePieces => true;
            public long DownloadSpeed => 0;
            public List<int> IsAllowedFastPieces { get; } = new List<int>();
            public bool IsChoking => false;
            public int MaxPendingRequests => 250;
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
    }
}
