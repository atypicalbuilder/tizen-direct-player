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
    /// Regressions from the 2026-11-30 review.
    public class EdgeStreamingPieceRequesterFixTests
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
            /// MonoTorrent's pickers count each peer's outstanding requests themselves.
            public void EnqueueRequest(IRequester peer, PieceSegment block) => Requested.Add(block.PieceIndex);
            public void EnqueueRequests(IRequester peer, Span<PieceSegment> blocks) { foreach (var block in blocks) EnqueueRequest(peer, block); }
            public void EnqueueCancellation(IRequester peer, PieceSegment segment) { }
            public void EnqueueCancellations(IRequester peer, Span<PieceSegment> segments) { }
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

        /// The playhead's piece and the next one are asked for before the file's edges (upstream: "the piece the user
        /// needs and the next one"). The loop asked for the playhead's piece twice and left the next one behind the edges.
        [Fact]
        public async Task ThePieceAfterThePlayheadIsAskedForBeforeTheEdges()
        {
            using var torrent = await TestTorrent.CreateAsync(4 * 16384, Pieces, 4 * 16384);
            var enqueuer = new Enqueuer();
            long now = 0;
            var requester = new EdgeStreamingPieceRequester { StorageAhead = () => 20, Clock = () => now };
            requester.Initialise(new Data { Files = torrent.Manager.Files.ToList() }, enqueuer, new ReadOnlyBitField[] { new BitField(Pieces) });
            requester.SeekToPosition(torrent.File, Head * 4L * 16384);
            now += 60_000;   // past the settle window after the seek: one copy of each block
            requester.SetEdges((Pieces - 2, Pieces - 1));
            var everything = new BitField(Pieces).SetAll(true);
            var peer = new Peer { MaxPendingRequests = 16 };
            requester.AddRequests(peer, everything, new ReadOnlyBitField[] { everything });
            var order = enqueuer.Requested.Distinct().ToList();
            Assert.Equal(Head, order[0]);
            Assert.True(order.IndexOf(Head + 1) >= 0, string.Join(",", enqueuer.Requested) + " pending=" + peer.AmRequestingPiecesCount);
            Assert.True(order.IndexOf(Head + 1) < order.IndexOf(Pieces - 1), "asked in this order: " + string.Join(",", order));
        }

        /// Linux (so Tizen) reports Stopwatch ticks in nanoseconds: timestamp * 1000 overflowed after ~106.75 days of
        /// uptime and the clock went negative.
        [Fact]
        public void TheDefaultClockDoesNotOverflowOnALongUptime()
        {
            const long nanosecond = 1_000_000_000;
            var uptime = TimeSpan.FromDays(200);
            var ticks = (long)uptime.TotalSeconds * nanosecond + 123_456_789;
            Assert.Equal((long)uptime.TotalMilliseconds + 123, EdgeStreamingPieceRequester.TimestampToMilliseconds(ticks, nanosecond));
            Assert.Equal(long.MaxValue / nanosecond * 1000 + long.MaxValue % nanosecond * 1000 / nanosecond,
                EdgeStreamingPieceRequester.TimestampToMilliseconds(long.MaxValue, nanosecond));
            Assert.Equal(1500, EdgeStreamingPieceRequester.TimestampToMilliseconds(15_000_000, 10_000_000));   // Windows ticks
            Assert.True(new EdgeStreamingPieceRequester().Clock() >= 0);
        }
    }
}
