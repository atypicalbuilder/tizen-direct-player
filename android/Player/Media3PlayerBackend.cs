// CONTRACT STUB (track B implements).
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ru7100.Core;
using Ru7100.Core.Playback;

namespace Ru7100.Droid.Player
{
    /// The main player: Media3 ExoPlayer rendering into a full-screen SurfaceView below the UI stage. Same contracts
    /// as TizenPlayerBackend. ExoPlayer lives on the main looper; getters read a cache so any thread may call them.
    public sealed class Media3PlayerBackend : IPlayerBackend, ISubtitleCapablePlayer, IVideoAreaPlayer, IInterruptiblePlayer, IVideoFormatSource, IDisposable
    {
        public Media3PlayerBackend(Android.Content.Context context, Android.Views.SurfaceView surface, Action<string> log) => throw new NotImplementedException();
        public PlayerState State => throw new NotImplementedException();
        public long PositionMs => throw new NotImplementedException();
        public long DurationMs => throw new NotImplementedException();
        public IReadOnlyList<TrackInfo> AudioTracks => throw new NotImplementedException();
        public IReadOnlyList<TrackInfo> EmbeddedSubtitleTracks => throw new NotImplementedException();
        public Task OpenAsync(string url, long startMs, CancellationToken token) => throw new NotImplementedException();
        public void Play() => throw new NotImplementedException();
        public void Pause() => throw new NotImplementedException();
        public Task SeekAsync(long positionMs, CancellationToken token) => throw new NotImplementedException();
        public void Stop() => throw new NotImplementedException();
        public void SelectAudio(int index) => throw new NotImplementedException();
        public void SelectEmbeddedSubtitle(int? index) => throw new NotImplementedException();
        public void SetEmbeddedSubtitleOffset(int offsetMs) => throw new NotImplementedException();
        public event EventHandler<SubtitleCue> SubtitleCue { add { } remove { } }
        public event EventHandler<PlayerState> StateChanged { add { } remove { } }
        public int? SelectedAudio => throw new NotImplementedException();
        public void SetFullscreen() => throw new NotImplementedException();
        public void SetVideoArea(int x, int y, int width, int height) => throw new NotImplementedException();
        public string TakeInterruption() => throw new NotImplementedException();
        public int? VideoFps => throw new NotImplementedException();
        public void Dispose() { }
    }
}
