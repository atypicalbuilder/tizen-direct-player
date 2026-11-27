using System.Collections.Generic;
using Android.Content;
using Android.OS;
using AndroidX.Media3.Common;
using AndroidX.Media3.ExoPlayer;
using AndroidX.Media3.ExoPlayer.Audio;
using AndroidX.Media3.ExoPlayer.Metadata;
using AndroidX.Media3.ExoPlayer.Source;
using AndroidX.Media3.ExoPlayer.Text;
using AndroidX.Media3.ExoPlayer.Video;

namespace Ru7100.Droid.Player
{
    /// The embedded subtitle timing offset (the viewer's ±30 s Timing control). Media3 has no subtitle offset, and its
    /// text renderer emits cues only at their presentation time, so an app-side delay could never show a cue early.
    /// Instead the text renderer runs on a shifted clock: it is asked for the cues at (position − offset), which it
    /// already holds because subtitle samples are parsed during extraction and read ahead of the playhead with the
    /// rest of the buffer. Positive = later. Read on the playback thread, written from any thread.
    internal sealed class SubtitleShift
    {
        private long offsetUs;

        public long OffsetUs => System.Threading.Interlocked.Read(ref offsetUs);

        public void SetMs(int offsetMs) => System.Threading.Interlocked.Exchange(ref offsetUs, offsetMs * 1000L);
    }

    /// Wraps Media3's text renderer and runs it on the shifted clock (see SubtitleShift). Its cues still reach the
    /// player's listeners through onCues, with presentation times in media time (the offset is not in them).
    internal sealed class ShiftedTextRenderer : ForwardingRenderer
    {
        private readonly SubtitleShift shift;

        public ShiftedTextRenderer(IRenderer inner, SubtitleShift shift) : base(inner) => this.shift = shift;

        public override void Render(long positionUs, long elapsedRealtimeUs) => base.Render(positionUs - shift.OffsetUs, elapsedRealtimeUs);

        /// Seeks and enables restart the renderer at the shifted time when cues are delayed, so a cue that started
        /// within the offset before the new position is still shown. For an earlier offset the unshifted position is
        /// kept: cues before it have already been shown or ended, and the renderer only moves forward from there.
        public override void ResetPosition(long positionUs, bool sampleStreamIsResetToKeyFrame) =>
            base.ResetPosition(positionUs - System.Math.Max(0, shift.OffsetUs), sampleStreamIsResetToKeyFrame);

        public override void Enable(RendererConfiguration configuration, Format[] formats, ISampleStream stream, long positionUs, bool joining,
            bool mayRenderStartOfStream, long startPositionUs, long offsetUs, MediaSourceMediaPeriodId mediaPeriodId) =>
            base.Enable(configuration, formats, stream, positionUs - System.Math.Max(0, shift.OffsetUs), joining, mayRenderStartOfStream, startPositionUs, offsetUs, mediaPeriodId);

        /// ExoPlayer tells a bare TextRenderer the stream's end position (an `instanceof` check a wrapper does not pass),
        /// which ends a cue that runs past the end of the file. Without it, a delayed last cue would hold ENDED back
        /// by up to the offset. Once every subtitle sample has been read from the final stream the renderer counts as
        /// ended; it keeps rendering its remaining cues, and playback ends when video and audio do.
        public override bool IsEnded => base.IsEnded || (base.HasReadStreamToEnd && base.IsCurrentStreamFinal);
    }

    /// DefaultRenderersFactory with the text renderer on the shifted clock. Everything else is Media3's default
    /// (MediaCodec video and audio with the device's audio capabilities, so AC3/E-AC3/DTS pass through to a receiver or
    /// TV that accepts them), plus decoder fallback for chips whose first decoder refuses a stream.
    internal sealed class DirectRenderersFactory : DefaultRenderersFactory
    {
        private readonly SubtitleShift shift;

        public DirectRenderersFactory(Context context, SubtitleShift shift) : base(context)
        {
            this.shift = shift;
            SetEnableDecoderFallback(true);
        }

        public override IRenderer[] CreateRenderers(Handler eventHandler, IVideoRendererEventListener videoRendererEventListener,
            IAudioRendererEventListener audioRendererEventListener, ITextOutput textRendererOutput, IMetadataOutput metadataRendererOutput)
        {
            var renderers = base.CreateRenderers(eventHandler, videoRendererEventListener, audioRendererEventListener, textRendererOutput, metadataRendererOutput);
            var wrapped = new List<IRenderer>(renderers.Length);
            foreach (var renderer in renderers)
                wrapped.Add(renderer.TrackType == C.TrackTypeText ? new ShiftedTextRenderer(renderer, shift) : renderer);
            return wrapped.ToArray();
        }
    }
}
