using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Ru7100.Core.Playback.Matroska
{
    /// EBML element IDs and variable-length integers used by the subtitle scanner.
    internal static class Ebml
    {
        public const uint EbmlHeader = 0x1A45DFA3;
        public const uint Segment = 0x18538067;
        public const uint SeekHead = 0x114D9B74;
        public const uint Info = 0x1549A966;
        public const uint Tracks = 0x1654AE6B;
        public const uint Cluster = 0x1F43B675;
        public const uint Cues = 0x1C53BB6B;
        public const uint Chapters = 0x1043A770;
        public const uint Tags = 0x1254C367;
        public const uint Attachments = 0x1941A469;
        public const uint Void = 0xEC;
        public const uint Crc32 = 0xBF;

        public const uint TimestampScale = 0x2AD7B1;

        public const uint Timestamp = 0xE7;
        public const uint SilentTracks = 0x5854;
        public const uint Position = 0xA7;
        public const uint PrevSize = 0xAB;
        public const uint SimpleBlock = 0xA3;
        public const uint BlockGroup = 0xA0;
        public const uint EncryptedBlock = 0xAF;
        public const uint Block = 0xA1;
        public const uint BlockDuration = 0x9B;

        public const uint TrackEntry = 0xAE;
        public const uint TrackNumber = 0xD7;
        public const uint TrackType = 0x83;
        public const uint CodecId = 0x86;
        public const uint CodecPrivate = 0x63A2;
        public const uint Language = 0x22B59C;
        public const uint LanguageBcp47 = 0x22B59D;
        public const uint Name = 0x536E;
        public const uint FlagDefault = 0x88;
        public const uint FlagForced = 0x55AA;
        public const uint ContentEncodings = 0x6D80;
        public const uint ContentEncoding = 0x6240;
        public const uint ContentEncodingOrder = 0x5031;
        public const uint ContentEncodingScope = 0x5032;
        public const uint ContentEncodingType = 0x5033;
        public const uint ContentCompression = 0x5034;
        public const uint ContentEncryption = 0x5035;
        public const uint ContentCompAlgo = 0x4254;
        public const uint ContentCompSettings = 0x4255;

        public const int TrackTypeSubtitle = 0x11;

        /// Bytes in an element ID from its first byte; 0 when the byte cannot start one.
        public static int IdLength(byte first) =>
            first >= 0x80 ? 1 : first >= 0x40 ? 2 : first >= 0x20 ? 3 : first >= 0x10 ? 4 : 0;

        /// Bytes in a size or track-number vint from its first byte; 0 for the invalid 0x00.
        public static int VintLength(byte first)
        {
            if (first == 0)
                return 0;
            var length = 1;
            for (var mask = 0x80; (first & mask) == 0; mask >>= 1)
                length++;
            return length;
        }

        /// A vint's value with its length marker removed; -1 when every value bit is set (unknown size).
        public static long VintValue(byte[] bytes, int offset, int length)
        {
            long value = bytes[offset] & (0xFF >> length);
            var allOnes = value == (0xFF >> length);
            for (var k = 1; k < length; k++)
            {
                var b = bytes[offset + k];
                allOnes &= b == 0xFF;
                value = (value << 8) | b;
            }
            return allOnes ? -1 : value;
        }

        public static uint IdValue(byte[] bytes, int offset, int length)
        {
            uint id = 0;
            for (var k = 0; k < length; k++)
                id = (id << 8) | bytes[offset + k];
            return id;
        }

        public static ulong UInt(byte[] bytes, int offset, int length)
        {
            ulong value = 0;
            for (var k = 0; k < length && k < 8; k++)
                value = (value << 8) | bytes[offset + k];
            return value;
        }

        /// Top-level children of a Segment; an unknown-size Cluster ends at any of these.
        public static bool IsSegmentChild(uint id) =>
            id == Cluster || id == SeekHead || id == Info || id == Tracks || id == Cues || id == Chapters || id == Tags || id == Attachments;

        /// Reads one element header from a buffered element; false when it is malformed or overruns end.
        public static bool ReadHeader(byte[] bytes, ref int position, int end, out uint id, out int size)
        {
            id = 0;
            size = 0;
            if (position >= end)
                return false;
            var idLength = IdLength(bytes[position]);
            if (idLength == 0 || position + idLength >= end)
                return false;
            id = IdValue(bytes, position, idLength);
            position += idLength;
            var sizeLength = VintLength(bytes[position]);
            if (sizeLength == 0 || position + sizeLength > end)
                return false;
            var value = VintValue(bytes, position, sizeLength);
            position += sizeLength;
            if (value < 0)
                value = end - position;
            if (value > end - position)
                return false;
            size = (int)value;
            return true;
        }

        /// A string element: UTF-8 up to the first NUL.
        public static string Text(byte[] bytes, int offset, int length)
        {
            var stop = Array.IndexOf(bytes, (byte)0, offset, length);
            if (stop >= 0)
                length = stop - offset;
            return Encoding.UTF8.GetString(bytes, offset, length);
        }
    }

    /// The ContentEncodings of one track for one scope (frames or CodecPrivate): zlib and header stripping.
    internal sealed class ContentDecoder
    {
        private const int ScopeFrames = 1;
        private const int ScopePrivate = 2;
        // Decode order: highest ContentEncodingOrder first. Null settings mean zlib; otherwise the bytes to prepend.
        private readonly byte[][] steps;

        private ContentDecoder(byte[][] steps, bool supported)
        {
            this.steps = steps;
            Supported = supported;
        }

        /// False when an encoding in this scope is encryption or a compression other than zlib or header stripping.
        public bool Supported { get; }

        public static ContentDecoder ForFrames(List<ContentEncodingInfo> encodings) => For(encodings, ScopeFrames);
        public static ContentDecoder ForPrivate(List<ContentEncodingInfo> encodings) => For(encodings, ScopePrivate);

        private static ContentDecoder For(List<ContentEncodingInfo> encodings, int scope)
        {
            if (encodings == null || encodings.Count == 0)
                return null;
            var applicable = new List<ContentEncodingInfo>();
            foreach (var encoding in encodings)
                if ((encoding.Scope & (ulong)scope) != 0)
                    applicable.Add(encoding);
            if (applicable.Count == 0)
                return null;
            applicable.Sort((a, b) => b.Order.CompareTo(a.Order));
            var steps = new byte[applicable.Count][];
            var supported = true;
            for (var k = 0; k < applicable.Count; k++)
            {
                var encoding = applicable[k];
                if (encoding.Type != 0 || encoding.Encrypted)
                    supported = false;
                else if (encoding.Algorithm == 3)
                    steps[k] = encoding.Settings ?? Array.Empty<byte>();
                else if (encoding.Algorithm != 0)
                    supported = false;
            }
            return new ContentDecoder(steps, supported);
        }

        /// Undoes the encodings; null when unsupported, malformed or larger than maxBytes.
        public byte[] Decode(byte[] data, int offset, int count, int maxBytes)
        {
            if (!Supported)
                return null;
            byte[] current = null;
            var currentOffset = offset;
            var currentCount = count;
            foreach (var prefix in steps)
            {
                var source = current ?? data;
                byte[] next;
                if (prefix == null)
                {
                    next = Inflate(source, currentOffset, currentCount, maxBytes);
                    if (next == null)
                        return null;
                }
                else
                {
                    if (prefix.Length + currentCount > maxBytes)
                        return null;
                    next = new byte[prefix.Length + currentCount];
                    Buffer.BlockCopy(prefix, 0, next, 0, prefix.Length);
                    Buffer.BlockCopy(source, currentOffset, next, prefix.Length, currentCount);
                }
                current = next;
                currentOffset = 0;
                currentCount = next.Length;
            }
            if (current == null)
            {
                current = new byte[count];
                Buffer.BlockCopy(data, offset, current, 0, count);
            }
            return current;
        }

        /// A zlib stream (2-byte header, deflate data, Adler-32) inflated with DeflateStream; null when malformed or too large.
        internal static byte[] Inflate(byte[] data, int offset, int count, int maxBytes)
        {
            if (count < 2)
                return null;
            int cmf = data[offset], flg = data[offset + 1];
            if ((cmf & 0x0F) != 8 || ((cmf << 8) | flg) % 31 != 0 || (flg & 0x20) != 0)
                return null;
            try
            {
                using (var input = new MemoryStream(data, offset + 2, count - 2, false))
                using (var deflate = new DeflateStream(input, CompressionMode.Decompress))
                using (var output = new MemoryStream())
                {
                    var chunk = new byte[4096];
                    int read;
                    while ((read = deflate.Read(chunk, 0, chunk.Length)) > 0)
                    {
                        if (output.Length + read > maxBytes)
                            return null;
                        output.Write(chunk, 0, read);
                    }
                    return output.ToArray();
                }
            }
            catch (InvalidDataException) { return null; }
            catch (IOException) { return null; }
        }
    }

    internal sealed class ContentEncodingInfo
    {
        public ulong Order;
        public ulong Scope = 1;
        public ulong Type;
        public ulong Algorithm;
        public byte[] Settings;
        public bool Encrypted;
    }

    /// One TrackEntry as read from a buffered Tracks element.
    internal sealed class TrackEntryInfo
    {
        public long Number;
        public int Type;
        public string CodecId = "";
        public byte[] CodecPrivate;
        public string Language = "eng";
        public string LanguageBcp47;
        public string Name;
        public bool FlagDefault = true;
        public bool FlagForced;
        public List<ContentEncodingInfo> Encodings;

        public bool IsSubtitle => Type == Ebml.TrackTypeSubtitle || (Type == 0 && CodecId.StartsWith("S_", StringComparison.Ordinal));
        public bool IsText => MatroskaSubtitleTrack.IsAssCodec(CodecId) || CodecId.StartsWith("S_TEXT/", StringComparison.Ordinal);
    }

    /// Reads Info and Tracks once they are buffered whole.
    internal static class MatroskaHeader
    {
        /// TimestampScale in nanoseconds, or 0 when Info does not carry one.
        public static long ReadTimestampScale(byte[] bytes, int length)
        {
            var position = 0;
            while (position < length)
            {
                if (!Ebml.ReadHeader(bytes, ref position, length, out var id, out var size))
                    return 0;
                if (id == Ebml.TimestampScale && size <= 8)
                    return (long)Ebml.UInt(bytes, position, size);
                position += size;
            }
            return 0;
        }

        /// Every TrackEntry in file order; null when the element is malformed.
        public static List<TrackEntryInfo> ReadTracks(byte[] bytes, int length, int maxCodecPrivate)
        {
            var tracks = new List<TrackEntryInfo>();
            var position = 0;
            while (position < length)
            {
                if (!Ebml.ReadHeader(bytes, ref position, length, out var id, out var size))
                    return null;
                if (id == Ebml.TrackEntry)
                {
                    var track = ReadTrackEntry(bytes, position, position + size, maxCodecPrivate);
                    if (track == null)
                        return null;
                    tracks.Add(track);
                }
                position += size;
            }
            return tracks;
        }

        private static TrackEntryInfo ReadTrackEntry(byte[] bytes, int position, int end, int maxCodecPrivate)
        {
            var track = new TrackEntryInfo();
            while (position < end)
            {
                if (!Ebml.ReadHeader(bytes, ref position, end, out var id, out var size))
                    return null;
                switch (id)
                {
                    case Ebml.TrackNumber: track.Number = (long)Math.Min(Ebml.UInt(bytes, position, size), long.MaxValue); break;
                    case Ebml.TrackType: track.Type = (int)Ebml.UInt(bytes, position, size); break;
                    case Ebml.CodecId: track.CodecId = Ebml.Text(bytes, position, size); break;
                    case Ebml.Language: track.Language = Ebml.Text(bytes, position, size); break;
                    case Ebml.LanguageBcp47: track.LanguageBcp47 = Ebml.Text(bytes, position, size); break;
                    case Ebml.Name: track.Name = Ebml.Text(bytes, position, size); break;
                    case Ebml.FlagDefault: track.FlagDefault = Ebml.UInt(bytes, position, size) != 0; break;
                    case Ebml.FlagForced: track.FlagForced = Ebml.UInt(bytes, position, size) != 0; break;
                    case Ebml.CodecPrivate:
                        if (size <= maxCodecPrivate)
                        {
                            track.CodecPrivate = new byte[size];
                            Buffer.BlockCopy(bytes, position, track.CodecPrivate, 0, size);
                        }
                        break;
                    case Ebml.ContentEncodings:
                        track.Encodings = ReadEncodings(bytes, position, position + size);
                        if (track.Encodings == null)
                            return null;
                        break;
                }
                position += size;
            }
            return track;
        }

        private static List<ContentEncodingInfo> ReadEncodings(byte[] bytes, int position, int end)
        {
            var encodings = new List<ContentEncodingInfo>();
            while (position < end)
            {
                if (!Ebml.ReadHeader(bytes, ref position, end, out var id, out var size))
                    return null;
                if (id == Ebml.ContentEncoding)
                {
                    var encoding = new ContentEncodingInfo();
                    var p = position;
                    var stop = position + size;
                    while (p < stop)
                    {
                        if (!Ebml.ReadHeader(bytes, ref p, stop, out var child, out var childSize))
                            return null;
                        switch (child)
                        {
                            case Ebml.ContentEncodingOrder: encoding.Order = Ebml.UInt(bytes, p, childSize); break;
                            case Ebml.ContentEncodingScope: encoding.Scope = Ebml.UInt(bytes, p, childSize); break;
                            case Ebml.ContentEncodingType: encoding.Type = Ebml.UInt(bytes, p, childSize); break;
                            case Ebml.ContentEncryption: encoding.Encrypted = true; break;
                            case Ebml.ContentCompression:
                                var q = p;
                                var compressionEnd = p + childSize;
                                while (q < compressionEnd)
                                {
                                    if (!Ebml.ReadHeader(bytes, ref q, compressionEnd, out var leaf, out var leafSize))
                                        return null;
                                    if (leaf == Ebml.ContentCompAlgo)
                                        encoding.Algorithm = Ebml.UInt(bytes, q, leafSize);
                                    else if (leaf == Ebml.ContentCompSettings)
                                    {
                                        encoding.Settings = new byte[leafSize];
                                        Buffer.BlockCopy(bytes, q, encoding.Settings, 0, leafSize);
                                    }
                                    q += leafSize;
                                }
                                break;
                        }
                        p += childSize;
                    }
                    encodings.Add(encoding);
                }
                position += size;
            }
            return encodings;
        }

        /// UTF-8 text with a leading BOM, trailing NULs and every carriage return removed.
        public static string CleanText(byte[] bytes, int offset, int count)
        {
            while (count > 0 && bytes[offset + count - 1] == 0)
                count--;
            if (count >= 3 && bytes[offset] == 0xEF && bytes[offset + 1] == 0xBB && bytes[offset + 2] == 0xBF)
            {
                offset += 3;
                count -= 3;
            }
            var text = Encoding.UTF8.GetString(bytes, offset, count);
            return text.IndexOf('\r') >= 0 ? text.Replace("\r", "") : text;
        }
    }
}
