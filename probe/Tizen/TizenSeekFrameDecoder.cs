using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Ru7100.Core.Playback;
using Tizen.Multimedia;
using Tizen.Multimedia.Util;

namespace Ru7100Probe
{
    /// Decodes a tiny mini-MKV clip (~50-150 KB, 4 video frames) on the Samsung RU7100 using Tizen 5.0's
    /// ThumbnailExtractor (runs in a separate software pipeline with zero contention against AVPlay's hardware decoder)
    /// and writes a small ~10 KB 320x180 JPEG for the UI painter.
    internal sealed class TizenSeekFrameDecoder : ISeekFrameDecoder
    {
        private const int ThumbWidth = 320;
        private const int ThumbHeight = 180;
        private const int JpegQuality = 75;

        private readonly string cacheDir;
        private readonly string clipPath;

        public TizenSeekFrameDecoder(string dataDir)
        {
            cacheDir = Path.Combine(dataDir, "seek-preview");
            clipPath = Path.Combine(cacheDir, "clip.mkv");
            ClearSession();
        }

        public async Task<string> DecodeMiniMkvAsync(byte[] miniMkv, string cacheKey, CancellationToken token)
        {
            if (miniMkv == null || miniMkv.Length == 0 || token.IsCancellationRequested)
                return null;
            Directory.CreateDirectory(cacheDir);
            File.WriteAllBytes(clipPath, miniMkv);
            if (token.IsCancellationRequested)
                return null;

            var thumb = await ThumbnailExtractor.ExtractAsync(clipPath, new Size(ThumbWidth, ThumbHeight), token).ConfigureAwait(false);
            if (thumb == null || thumb.RawData == null || thumb.RawData.Length == 0 || thumb.Size.Width <= 0 || thumb.Size.Height <= 0)
                return null;
            if (token.IsCancellationRequested)
                return null;

            var outPath = Path.Combine(cacheDir, "t-" + cacheKey + ".jpg");
            var tmpPath = outPath + ".tmp";
            using (var enc = new JpegEncoder(JpegQuality))
            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                enc.SetResolution(thumb.Size);
                enc.SetColorSpace(ColorSpace.Rgb888);
                await enc.EncodeAsync(thumb.RawData, fs).ConfigureAwait(false);
            }
            if (token.IsCancellationRequested)
            {
                try { File.Delete(tmpPath); } catch (Exception) { }
                return null;
            }
            if (File.Exists(outPath))
                try { File.Delete(outPath); } catch (Exception) { }
            File.Move(tmpPath, outPath);
            return "file://" + outPath;
        }

        public void Evict(string imagePath)
        {
            if (string.IsNullOrEmpty(imagePath))
                return;
            var path = imagePath.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
                ? imagePath.Substring("file://".Length)
                : imagePath;
            try { if (File.Exists(path)) File.Delete(path); } catch (Exception) { }
        }

        public void ClearSession()
        {
            try
            {
                if (!Directory.Exists(cacheDir))
                    return;
                foreach (var file in Directory.GetFiles(cacheDir))
                    try { File.Delete(file); } catch (Exception) { }
            }
            catch (Exception) { }
        }
    }
}
