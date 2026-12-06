using System;
using System.Collections.Generic;
using Android.Media;
using AndroidX.Media3.Common;
using AndroidX.Media3.ExoPlayer.Video;

namespace Ru7100.Droid.Player
{
    /// Finds the video's frame rate when the container does not state it (Matroska often only times its frames): from
    /// the decoder's output format, or else from the spacing of the first rendered frames' timestamps. Runs on the
    /// playback thread for about a second, then reports once (whole frames per second, 23 for 23.976, as Tizen does).
    internal sealed class FrameRateProbe : Java.Lang.Object, IVideoFrameMetadataListener
    {
        private const int Samples = 25;
        private readonly Action<int> found;
        private readonly List<long> times = new List<long>(Samples);
        private bool done;

        public FrameRateProbe(Action<int> found) => this.found = found;

        public void OnVideoFrameAboutToBeRendered(long presentationTimeUs, long releaseTimeNs, Format format, MediaFormat mediaFormat)
        {
            if (done) return;
            try
            {
                if (format != null && format.FrameRate > 0) { Report(format.FrameRate); return; }
                if (mediaFormat != null && mediaFormat.ContainsKey(MediaFormat.KeyFrameRate))
                {
                    float rate;
                    try { rate = mediaFormat.GetFloat(MediaFormat.KeyFrameRate); }
                    catch (Java.Lang.ClassCastException) { rate = mediaFormat.GetInteger(MediaFormat.KeyFrameRate); }
                    if (rate > 0) { Report(rate); return; }
                }
                if (times.Count > 0 && presentationTimeUs <= times[times.Count - 1])
                    times.Clear();   // a seek or a new stream: start over
                times.Add(presentationTimeUs);
                if (times.Count < Samples) return;
                var deltas = new List<long>(Samples - 1);
                for (var i = 1; i < times.Count; i++) deltas.Add(times[i] - times[i - 1]);
                deltas.Sort();
                var median = deltas[deltas.Count / 2];
                if (median > 0) Report(1_000_000.0 / median);
                else times.Clear();
            }
            catch (Exception) { done = true; }
        }

        private void Report(double rate)
        {
            done = true;
            // A rate a hair under a whole number (24.9999 from rounding) is that number; 23.976 stays 23.
            found((int)Math.Floor(rate + 0.01));
        }
    }
}
