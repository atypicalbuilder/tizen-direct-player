using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MonoTorrent;
using MonoTorrent.Client;
using Ru7100Probe;
using Xunit;

namespace Ru7100.Tests.Sources
{
    /// The rolling cache is the only copy of a streamed torrent's data, and MonoTorrent hashes a piece from the blocks
    /// as they arrive (it does not read the stored piece back), so the cache itself must never hand out bytes that
    /// were not written for the piece being read.
    public class RollingPieceWriterTests : IDisposable
    {
        private const int Block = 16 * 1024;
        private const int Piece = 4 * Block;
        private TestTorrent torrent;

        public void Dispose() => torrent?.Dispose();

        private async Task<(RollingPieceWriter.Cache Cache, ITorrentManagerFile File)> CacheAsync(int pieces, int slots, long lastPieceBytes = Piece)
        {
            torrent = await TestTorrent.CreateAsync(Piece, pieces, lastPieceBytes);
            var writer = new RollingPieceWriter(Factories.Default.CreatePieceWriter(4));
            var cache = writer.Register(torrent.Directory, torrent.Manager, null, (long)slots * Piece);
            cache.ReadPosition = 0;
            return (cache, torrent.File);
        }

        private static void WriteBlocks(RollingPieceWriter.Cache cache, ITorrentManagerFile file, int piece, int firstBlock, int count, int bytes = Block)
        {
            for (var block = firstBlock; block < firstBlock + count; block++)
                cache.Write(file, (long)piece * Piece + (long)block * Block, Enumerable.Repeat(Mark(piece), bytes).ToArray());
        }

        /// Every byte of a piece carries the piece's own mark, so foreign bytes show up at once.
        private static byte Mark(int piece) => (byte)(0x10 + piece);

        private static (int Read, bool OnlyOwnBytes) ReadPiece(RollingPieceWriter.Cache cache, ITorrentManagerFile file, int piece, int length = Piece)
        {
            var buffer = new byte[length];
            var read = cache.Read(file, (long)piece * Piece, buffer);
            return (read, buffer.Take(read).All(b => b == Mark(piece)));
        }

        /// Piece 3 starts downloading, loses its slot to another piece while its later blocks are still on the way,
        /// and gets a slot that another piece used before. This is the state that reached the screen as broken frames.
        private async Task<(RollingPieceWriter.Cache Cache, ITorrentManagerFile File)> PieceThreeReslottedMidDownloadAsync()
        {
            var (cache, file) = await CacheAsync(pieces: 8, slots: 4);
            WriteBlocks(cache, file, 3, 0, 1);            // first block of piece 3
            for (var piece = 0; piece < 3; piece++)
                WriteBlocks(cache, file, piece, 0, 4);    // the cache is now full
            WriteBlocks(cache, file, 4, 0, 1);            // takes piece 3's slot
            WriteBlocks(cache, file, 3, 1, 3);            // the rest of piece 3 lands in a slot piece 2 used
            return (cache, file);
        }

        [Fact]
        public async Task PieceThatLostItsSlotWhileDownloadingIsNotServedWithAnotherPiecesBytes()
        {
            var (cache, file) = await PieceThreeReslottedMidDownloadAsync();
            torrent.MarkPresent(3);   // MonoTorrent hashed the blocks as they arrived: the hash passed
            var (read, onlyOwnBytes) = ReadPiece(cache, file, 3);
            Assert.True(onlyOwnBytes, "the cache returned bytes that were never written for this piece");
            Assert.True(read < Piece, "a piece with a missing block must read short, so it is downloaded again");
            Assert.Equal(1, cache.IncompleteReads);
            // The engine forgets the piece (on its own loop), so it is requested again.
            for (var waited = 0; waited < 2000 && torrent.Manager.Bitfield[3]; waited += 20)
                await Task.Delay(20);
            Assert.False(torrent.Manager.Bitfield[3]);
        }

        /// The last block of piece 5 is stored, and its hash is still on its way to the engine's loop when another
        /// piece takes its slot. The eviction's "forget this piece" then runs before the hash result marks the piece as
        /// present, so the piece stays marked with nothing stored: every read of it fails and it is never requested again.
        [Fact]
        public async Task APieceVerifiedAfterItLostItsSlotIsForgottenWhenItIsRead()
        {
            var (cache, file) = await CacheAsync(pieces: 8, slots: 4);
            WriteBlocks(cache, file, 5, 0, 4);            // complete, hash pending
            for (var piece = 0; piece < 3; piece++)
                WriteBlocks(cache, file, piece, 0, 4);    // the cache is now full
            torrent.MarkPresent(5);                       // only so the test can see the eviction's clear run
            WriteBlocks(cache, file, 3, 0, 1);            // takes piece 5's slot
            Assert.Equal(1, cache.Evictions);
            for (var waited = 0; waited < 5000 && torrent.Manager.Bitfield[5]; waited += 20)
                await Task.Delay(20);
            Assert.False(torrent.Manager.Bitfield[5]);    // the eviction's clear has run on the engine's loop
            torrent.MarkPresent(5);                       // the hash result lands after it

            Assert.Equal(0, ReadPiece(cache, file, 5).Read);
            for (var waited = 0; waited < 2000 && torrent.Manager.Bitfield[5]; waited += 20)
                await Task.Delay(20);
            Assert.False(torrent.Manager.Bitfield[5], "the piece is marked present with nothing stored, so it is never downloaded again");
            Assert.Equal(1, cache.OrphanReads);
        }

        /// A file is opened again (a replay, a resume, the next file of a pack) while the cache is still full of the
        /// pieces around the last play's position. Until the player's first range arrives, the cache's playhead is
        /// still that old position, and the new head's pieces looked like the ones "watched longest ago": they pushed
        /// each other out while they were downloading.
        [Fact]
        public async Task PiecesOfANewlyOpenedFileAreKeptOverThePiecesOfThePreviousPosition()
        {
            var (cache, file) = await CacheAsync(pieces: 16, slots: 6);
            cache.ReadPosition = 12L * Piece;             // the last play stopped here
            for (var piece = 9; piece < 15; piece++)
                WriteBlocks(cache, file, piece, 0, 4);    // the cache is full of that position's pieces

            cache.Pin(file, Piece);                       // the file is opened again from its start
            for (var block = 0; block < 4; block++)       // the head's pieces arrive side by side
                for (var piece = 1; piece <= 3; piece++)
                    WriteBlocks(cache, file, piece, block, 1);

            for (var piece = 1; piece <= 3; piece++)
                Assert.Equal((Piece, true), ReadPiece(cache, file, piece));
        }

        /// Four slots, two of them for the file's pinned first and last piece: what is left must still count as room
        /// for the playhead's piece and the next one, which the stream needs to finish the first.
        [Fact]
        public async Task ACacheOfAFewLargePiecesStillBuffersThePieceAfterThePlayhead()
        {
            var (cache, file) = await CacheAsync(pieces: 16, slots: 4);
            cache.Pin(file, Piece);
            Assert.Equal(2, cache.AheadSlots);
        }

        [Fact]
        public async Task SeasonPackPrefetchCannotEvictTheTwoPiecesBeingRead()
        {
            torrent = await TestTorrent.CreateAsync(Piece, 16, Piece, firstFileBytes: 8L * Piece);
            var writer = new RollingPieceWriter(Factories.Default.CreatePieceWriter(4));
            var cache = writer.Register(torrent.Directory, torrent.Manager, null, 5L * Piece);
            var episode = torrent.File;
            var next = torrent.Manager.Files[1];
            cache.Pin(episode, Piece);
            cache.ReadPosition = 2L * Piece;
            foreach (var piece in new[] { 2, 3, 0, 7 })
                WriteBlocks(cache, episode, piece, 0, 4);

            cache.PinPrefetch(next, Piece, true, CancellationToken.None);
            WriteBlocks(cache, next, 0, 0, 4);
            WriteBlocks(cache, next, 7, 0, 4);
            Assert.Equal((Piece, true), ReadPiece(cache, episode, 2));
            Assert.Equal((Piece, true), ReadPiece(cache, episode, 3));
        }

        [Theory]
        [InlineData(0, 1)]   // the entire first file occupies half a piece
        [InlineData(1, 4)]   // the second file begins midway through that same piece
        public async Task PinsCoverOnlyTheFileBytesAtBothEdges(int fileIndex, int expectedPins)
        {
            torrent = await TestTorrent.CreateAsync(Piece, 40, Piece, firstFileBytes: Piece / 2);
            var writer = new RollingPieceWriter(Factories.Default.CreatePieceWriter(4));
            var cache = writer.Register(torrent.Directory, torrent.Manager, null, 32L * Piece);
            cache.Write(torrent.File, 0, new byte[1]);   // establish the geometry without pins
            var capacity = cache.AheadSlots;
            cache.Pin(torrent.Manager.Files[fileIndex], fileIndex == 0 ? 4 * Piece : Piece + 1);
            cache.ReadPosition = 8L * Piece;   // count all edge pins outside the playhead
            Assert.Equal(capacity - expectedPins, cache.AheadSlots);
        }

        [Fact]
        public async Task PrefetchIncludesTheWholeHeadOfAnUnalignedEpisode()
        {
            torrent = await TestTorrent.CreateAsync(Piece, 40, Piece, firstFileBytes: Piece / 2);
            Assert.Equal(1, TorrentFileEdges.HeadEnd(torrent.Manager.Files[1], Piece, Piece));
        }

        [Fact]
        public async Task ThePinnedPlayheadCountsTowardTheRequestWindow()
        {
            var (cache, file) = await CacheAsync(pieces: 17, slots: 17, lastPieceBytes: Block);
            cache.Pin(file, 4L * Piece);
            // 17 slots less 4 for rewinds, 2 spare and 9 edge pins. The current piece is both a pin
            // and part of the request window, so a range starting at piece 2 can already be in flight.
            Assert.True(cache.AheadSlots >= 3, $"only {cache.AheadSlots} pieces requested at startup");
        }

        [Fact]
        public async Task ReleasingPrefetchedEpisodeRestoresPlaybackBufferCapacity()
        {
            torrent = await TestTorrent.CreateAsync(Piece, 32, Piece, firstFileBytes: 16L * Piece);
            var writer = new RollingPieceWriter(Factories.Default.CreatePieceWriter(4));
            var cache = writer.Register(torrent.Directory, torrent.Manager, null, 20L * Piece);
            cache.Pin(torrent.File, Piece);
            var playbackCapacity = cache.AheadSlots;
            using var hold = new CancellationTokenSource();
            cache.PinPrefetch(torrent.Manager.Files[1], Piece, true, hold.Token);
            Assert.Equal(playbackCapacity - 2, cache.AheadSlots);
            hold.Cancel();
            Assert.Equal(playbackCapacity, cache.AheadSlots);
        }

        [Fact]
        public async Task ReadingAPieceThatIsNeitherStoredNorMarkedPresentReportsNothing()
        {
            var (cache, file) = await CacheAsync(pieces: 8, slots: 4);
            WriteBlocks(cache, file, 1, 0, 4);
            Assert.Equal(0, ReadPiece(cache, file, 6).Read);
            Assert.Equal(0, cache.OrphanReads);
        }

        [Fact]
        public async Task APieceThatIsStillDownloadingReadsShortWithoutBeingReported()
        {
            var (cache, file) = await PieceThreeReslottedMidDownloadAsync();
            Assert.True(ReadPiece(cache, file, 3).Read < Piece);
            Assert.Equal(0, cache.IncompleteReads);
        }

        [Fact]
        public async Task ThePieceReadsInFullOnceItsMissingBlockArrivesAgain()
        {
            var (cache, file) = await PieceThreeReslottedMidDownloadAsync();
            WriteBlocks(cache, file, 3, 0, 1);
            Assert.Equal((Piece, true), ReadPiece(cache, file, 3));
            Assert.Equal(0, cache.IncompleteReads);
        }

        [Fact]
        public async Task BlocksInAnyOrderAndTwiceStillMakeACompletePiece()
        {
            var (cache, file) = await CacheAsync(pieces: 8, slots: 4);
            WriteBlocks(cache, file, 1, 2, 2);
            WriteBlocks(cache, file, 1, 2, 1);
            Assert.True(ReadPiece(cache, file, 1).Read < Piece);
            WriteBlocks(cache, file, 1, 0, 2);
            Assert.Equal((Piece, true), ReadPiece(cache, file, 1));
        }

        [Fact]
        public async Task ARangeInsideAPieceReadsWhenItsOwnBytesAreThere()
        {
            var (cache, file) = await CacheAsync(pieces: 8, slots: 4);
            WriteBlocks(cache, file, 1, 0, 2);
            var buffer = new byte[Block];
            Assert.Equal(Block, cache.Read(file, (long)Piece + Block / 2, buffer));        // inside the written half
            Assert.Equal(Block / 2, cache.Read(file, (long)Piece + Block + Block / 2, buffer));   // stops where the data ends
        }

        [Fact]
        public async Task TheShortLastPieceIsCompleteAtItsOwnLength()
        {
            var (cache, file) = await CacheAsync(pieces: 8, slots: 4, lastPieceBytes: Block + 100);
            WriteBlocks(cache, file, 7, 0, 1);
            cache.Write(file, 7L * Piece + Block, Enumerable.Repeat(Mark(7), 100).ToArray());
            Assert.Equal((Block + 100, true), ReadPiece(cache, file, 7, Block + 100));
        }

        [Fact]
        public async Task AWriteAcrossTwoPiecesCountsForBoth()
        {
            var (cache, file) = await CacheAsync(pieces: 8, slots: 4);
            WriteBlocks(cache, file, 1, 0, 3);
            WriteBlocks(cache, file, 2, 1, 3);
            var straddling = Enumerable.Repeat(Mark(1), Block).Concat(Enumerable.Repeat(Mark(2), Block)).ToArray();
            cache.Write(file, 1L * Piece + 3 * Block, straddling);
            Assert.Equal((Piece, true), ReadPiece(cache, file, 1));
            Assert.Equal((Piece, true), ReadPiece(cache, file, 2));
        }
    }
}
