using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Ru7100.Tests.Playback.Matroska
{
    /// A tiny EBML writer for synthetic Matroska files. IDs are spelled out here on purpose (not taken from the scanner).
    internal static class MkvWriter
    {
        public const uint EbmlHeader = 0x1A45DFA3, Segment = 0x18538067, SeekHead = 0x114D9B74, Info = 0x1549A966,
            Tracks = 0x1654AE6B, Cluster = 0x1F43B675, Cues = 0x1C53BB6B, Tags = 0x1254C367, Void = 0xEC, Crc32 = 0xBF,
            TimestampScale = 0x2AD7B1, MuxingApp = 0x4D80, Timestamp = 0xE7, SimpleBlockId = 0xA3, BlockGroupId = 0xA0,
            BlockId = 0xA1, BlockDuration = 0x9B, ReferenceBlock = 0xFB, TrackEntry = 0xAE, TrackNumber = 0xD7,
            TrackType = 0x83, CodecId = 0x86, CodecPrivate = 0x63A2, Language = 0x22B59C, LanguageBcp47 = 0x22B59D,
            Name = 0x536E, FlagDefault = 0x88, FlagForced = 0x55AA, ContentEncodings = 0x6D80, ContentEncoding = 0x6240,
            ContentEncodingOrder = 0x5031, ContentEncodingScope = 0x5032, ContentEncodingType = 0x5033,
            ContentCompression = 0x5034, ContentCompAlgo = 0x4254, ContentCompSettings = 0x4255, DocType = 0x4282,
            CuePoint = 0xBB, CueTime = 0xB3;

        public static byte[] Id(uint id)
        {
            var length = id > 0xFFFFFF ? 4 : id > 0xFFFF ? 3 : id > 0xFF ? 2 : 1;
            var bytes = new byte[length];
            for (var k = length - 1; k >= 0; k--, id >>= 8)
                bytes[k] = (byte)id;
            return bytes;
        }

        /// A size vint: the shortest form unless width is given; a negative size writes the 8-byte unknown size.
        public static byte[] Size(long size, int width = 0)
        {
            if (size < 0)
                return new byte[] { 0x01, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF };
            if (width == 0)
            {
                width = 1;
                while (size >= (1L << (7 * width)) - 1)
                    width++;
            }
            var bytes = new byte[width];
            var value = size;
            for (var k = width - 1; k >= 0; k--, value >>= 8)
                bytes[k] = (byte)value;
            bytes[0] |= (byte)(0x80 >> (width - 1));
            return bytes;
        }

        public static byte[] Element(uint id, byte[] payload, int sizeWidth = 0) => Concat(Id(id), Size(payload.Length, sizeWidth), payload);
        public static byte[] Master(uint id, params byte[][] children) => Element(id, Concat(children));
        public static byte[] UnknownSizeMaster(uint id, params byte[][] children) => Concat(Id(id), Size(-1), Concat(children));
        public static byte[] Text(uint id, string value) => Element(id, Encoding.UTF8.GetBytes(value));

        public static byte[] UInt(uint id, ulong value)
        {
            var length = 1;
            while (length < 8 && value >> (8 * length) != 0)
                length++;
            var bytes = new byte[length];
            for (var k = length - 1; k >= 0; k--, value >>= 8)
                bytes[k] = (byte)value;
            return Element(id, bytes);
        }

        public static byte[] BlockBody(int track, short relative, byte flags, byte[] payload) =>
            Concat(Size(track), new[] { (byte)(relative >> 8), (byte)relative, flags }, payload);

        public static byte[] SimpleBlock(int track, short relative, byte[] payload, byte flags = 0x80) =>
            Element(SimpleBlockId, BlockBody(track, relative, flags, payload));

        public static byte[] BlockGroup(int track, short relative, byte[] payload, long duration = -1, bool durationFirst = false,
            int sizeWidth = 0, long referenceBlock = 0)
        {
            var block = Element(BlockId, BlockBody(track, relative, 0, payload), sizeWidth);
            var parts = new List<byte[]>();
            if (durationFirst && duration >= 0)
                parts.Add(UInt(BlockDuration, (ulong)duration));
            parts.Add(block);
            if (referenceBlock != 0)
                parts.Add(Element(ReferenceBlock, new[] { (byte)referenceBlock }));
            if (!durationFirst && duration >= 0)
                parts.Add(UInt(BlockDuration, (ulong)duration));
            return Element(BlockGroupId, Concat(parts.ToArray()), sizeWidth);
        }

        public static byte[] Concat(params byte[][] parts)
        {
            var total = 0;
            foreach (var part in parts)
                total += part.Length;
            var result = new byte[total];
            var at = 0;
            foreach (var part in parts)
            {
                Buffer.BlockCopy(part, 0, result, at, part.Length);
                at += part.Length;
            }
            return result;
        }

        /// A real zlib stream (header, deflate data, Adler-32).
        public static byte[] Zlib(byte[] data)
        {
            using (var output = new MemoryStream())
            {
                using (var zlib = new ZLibStream(output, CompressionLevel.Optimal, true))
                    zlib.Write(data, 0, data.Length);
                return output.ToArray();
            }
        }

        public static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);
    }

    /// A subtitle block the synthetic file holds, where its element ends in the file and which Cluster holds it.
    internal sealed class ExpectedBlock
    {
        public int Track;
        public long StartMs;
        public long DurationMs;
        public string Text;
        public long EndOffset;
        public int Cluster;

        public string Key => $"#{Track} {StartMs}+{DurationMs} {Text}";
    }

    /// A made-up Matroska file: video, audio, two ASS tracks (one zlib, one header-stripped), a bitmap track and an SRT
    /// track, with large video blocks around the subtitle BlockGroups, known- and unknown-size Clusters, Cues and Tags.
    internal sealed class SyntheticMkv
    {
        public const string AssHeader =
            "[Script Info]\r\n; Made-up sample for tests\r\nScriptType: v4.00+\r\nPlayResX: 640\r\nPlayResY: 360\r\n\r\n" +
            "[V4+ Styles]\r\nFormat: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, " +
            "Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding\r\n" +
            "Style: Default,Sans,24,&H00FFFFFF,&H000000FF,&H00000000,&H64000000,0,0,0,0,100,100,0,0,1,2,1,2,20,20,20,1\r\n" +
            "Style: Sign,Sans,18,&H00FFFF00,&H000000FF,&H00101010,&H00000000,1,0,0,0,100,100,0,0,1,1,0,8,10,10,10,1\r\n\r\n" +
            "[Events]\r\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\r\n";

        /// The header-stripped track stores each payload without this prefix (all its ReadOrders start with 1).
        public const string StrippedPrefix = "1";

        // TimestampScale 100 000 ns: one tick is 0.1 ms.
        public const long Scale = 100000;

        public byte[] Bytes;
        public readonly List<long> ClusterStarts = new List<long>();
        public readonly List<long> ClusterEnds = new List<long>();
        public readonly List<ExpectedBlock> Expected = new List<ExpectedBlock>();
        /// Offsets of the made-up Cluster IDs planted inside video payloads.
        public readonly List<long> FakeClusterIds = new List<long>();
        public long CuesStart;
        public long VideoBytes;

        private readonly Random random = new Random(7100);
        private readonly bool unknownSizeSegment;

        public SyntheticMkv(bool unknownSizeSegment = false)
        {
            this.unknownSizeSegment = unknownSizeSegment;
            Build();
        }

        public IEnumerable<string> ExpectedKeys(Func<ExpectedBlock, bool> filter = null)
        {
            foreach (var block in Expected)
                if (filter == null || filter(block))
                    yield return block.Key;
        }

        private sealed class Item
        {
            public byte[] Bytes;
            public ExpectedBlock Sub;
        }

        private sealed class ClusterSpec
        {
            public long Timestamp;
            public bool UnknownSize;
            public bool Crc;
            public int SizeWidth;
            public readonly List<Item> Items = new List<Item>();
        }

        private void Build()
        {
            var ebml = MkvWriter.Master(MkvWriter.EbmlHeader, MkvWriter.Text(MkvWriter.DocType, "matroska"));
            var segmentChildren = new List<byte[]>
            {
                MkvWriter.Master(MkvWriter.SeekHead, MkvWriter.Element(MkvWriter.Void, new byte[20])),
                MkvWriter.Element(MkvWriter.Void, new byte[30]),
                MkvWriter.Master(MkvWriter.Info, MkvWriter.UInt(MkvWriter.TimestampScale, Scale), MkvWriter.Text(MkvWriter.MuxingApp, "test-writer")),
                TracksElement(),
            };
            var clusters = Clusters();
            var prefixLength = ebml.Length + 4 + 8;
            long at = prefixLength;
            foreach (var child in segmentChildren)
                at += child.Length;
            var clusterBytes = new List<byte[]>();
            for (var c = 0; c < clusters.Count; c++)
            {
                var spec = clusters[c];
                var bodyParts = new List<byte[]>();
                if (spec.Crc)
                    bodyParts.Add(MkvWriter.Element(MkvWriter.Crc32, new byte[] { 1, 2, 3, 4 }));
                bodyParts.Add(MkvWriter.UInt(MkvWriter.Timestamp, (ulong)spec.Timestamp));
                var itemOffsets = new List<long>();
                long bodyLength = 0;
                foreach (var part in bodyParts)
                    bodyLength += part.Length;
                foreach (var item in spec.Items)
                {
                    itemOffsets.Add(bodyLength);
                    bodyParts.Add(item.Bytes);
                    bodyLength += item.Bytes.Length;
                }
                var body = MkvWriter.Concat(bodyParts.ToArray());
                var header = MkvWriter.Concat(MkvWriter.Id(MkvWriter.Cluster), MkvWriter.Size(spec.UnknownSize ? -1 : body.Length, spec.SizeWidth));
                ClusterStarts.Add(at);
                for (var k = 0; k < spec.Items.Count; k++)
                {
                    var item = spec.Items[k];
                    var itemStart = at + header.Length + itemOffsets[k];
                    if (item.Sub != null)
                    {
                        item.Sub.EndOffset = itemStart + item.Bytes.Length;
                        item.Sub.Cluster = c;
                    }
                    PlantedOffsets(item, itemStart);
                }
                var bytes = MkvWriter.Concat(header, body);
                clusterBytes.Add(bytes);
                at += bytes.Length;
                ClusterEnds.Add(at);
            }
            CuesStart = at;
            var tail = new[]
            {
                MkvWriter.Master(MkvWriter.Cues, MkvWriter.Master(MkvWriter.CuePoint, MkvWriter.UInt(MkvWriter.CueTime, 0)),
                    MkvWriter.Master(MkvWriter.CuePoint, MkvWriter.UInt(MkvWriter.CueTime, 30000))),
                MkvWriter.Master(MkvWriter.Tags, MkvWriter.Element(0x7373, Random(40))),
            };
            var segmentBody = new List<byte[]>(segmentChildren);
            segmentBody.AddRange(clusterBytes);
            segmentBody.AddRange(tail);
            var segmentPayload = MkvWriter.Concat(segmentBody.ToArray());
            var segmentHeader = MkvWriter.Concat(MkvWriter.Id(MkvWriter.Segment),
                unknownSizeSegment ? MkvWriter.Size(-1) : MkvWriter.Size(segmentPayload.Length, 8));
            Bytes = MkvWriter.Concat(ebml, segmentHeader, segmentPayload);
            ResolveUnknownDurations();
        }

        private readonly Dictionary<Item, List<int>> planted = new Dictionary<Item, List<int>>();

        private void PlantedOffsets(Item item, long itemStart)
        {
            if (planted.TryGetValue(item, out var offsets))
                foreach (var offset in offsets)
                    FakeClusterIds.Add(itemStart + offset);
        }

        private byte[] TracksElement()
        {
            var zlibScope = MkvWriter.Master(MkvWriter.ContentEncodings, MkvWriter.Master(MkvWriter.ContentEncoding,
                MkvWriter.UInt(MkvWriter.ContentEncodingOrder, 0), MkvWriter.UInt(MkvWriter.ContentEncodingScope, 3),
                MkvWriter.UInt(MkvWriter.ContentEncodingType, 0),
                MkvWriter.Master(MkvWriter.ContentCompression, MkvWriter.UInt(MkvWriter.ContentCompAlgo, 0))));
            var stripping = MkvWriter.Master(MkvWriter.ContentEncodings, MkvWriter.Master(MkvWriter.ContentEncoding,
                MkvWriter.Master(MkvWriter.ContentCompression, MkvWriter.UInt(MkvWriter.ContentCompAlgo, 3),
                    MkvWriter.Element(MkvWriter.ContentCompSettings, MkvWriter.Utf8(StrippedPrefix)))));
            return MkvWriter.Master(MkvWriter.Tracks,
                MkvWriter.Master(MkvWriter.TrackEntry, MkvWriter.UInt(MkvWriter.TrackNumber, 1), MkvWriter.UInt(MkvWriter.TrackType, 1),
                    MkvWriter.Text(MkvWriter.CodecId, "V_MPEG4/ISO/AVC"), MkvWriter.Element(MkvWriter.CodecPrivate, Random(40))),
                MkvWriter.Master(MkvWriter.TrackEntry, MkvWriter.UInt(MkvWriter.TrackNumber, 3), MkvWriter.UInt(MkvWriter.TrackType, 0x11),
                    MkvWriter.Text(MkvWriter.CodecId, "S_TEXT/ASS"), MkvWriter.Text(MkvWriter.Language, "eng"),
                    MkvWriter.Text(MkvWriter.Name, "Full"), MkvWriter.UInt(MkvWriter.FlagDefault, 1),
                    MkvWriter.Element(MkvWriter.CodecPrivate, MkvWriter.Zlib(MkvWriter.Utf8(AssHeader))), zlibScope),
                MkvWriter.Master(MkvWriter.TrackEntry, MkvWriter.UInt(MkvWriter.TrackNumber, 2), MkvWriter.UInt(MkvWriter.TrackType, 2),
                    MkvWriter.Text(MkvWriter.CodecId, "A_AAC"), MkvWriter.Text(MkvWriter.Language, "eng")),
                MkvWriter.Master(MkvWriter.TrackEntry, MkvWriter.UInt(MkvWriter.TrackNumber, 4), MkvWriter.UInt(MkvWriter.TrackType, 0x11),
                    MkvWriter.Text(MkvWriter.CodecId, "S_TEXT/ASS"), MkvWriter.Text(MkvWriter.Language, "fre"),
                    MkvWriter.Text(MkvWriter.LanguageBcp47, "fr-CA"), MkvWriter.Text(MkvWriter.Name, "Signs"),
                    MkvWriter.UInt(MkvWriter.FlagDefault, 0), MkvWriter.UInt(MkvWriter.FlagForced, 1),
                    MkvWriter.Element(MkvWriter.CodecPrivate, MkvWriter.Utf8(AssHeader)), stripping),
                MkvWriter.Master(MkvWriter.TrackEntry, MkvWriter.UInt(MkvWriter.TrackNumber, 6), MkvWriter.UInt(MkvWriter.TrackType, 0x11),
                    MkvWriter.Text(MkvWriter.CodecId, "S_HDMV/PGS"), MkvWriter.Text(MkvWriter.Language, "ger"),
                    MkvWriter.UInt(MkvWriter.FlagDefault, 0)),
                MkvWriter.Master(MkvWriter.TrackEntry, MkvWriter.UInt(MkvWriter.TrackNumber, 5), MkvWriter.UInt(MkvWriter.TrackType, 0x11),
                    MkvWriter.Text(MkvWriter.CodecId, "S_TEXT/UTF8")));
        }

        private List<ClusterSpec> Clusters()
        {
            var c0 = new ClusterSpec { Timestamp = 0, Crc = true };
            c0.Items.Add(Video(0, 120000, true, plant: new[] { 1000, 50000, 90000 }));
            c0.Items.Add(Ass(3, 0, 5000, 20000, "0,0,Default,,0,0,0,,{\\i1}Made-up{\\i0} line one"));
            for (var k = 0; k < 5; k++)
                c0.Items.Add(Audio((short)(k * 2000)));
            c0.Items.Add(Ass(4, 0, 8000, 15000,
                "10,0,Sign,,0,0,0,,{\\an8\\pos(320,40)\\fs12\\c&HFCFDFF&\\fad(90,0)\\t(90,257,\\3c&H101010&)\\bord2\\shad0\\blur0.6}Lake Road " +
                "{\\c&H00FFFF&}North{\\c} — a made-up sign that runs well past one hundred and ten characters", durationFirst: true));
            c0.Items.Add(Video(1000, 80000, false));
            c0.Items.Add(Srt(0, 12000, 18000, "Primera línea\r\nsegunda línea"));
            c0.Items.Add(new Item { Bytes = MkvWriter.SimpleBlock(6, 12000, Random(2000)) });
            c0.Items.Add(new Item { Bytes = MkvWriter.BlockGroup(1, 2000, Random(60000), referenceBlock: -1) });
            c0.Items.Add(Ass(3, 0, 25000, 10000, "1,0,Default,,0,0,0,,Two lines\\Nat the same time"));
            c0.Items.Add(Ass(3, 0, 25000, 10000, "2,1,Default,,0,0,0,,{\\an8}Top line at the same time"));
            // The last video block before Cluster 1 ends in a Cluster ID: a resync must not swallow the real one after it.
            c0.Items.Add(Video(3000, 30000, false, endWithClusterId: true));

            var c1 = new ClusterSpec { Timestamp = 30000, UnknownSize = true };
            c1.Items.Add(Video(0, 100000, true, plant: new[] { 20000, 60000 }));
            c1.Items.Add(Ass(3, 30000, 1000, 9000, "3,0,Default,,0,0,0,,Cluster one, line one"));
            c1.Items.Add(SrtSimple(30000, 2000, "Sin duración"));
            c1.Items.Add(Audio(3000));
            c1.Items.Add(Srt(30000, 9000, 5000, "Tercera"));
            c1.Items.Add(SrtSimple(30000, 20000, "Cuarta, hasta la siguiente"));
            c1.Items.Add(Video(5000, 70000, false));

            var c2 = new ClusterSpec { Timestamp = 60000, Crc = true, SizeWidth = 8 };
            c2.Items.Add(Ass(3, 60000, -1000, 7000, "4,0,Default,,0,0,0,,Starts before its cluster", sizeWidth: 8));
            c2.Items.Add(Video(0, 90000, true, plant: new[] { 45000 }));
            c2.Items.Add(Ass(4, 60000, 3000, 40000, "11,0,Sign,,0,0,0,,{\\pos(100,300)}Second sign"));
            c2.Items.Add(new Item { Bytes = MkvWriter.Element(MkvWriter.Void, new byte[16]) });
            c2.Items.Add(Ass(3, 60000, 6000, 4000, "5,0,Default,,0,0,0,,Cluster two, line two"));

            var c3 = new ClusterSpec { Timestamp = 90000, UnknownSize = true };
            c3.Items.Add(Video(0, 50000, true));
            c3.Items.Add(Ass(3, 90000, 2000, 12000, "6,0,Default,,0,0,0,,Last cluster"));
            c3.Items.Add(Srt(90000, 30000, 10000, "Quinta"));
            return new List<ClusterSpec> { c0, c1, c2, c3 };
        }

        private Item Video(short relative, int size, bool keyframe, int[] plant = null, bool endWithClusterId = false)
        {
            var payload = Random(size);
            var offsets = new List<int>();
            if (plant != null)
            {
                // Made-up Cluster IDs that fail the check at different steps: a zero size byte, a non-Timestamp child, a
                // CRC-32 followed by a non-Timestamp child.
                var fakes = new[]
                {
                    new byte[] { 0x1F, 0x43, 0xB6, 0x75, 0x00, 0x11 },
                    new byte[] { 0x1F, 0x43, 0xB6, 0x75, 0x84, 0x00, 0x00, 0x00 },
                    new byte[] { 0x1F, 0x43, 0xB6, 0x75, 0x90, 0xBF, 0x84, 1, 2, 3, 4, 0xA3, 0x81, 0x00 },
                    new byte[] { 0x1F, 0x1F, 0x43, 0xB6, 0x75, 0x00 },
                };
                for (var k = 0; k < plant.Length; k++)
                {
                    var fake = fakes[(k + plant[k]) % fakes.Length];
                    Buffer.BlockCopy(fake, 0, payload, plant[k], fake.Length);
                    offsets.Add(plant[k]);
                }
            }
            if (endWithClusterId)
                Buffer.BlockCopy(new byte[] { 0x1F, 0x43, 0xB6, 0x75 }, 0, payload, size - 4, 4);
            VideoBytes += size;
            var bytes = MkvWriter.SimpleBlock(1, relative, payload, keyframe ? (byte)0x80 : (byte)0x00);
            var item = new Item { Bytes = bytes };
            // The payload starts after the SimpleBlock header: ID, size vint, track vint, timecode and flags.
            var payloadStart = bytes.Length - size;
            if (offsets.Count > 0)
                planted[item] = offsets.ConvertAll(o => o + payloadStart);
            return item;
        }

        private Item Audio(short relative) => new Item { Bytes = MkvWriter.SimpleBlock(2, relative, Random(400)) };

        private Item Ass(int track, long clusterTicks, short relative, long durationTicks, string text, bool durationFirst = false, int sizeWidth = 0)
        {
            var raw = MkvWriter.Utf8(text);
            byte[] stored;
            if (track == 3)
                stored = MkvWriter.Zlib(raw);
            else
            {
                if (!text.StartsWith(StrippedPrefix, StringComparison.Ordinal))
                    throw new InvalidOperationException("Header-stripped payloads must start with the prefix.");
                stored = MkvWriter.Utf8(text.Substring(StrippedPrefix.Length));
            }
            return new Item
            {
                Bytes = MkvWriter.BlockGroup(track, relative, stored, durationTicks, durationFirst, sizeWidth),
                Sub = Expect(track, clusterTicks + relative, durationTicks, text),
            };
        }

        private Item Srt(long clusterTicks, short relative, long durationTicks, string text) => new Item
        {
            Bytes = MkvWriter.BlockGroup(5, relative, MkvWriter.Utf8(text), durationTicks),
            Sub = Expect(5, clusterTicks + relative, durationTicks, text.Replace("\r", "")),
        };

        private Item SrtSimple(long clusterTicks, short relative, string text) => new Item
        {
            Bytes = MkvWriter.SimpleBlock(5, relative, MkvWriter.Utf8(text)),
            Sub = Expect(5, clusterTicks + relative, -1, text),
        };

        private ExpectedBlock Expect(int track, long ticks, long durationTicks, string text)
        {
            var block = new ExpectedBlock { Track = track, StartMs = ticks * Scale / 1000000, DurationMs = durationTicks < 0 ? -1 : durationTicks * Scale / 1000000, Text = text };
            Expected.Add(block);
            return block;
        }

        /// A block without a duration lasts until the next block of its track starts, at most 10 s.
        private void ResolveUnknownDurations()
        {
            Expected.Sort((a, b) => a.Track != b.Track ? a.Track.CompareTo(b.Track) : a.StartMs.CompareTo(b.StartMs));
            for (var k = 0; k < Expected.Count; k++)
            {
                var block = Expected[k];
                if (block.DurationMs >= 0)
                    continue;
                var end = block.StartMs + 10000;
                for (var j = k + 1; j < Expected.Count; j++)
                    if (Expected[j].Track == block.Track && Expected[j].StartMs > block.StartMs)
                    {
                        end = Math.Min(end, Expected[j].StartMs);
                        break;
                    }
                block.DurationMs = end - block.StartMs;
            }
        }

        private byte[] Random(int size)
        {
            var bytes = new byte[size];
            random.NextBytes(bytes);
            return bytes;
        }
    }
}
