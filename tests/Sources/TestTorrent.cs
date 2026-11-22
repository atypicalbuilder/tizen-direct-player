using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading.Tasks;
using MonoTorrent;
using MonoTorrent.BEncoding;
using MonoTorrent.Client;

namespace Ru7100.Tests.Sources
{
    /// A one-file torrent registered with an engine that opens no ports: real MonoTorrent objects (manager, file,
    /// bitfields) for tests of the code that sits between MonoTorrent and the player. Its piece hashes are zeros.
    internal sealed class TestTorrent : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "ru7100-test-torrent-" + Guid.NewGuid().ToString("N"));
        private ClientEngine engine;

        public TorrentManager Manager { get; private set; }
        public ITorrentManagerFile File => Manager.Files[0];
        public string Directory => Path.Combine(root, "data");

        public static async Task<TestTorrent> CreateAsync(int pieceLength, int pieces, long lastPieceBytes, int firstFilePieces = 0)
        {
            var test = new TestTorrent();
            System.IO.Directory.CreateDirectory(test.root);
            var info = new BEncodedDictionary
            {
                { "name", (BEncodedString)"movie.mkv" },
                { "piece length", (BEncodedNumber)pieceLength },
                { "length", (BEncodedNumber)((long)pieceLength * (pieces - 1) + lastPieceBytes) },
                { "pieces", new BEncodedString(new byte[20 * pieces]) },
            };
            if (firstFilePieces > 0)
            {
                BEncodedDictionary Episode(int number, long length) => new BEncodedDictionary
                {
                    { "length", (BEncodedNumber)length },
                    { "path", new BEncodedList { (BEncodedString)("episode" + number + ".mkv") } },
                };
                var firstLength = (long)firstFilePieces * pieceLength;
                info.Remove("length");
                info.Add("files", new BEncodedList
                {
                    Episode(1, firstLength),
                    Episode(2, (long)(pieces - 1) * pieceLength + lastPieceBytes - firstLength),
                });
            }
            test.engine = new ClientEngine(new EngineSettingsBuilder
            {
                CacheDirectory = Path.Combine(test.root, "engine"),
                ListenEndPoints = new Dictionary<string, IPEndPoint>(),
                DhtEndPoint = null,
                AllowPortForwarding = false,
                AllowLocalPeerDiscovery = false,
                AutoSaveLoadDhtCache = false,
                AutoSaveLoadFastResume = false,
                AutoSaveLoadMagnetLinkMetadata = false,
            }.ToSettings());
            test.Manager = await test.engine.AddAsync(Torrent.Load(new BEncodedDictionary { { "info", info } }), test.Directory);
            return test;
        }

        /// Marks a piece as verified, as MonoTorrent does when its hash passes.
        public void MarkPresent(int piece)
        {
            var bits = (BitField)typeof(TorrentManager).GetProperty("MutableBitField",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public).GetValue(Manager);
            bits.Set(piece, true);
        }

        public void Dispose()
        {
            engine?.Dispose();
            try { System.IO.Directory.Delete(root, true); } catch (Exception) { }
        }
    }
}
