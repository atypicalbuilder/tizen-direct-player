using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading;

namespace Ru7100.Core.Ui
{
    /// Opaque area of a picture, in source pixels.
    public struct PixelRect
    {
        public int X, Y, W, H;
        public PixelRect(int x, int y, int w, int h) { X = x; Y = y; W = w; H = h; }
        public override string ToString() => X + "," + Y + " " + W + "x" + H;
    }

    /// Logos ("Contain" images) come padded: Cinemeta's metahub serves every logo on a fixed 800x310 transparent canvas
    /// with the artwork centred, so a bottom-left fit still leaves a gap under and beside it. Renderers fit the opaque
    /// part of the picture instead. The TV painter reads it from the cached PNG with OpaqueBounds; the browser preview
    /// does the same scan on a canvas (UiHtml.TrimScript). Both place the picture with Fit.
    public static class ImageTrim
    {
        /// Alpha at or below this counts as transparent (soft shadows and anti-aliasing fringes).
        public const int AlphaThreshold = 16;

        private const int BoundsCacheLimit = 512;
        private const int MaxPooledRgbaBytes = 2 * 1024 * 1024;
        private const int MaxPooledBuffers = 2;

        private struct CachedBounds
        {
            public long Length;
            public long LastWriteTicks;
            public PixelRect? Bounds;
        }

        private static readonly ConcurrentDictionary<string, CachedBounds> boundsCache =
            new ConcurrentDictionary<string, CachedBounds>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, Lazy<string>> inFlightFits =
            new ConcurrentDictionary<string, Lazy<string>>(StringComparer.Ordinal);
        /// Caps concurrent CPU-heavy PNG decode/encode work so scrolling into a row never saturates the TV's cores.
        private static readonly SemaphoreSlim DecodeGate = new SemaphoreSlim(2, 2);

        // Small WeakReference buffer pool: reuses ~1 MB RGBA decode buffers across logos (eliminating repeated LOH
        // allocations and Gen2 GC pauses while scrolling) while letting low-memory/background GC reclaim them.
        private static readonly object poolGate = new object();
        private static readonly WeakReference<byte[]>[] rgbaPool = new WeakReference<byte[]>[MaxPooledBuffers];
        private static readonly ConcurrentBag<byte[]> chunkScratchPool = new ConcurrentBag<byte[]>();

        private static byte[] RentRgbaBuffer(int requiredBytes)
        {
            if (requiredBytes <= MaxPooledRgbaBytes)
            {
                lock (poolGate)
                {
                    int bestIndex = -1;
                    byte[] best = null;
                    for (var i = 0; i < rgbaPool.Length; i++)
                    {
                        var slot = rgbaPool[i];
                        if (slot == null) continue;
                        if (!slot.TryGetTarget(out var candidate))
                        {
                            rgbaPool[i] = null;
                            continue;
                        }
                        if (candidate.Length >= requiredBytes && (best == null || candidate.Length < best.Length))
                        {
                            best = candidate;
                            bestIndex = i;
                        }
                    }
                    if (bestIndex >= 0)
                    {
                        rgbaPool[bestIndex] = null;
                        return best;
                    }
                }
            }
            return new byte[requiredBytes];
        }

        private static void ReturnRgbaBuffer(byte[] buffer)
        {
            if (buffer == null || buffer.Length > MaxPooledRgbaBytes)
                return;
            lock (poolGate)
            {
                for (var i = 0; i < rgbaPool.Length; i++)
                {
                    if (rgbaPool[i] == null || !rgbaPool[i].TryGetTarget(out _))
                    {
                        rgbaPool[i] = new WeakReference<byte[]>(buffer);
                        return;
                    }
                }
            }
        }

        private static byte[] RentScratch() => chunkScratchPool.TryTake(out var buf) ? buf : new byte[16384];

        private static void ReturnScratch(byte[] buffer)
        {
            if (buffer != null && chunkScratchPool.Count < 4)
                chunkScratchPool.Add(buffer);
        }

        /// Opaque bounds of a PNG file, or null when it has no alpha channel, nothing to trim, or a layout this reader
        /// does not handle (interlaced, 16-bit). Never throws.
        public static PixelRect? OpaqueBounds(string path)
        {
            if (string.IsNullOrEmpty(path))
                return null;
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists)
                    return null;
                var len = info.Length;
                var ticks = info.LastWriteTimeUtc.Ticks;
                if (boundsCache.TryGetValue(path, out var hit) && hit.Length == len && hit.LastWriteTicks == ticks)
                    return hit.Bounds;
                PixelRect? result;
                DecodeGate.Wait();
                try
                {
                    if (boundsCache.TryGetValue(path, out hit) && hit.Length == len && hit.LastWriteTicks == ticks)
                        return hit.Bounds;
                    using (var stream = File.OpenRead(path))
                        result = Scan(stream);
                }
                finally
                {
                    DecodeGate.Release();
                }
                CacheBounds(path, len, ticks, result);
                return result;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static void CacheBounds(string path, long length, long lastWriteTicks, PixelRect? bounds)
        {
            if (boundsCache.Count >= BoundsCacheLimit)
                boundsCache.Clear();
            boundsCache[path] = new CachedBounds { Length = length, LastWriteTicks = lastWriteTicks, Bounds = bounds };
        }

        public static PixelRect? OpaqueBounds(Stream stream)
        {
            try { return Scan(stream); }
            catch (Exception) { return null; }
        }

        private static bool ReadExact(Stream stream, byte[] buffer, int count)
        {
            var offset = 0;
            while (offset < count)
            {
                var n = stream.Read(buffer, offset, count - offset);
                if (n <= 0) return false;
                offset += n;
            }
            return true;
        }

        private static bool SkipBytes(Stream stream, int count, byte[] scratch)
        {
            if (count <= 0) return true;
            if (stream.CanSeek)
            {
                stream.Seek(count, SeekOrigin.Current);
                return true;
            }
            var remaining = count;
            while (remaining > 0)
            {
                var n = stream.Read(scratch, 0, Math.Min(remaining, scratch.Length));
                if (n <= 0) return false;
                remaining -= n;
            }
            return true;
        }

        private static bool CopyExact(Stream stream, MemoryStream destination, int count, byte[] scratch)
        {
            var remaining = count;
            while (remaining > 0)
            {
                var n = stream.Read(scratch, 0, Math.Min(remaining, scratch.Length));
                if (n <= 0) return false;
                destination.Write(scratch, 0, n);
                remaining -= n;
            }
            return true;
        }

        private static bool ChunkIs(byte[] header, byte a, byte b, byte c, byte d) =>
            header[4] == a && header[5] == b && header[6] == c && header[7] == d;

        private static PixelRect? Scan(Stream stream)
        {
            var scratch = RentScratch();
            try
            {
                if (!ReadExact(stream, scratch, 8) || scratch[0] != 0x89 || scratch[1] != (byte)'P' || scratch[2] != (byte)'N' || scratch[3] != (byte)'G')
                    return null;
                int width = 0, height = 0, depth = 0, colorType = 0, interlace = 0;
                byte[] paletteAlpha = null;
                using (var idat = new MemoryStream())
                {
                    var header = new byte[8];
                    while (ReadExact(stream, header, 8))
                    {
                        var length = (header[0] << 24) | (header[1] << 16) | (header[2] << 8) | header[3];
                        if (length < 0 || length > int.MaxValue - 4) return null;
                        if (ChunkIs(header, (byte)'I', (byte)'H', (byte)'D', (byte)'R'))
                        {
                            if (length < 13 || !ReadExact(stream, scratch, Math.Min(length, scratch.Length))) return null;
                            width = (scratch[0] << 24) | (scratch[1] << 16) | (scratch[2] << 8) | scratch[3];
                            height = (scratch[4] << 24) | (scratch[5] << 16) | (scratch[6] << 8) | scratch[7];
                            depth = scratch[8];
                            colorType = scratch[9];
                            interlace = scratch[12];
                            if (length > scratch.Length && !SkipBytes(stream, length - scratch.Length, scratch)) return null;
                            if (!SkipBytes(stream, 4, scratch)) return null;
                        }
                        else if (ChunkIs(header, (byte)'t', (byte)'R', (byte)'N', (byte)'S'))
                        {
                            paletteAlpha = new byte[length];
                            if (!ReadExact(stream, paletteAlpha, length) || !SkipBytes(stream, 4, scratch)) return null;
                        }
                        else if (ChunkIs(header, (byte)'I', (byte)'D', (byte)'A', (byte)'T'))
                        {
                            if (!CopyExact(stream, idat, length, scratch) || !SkipBytes(stream, 4, scratch)) return null;
                        }
                        else if (ChunkIs(header, (byte)'I', (byte)'E', (byte)'N', (byte)'D'))
                        {
                            break;
                        }
                        else
                        {
                            if (!SkipBytes(stream, length + 4, scratch)) return null;
                        }
                    }
                    // RGBA (6), grey + alpha (4) and palette with transparency (3) at 8 bits; anything else is left untrimmed.
                    int channels;
                    switch (colorType)
                    {
                        case 6: channels = 4; break;
                        case 4: channels = 2; break;
                        case 3: channels = 1; break;
                        default: return null;
                    }
                    if (depth != 8 || interlace != 0 || width <= 0 || height <= 0 || idat.Length < 2 || (colorType == 3 && paletteAlpha == null))
                        return null;

                    idat.Position = 2;   // zlib header; DeflateStream reads the raw stream
                    var stride = width * channels;
                    var previous = new byte[stride];
                    var current = new byte[stride];
                    int minX = width, minY = height, maxX = -1, maxY = -1;
                    using (var inflate = new DeflateStream(idat, CompressionMode.Decompress))
                    {
                        for (var y = 0; y < height; y++)
                        {
                            var filter = inflate.ReadByte();
                            if (filter < 0) return null;
                            ReadFully(inflate, current);
                            Unfilter(filter, current, previous, channels);
                            if (colorType == 3)
                            {
                                for (var x = 0; x < width; x++)
                                {
                                    var index = current[x];
                                    var alpha = index < paletteAlpha.Length ? paletteAlpha[index] : 255;
                                    if (alpha <= AlphaThreshold) continue;
                                    if (x < minX) minX = x;
                                    if (x > maxX) maxX = x;
                                    if (y < minY) minY = y;
                                    maxY = y;
                                }
                            }
                            else
                            {
                                var alphaOffset = channels - 1;
                                for (var x = 0; x < width; x++)
                                {
                                    if (current[x * channels + alphaOffset] <= AlphaThreshold) continue;
                                    if (x < minX) minX = x;
                                    if (x > maxX) maxX = x;
                                    if (y < minY) minY = y;
                                    maxY = y;
                                }
                            }
                            var swap = previous;
                            previous = current;
                            current = swap;
                        }
                    }
                    if (maxX < 0)
                        return null;   // fully transparent: nothing sensible to fit
                    var bounds = new PixelRect(minX, minY, maxX - minX + 1, maxY - minY + 1);
                    return bounds.W == width && bounds.H == height ? (PixelRect?)null : bounds;
                }
            }
            finally
            {
                ReturnScratch(scratch);
            }
        }

        /// Largest logo a row card draws (its box is about 255x80, a little more when focused).
        public const int CardLogoW = 320, CardLogoH = 120;

        /// A copy of a PNG logo cut to its opaque part and scaled down to fit maxW x maxH, written next to the
        /// original; returns its path, or null when the picture is not a PNG this reader handles or is already that
        /// small. Row cards draw their logo about 255 px wide from an 800x310 file: the toolkit decodes the file it is
        /// given on the main loop, so the card gets a file a twelfth of the size. Call it off the main loop. Never throws.
        public static string FittedCopy(string path, int maxW = CardLogoW, int maxH = CardLogoH)
        {
            if (string.IsNullOrEmpty(path))
                return null;
            try
            {
                var target = path + ".fit" + maxW + "x" + maxH + ".png";
                if (File.Exists(target))
                    return target;
                // Deduplicate concurrent requests for the same fitted logo before taking a decode slot.
                var lazy = inFlightFits.GetOrAdd(target, _ => new Lazy<string>(
                    () => BuildFittedCopy(path, target, maxW, maxH),
                    LazyThreadSafetyMode.ExecutionAndPublication));
                try
                {
                    return lazy.Value;
                }
                finally
                {
                    ((ICollection<KeyValuePair<string, Lazy<string>>>)inFlightFits).Remove(
                        new KeyValuePair<string, Lazy<string>>(target, lazy));
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string BuildFittedCopy(string path, string target, int maxW, int maxH)
        {
            try
            {
                if (File.Exists(target))
                    return target;
                int width, height;
                byte[] rgba = null;
                long sourceLen = -1, sourceTicks = 0;
                DecodeGate.Wait();
                try
                {
                    if (File.Exists(target))
                        return target;
                    var info = new FileInfo(path);
                    if (!info.Exists)
                        return null;
                    sourceLen = info.Length;
                    sourceTicks = info.LastWriteTimeUtc.Ticks;
                    using (var stream = File.OpenRead(path))
                        rgba = Decode(stream, out width, out height);
                    if (rgba == null)
                        return null;
                    int minX = width, minY = height, maxX = -1, maxY = -1;
                    for (var y = 0; y < height; y++)
                    {
                        var rowBase = y * width * 4;
                        for (var x = 0; x < width; x++)
                        {
                            if (rgba[rowBase + x * 4 + 3] > AlphaThreshold)
                            {
                                if (x < minX) minX = x;
                                if (x > maxX) maxX = x;
                                if (y < minY) minY = y;
                                maxY = y;
                            }
                        }
                    }
                    if (maxX < 0)
                    {
                        CacheBounds(path, sourceLen, sourceTicks, null);
                        return null;
                    }
                    int cw = maxX - minX + 1, ch = maxY - minY + 1;
                    CacheBounds(path, sourceLen, sourceTicks, cw == width && ch == height ? (PixelRect?)null : new PixelRect(minX, minY, cw, ch));
                    var scale = Math.Min(1.0, Math.Min((double)maxW / cw, (double)maxH / ch));
                    if (scale >= 1 && cw == width && ch == height)
                        return null;   // nothing to gain
                    int ow = Math.Max(1, (int)Math.Round(cw * scale)), oh = Math.Max(1, (int)Math.Round(ch * scale));
                    var output = new byte[ow * oh * 4];
                    // Box filter over premultiplied colour, so transparent pixels do not darken the edges.
                    for (var oy = 0; oy < oh; oy++)
                    {
                        int y0 = minY + oy * ch / oh, y1 = Math.Max(y0 + 1, minY + (oy + 1) * ch / oh);
                        for (var ox = 0; ox < ow; ox++)
                        {
                            int x0 = minX + ox * cw / ow, x1 = Math.Max(x0 + 1, minX + (ox + 1) * cw / ow);
                            long r = 0, g = 0, b = 0, a = 0;
                            for (var y = y0; y < y1; y++)
                            {
                                var rowStart = y * width;
                                for (var x = x0; x < x1; x++)
                                {
                                    var i = (rowStart + x) * 4;
                                    int alpha = rgba[i + 3];
                                    r += rgba[i] * alpha; g += rgba[i + 1] * alpha; b += rgba[i + 2] * alpha; a += alpha;
                                }
                            }
                            var n = (y1 - y0) * (x1 - x0);
                            var o = (oy * ow + ox) * 4;
                            if (a > 0)
                            {
                                output[o] = (byte)(r / a); output[o + 1] = (byte)(g / a); output[o + 2] = (byte)(b / a);
                                output[o + 3] = (byte)(a / n);
                            }
                        }
                    }
                    var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    File.WriteAllBytes(temp, Png.Encode(ow, oh, output));
                    try
                    {
                        if (File.Exists(target)) File.Delete(temp); else File.Move(temp, target);
                    }
                    catch (IOException)
                    {
                        try { File.Delete(temp); } catch (IOException) { }
                        if (!File.Exists(target)) return null;
                    }
                    return target;
                }
                finally
                {
                    ReturnRgbaBuffer(rgba);
                    DecodeGate.Release();
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// The whole picture as RGBA (rented from the reusable buffer pool; caller must return via ReturnRgbaBuffer),
        /// for the 8-bit PNG layouts Scan handles (RGBA, grey + alpha, palette); else null.
        private static byte[] Decode(Stream stream, out int width, out int height)
        {
            width = height = 0;
            var scratch = RentScratch();
            byte[] rgba = null;
            try
            {
                if (!ReadExact(stream, scratch, 8) || scratch[0] != 0x89 || scratch[1] != (byte)'P' || scratch[2] != (byte)'N' || scratch[3] != (byte)'G')
                    return null;
                int depth = 0, colorType = 0, interlace = 0;
                byte[] palette = null, paletteAlpha = null;
                using (var idat = new MemoryStream())
                {
                    var header = new byte[8];
                    while (ReadExact(stream, header, 8))
                    {
                        var length = (header[0] << 24) | (header[1] << 16) | (header[2] << 8) | header[3];
                        if (length < 0 || length > int.MaxValue - 4) return null;
                        if (ChunkIs(header, (byte)'I', (byte)'H', (byte)'D', (byte)'R'))
                        {
                            if (length < 13 || !ReadExact(stream, scratch, Math.Min(length, scratch.Length))) return null;
                            width = (scratch[0] << 24) | (scratch[1] << 16) | (scratch[2] << 8) | scratch[3];
                            height = (scratch[4] << 24) | (scratch[5] << 16) | (scratch[6] << 8) | scratch[7];
                            depth = scratch[8];
                            colorType = scratch[9];
                            interlace = scratch[12];
                            if (length > scratch.Length && !SkipBytes(stream, length - scratch.Length, scratch)) return null;
                            if (!SkipBytes(stream, 4, scratch)) return null;
                        }
                        else if (ChunkIs(header, (byte)'P', (byte)'L', (byte)'T', (byte)'E'))
                        {
                            palette = new byte[length];
                            if (!ReadExact(stream, palette, length) || !SkipBytes(stream, 4, scratch)) return null;
                        }
                        else if (ChunkIs(header, (byte)'t', (byte)'R', (byte)'N', (byte)'S'))
                        {
                            paletteAlpha = new byte[length];
                            if (!ReadExact(stream, paletteAlpha, length) || !SkipBytes(stream, 4, scratch)) return null;
                        }
                        else if (ChunkIs(header, (byte)'I', (byte)'D', (byte)'A', (byte)'T'))
                        {
                            if (!CopyExact(stream, idat, length, scratch) || !SkipBytes(stream, 4, scratch)) return null;
                        }
                        else if (ChunkIs(header, (byte)'I', (byte)'E', (byte)'N', (byte)'D'))
                        {
                            break;
                        }
                        else
                        {
                            if (!SkipBytes(stream, length + 4, scratch)) return null;
                        }
                    }
                    int channels;
                    switch (colorType)
                    {
                        case 6: channels = 4; break;
                        case 4: channels = 2; break;
                        case 3: channels = 1; break;
                        default: return null;
                    }
                    if (depth != 8 || interlace != 0 || width <= 0 || height <= 0 || idat.Length < 2 || width * (long)height > 4000000 || (colorType == 3 && (palette == null || paletteAlpha == null)))
                        return null;
                    idat.Position = 2;
                    var stride = width * channels;
                    var previous = new byte[stride];
                    var current = new byte[stride];
                    rgba = RentRgbaBuffer(width * height * 4);
                    using (var inflate = new DeflateStream(idat, CompressionMode.Decompress))
                    {
                        for (var y = 0; y < height; y++)
                        {
                            var filter = inflate.ReadByte();
                            if (filter < 0)
                            {
                                ReturnRgbaBuffer(rgba);
                                return null;
                            }
                            ReadFully(inflate, current);
                            Unfilter(filter, current, previous, channels);
                            var o = y * width * 4;
                            if (colorType == 6)
                            {
                                Buffer.BlockCopy(current, 0, rgba, o, stride);
                            }
                            else if (colorType == 4)
                            {
                                for (var x = 0; x < width; x++, o += 4)
                                {
                                    var g = current[x * 2];
                                    rgba[o] = rgba[o + 1] = rgba[o + 2] = g;
                                    rgba[o + 3] = current[x * 2 + 1];
                                }
                            }
                            else
                            {
                                for (var x = 0; x < width; x++, o += 4)
                                {
                                    var index = current[x];
                                    if (index * 3 + 2 >= palette.Length)
                                    {
                                        ReturnRgbaBuffer(rgba);
                                        return null;
                                    }
                                    rgba[o] = palette[index * 3];
                                    rgba[o + 1] = palette[index * 3 + 1];
                                    rgba[o + 2] = palette[index * 3 + 2];
                                    rgba[o + 3] = index < paletteAlpha.Length ? paletteAlpha[index] : (byte)255;
                                }
                            }
                            var swap = previous;
                            previous = current;
                            current = swap;
                        }
                    }
                    var result = rgba;
                    rgba = null;
                    return result;
                }
            }
            catch
            {
                ReturnRgbaBuffer(rgba);
                throw;
            }
            finally
            {
                ReturnScratch(scratch);
            }
        }

        private static void ReadFully(Stream stream, byte[] buffer)
        {
            var read = 0;
            while (read < buffer.Length)
            {
                var n = stream.Read(buffer, read, buffer.Length - read);
                if (n <= 0) throw new EndOfStreamException();
                read += n;
            }
        }

        private static void Unfilter(int filter, byte[] row, byte[] prior, int bpp)
        {
            var len = row.Length;
            switch (filter)
            {
                case 0:
                    return;
                case 1:
                    for (var i = bpp; i < len; i++)
                        row[i] = (byte)(row[i] + row[i - bpp]);
                    return;
                case 2:
                    for (var i = 0; i < len; i++)
                        row[i] = (byte)(row[i] + prior[i]);
                    return;
                case 3:
                    var limit3 = Math.Min(bpp, len);
                    for (var i = 0; i < limit3; i++)
                        row[i] = (byte)(row[i] + (prior[i] >> 1));
                    for (var i = bpp; i < len; i++)
                        row[i] = (byte)(row[i] + ((row[i - bpp] + prior[i]) >> 1));
                    return;
                case 4:
                    var limit4 = Math.Min(bpp, len);
                    for (var i = 0; i < limit4; i++)
                        row[i] = (byte)(row[i] + prior[i]);
                    for (var i = bpp; i < len; i++)
                    {
                        int a = row[i - bpp], b = prior[i], c = prior[i - bpp];
                        int p = a + b - c;
                        int pa = p - a; if (pa < 0) pa = -pa;
                        int pb = p - b; if (pb < 0) pb = -pb;
                        int pc = p - c; if (pc < 0) pc = -pc;
                        row[i] = (byte)(row[i] + (pa <= pb && pa <= pc ? a : pb <= pc ? b : c));
                    }
                    return;
                default:
                    throw new InvalidDataException("PNG filter " + filter);
            }
        }

        /// Where to draw the whole picture (image W x H) so its opaque part fits inside the box, at the box's left edge (or
        /// its right edge: anchorRight, logos in a right-to-left layout) and its bottom edge (anchorBottom) or vertical
        /// centre. The transparent margins fall outside the box; they draw nothing. Without an opaque rect the whole
        /// picture is fitted the same way.
        public static (int X, int Y, int W, int H) Fit(int boxX, int boxY, int boxW, int boxH, int imageW, int imageH, PixelRect? opaque, bool anchorBottom, bool anchorRight = false)
        {
            var o = opaque ?? new PixelRect(0, 0, imageW, imageH);
            var scale = Math.Min((double)boxW / o.W, (double)boxH / o.H);
            var w = (int)Math.Round(imageW * scale);
            var h = (int)Math.Round(imageH * scale);
            var x = anchorRight
                ? (int)Math.Round(boxX + boxW - o.W * scale - o.X * scale)
                : boxX - (int)Math.Round(o.X * scale);
            var visibleH = o.H * scale;
            var top = anchorBottom ? boxY + boxH - visibleH : boxY + (boxH - visibleH) / 2;
            var y = (int)Math.Round(top - o.Y * scale);
            return (x, y, w, h);
        }
    }
}
