using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Android.Content;
using Android.Views;
using Android.Widget;
using AndroidX.Media3.Common;
using AndroidX.Media3.Common.Text;
using AndroidX.Media3.DataSource;
using AndroidX.Media3.ExoPlayer;
using AndroidX.Media3.ExoPlayer.Source;
using AndroidX.Media3.ExoPlayer.TrackSelection;
using AndroidX.Media3.ExoPlayer.Upstream;
using Ru7100.Core;
using Ru7100.Core.Playback;
using CorePlayerState = Ru7100.Core.PlayerState;
using CoreTrackInfo = Ru7100.Core.TrackInfo;
using Exo = AndroidX.Media3.Common.BasePlayer.InterfaceConsts;

namespace Ru7100.Droid.Player
{
    /// The main player: Media3 ExoPlayer rendering into a full-screen SurfaceView below the UI stage. Same contracts
    /// as TizenPlayerBackend. ExoPlayer lives on the main looper; getters read a cache so any thread may call them.
    ///
    /// - Commands from other threads are posted to the main looper (fire-and-forget like TizenPlayerBackend.OnMain);
    ///   OpenAsync and SeekAsync complete on the thread pool, never inline on the main thread.
    /// - One ExoPlayer per OpenAsync; a generation number drops late results from an older one.
    /// - Embedded text subtitles are never drawn by ExoPlayer (no SubtitleView exists): the selected track's cues are
    ///   raised through SubtitleCue for the app's subtitle layer, and their timing offset runs the text renderer on a
    ///   shifted clock (SubtitleShift). External subtitle files stay with the core SubtitleCuePump.
    /// - The video is letterboxed in the screen (or in the area SetVideoArea gives) by sizing the SurfaceView to the
    ///   video's aspect, since a SurfaceView stretches whatever it shows to its own size.
    /// Dropped from the Tizen backend as AVPlay quirks: the prepare retries for the single hardware decoder, pausing
    /// around seeks, re-applying the subtitle offset after Start, and polling the position for the first frame.
    public sealed class Media3PlayerBackend : IPlayerBackend, ISubtitleCapablePlayer, IVideoAreaPlayer, IInterruptiblePlayer, IVideoFormatSource, IDisposable
    {
        /// The loopback torrent server sends its response headers only with the first body bytes, which can take up to
        /// its own 90 s read-idle limit for an uncached range: the read timeout must outlast that.
        private const int ReadTimeoutMs = 95_000;
        private const int ConnectTimeoutMs = 10_000;
        /// Retries per load before a source error: the torrent server and add-on hosts drop connections, and core's
        /// stream health and recovery decide when a source is really dead (an early Error here replaces it needlessly).
        private const int LoadRetries = 12;
        /// Start as soon as one second is buffered (the start-time target is under 10 s); rebuffers wait a bit longer so
        /// a starved torrent does not stutter. The byte target bounds RAM for high bitrates: the torrent engine already
        /// holds 160 MB ahead in its own rolling cache, so the player needs only a short buffer of its own, and no back
        /// buffer (a seek back is served from the torrent cache).
        private const int MinBufferMs = 20_000, MaxBufferMs = 50_000, BufferForPlaybackMs = 1_000, BufferAfterRebufferMs = 2_500;
        private const int TargetBufferBytes = 64 * 1024 * 1024;
        /// How often the cached position is refreshed while a player exists; between refreshes it is extrapolated.
        private const int PollMs = 200;
        private const long MaxExtrapolationMs = 1_500;

        private readonly Context context;
        private readonly Action<string> log;
        private readonly object gate = new object();
        private readonly SubtitleShift shift = new SubtitleShift();
        private readonly LoopRunnable poll;
        private readonly Listener listener;
        private SurfaceView surface;
        private View surfaceParent;
        private LayoutWatcher layoutWatcher;

        // ---- main-thread state ----
        private IExoPlayer player;
        private int generation;
        private string currentUrl;
        private bool openAsHls;
        private TaskCompletionSource<bool> pendingReady;   // OpenAsync waiting for READY
        private TaskCompletionSource<bool> pendingSeek;    // SeekAsync waiting for READY/ENDED after the seek
        private bool seekSawBuffering;
        private long seekStartedAt;
        private int? selectedSubtitle;
        private readonly List<(TrackGroup group, int track)> audioMap = new List<(TrackGroup, int)>();
        private readonly List<(TrackGroup group, int track)> textMap = new List<(TrackGroup, int)>();
        private (int x, int y, int w, int h)? roi;
        private float videoAspect;
        private bool disposed;
        private bool polling;
        private string lastTrackSummary;

        // ---- cache read from any thread ----
        private volatile CorePlayerState state = CorePlayerState.Idle;
        private CorePlayerState? overrideState;
        private long positionMs;
        private long positionAt;          // Environment.TickCount64 when positionMs was sampled
        private volatile bool advancing;  // playing and the clock moving: PositionMs extrapolates
        private long durationMs;
        private volatile IReadOnlyList<CoreTrackInfo> audioTracks = Array.Empty<CoreTrackInfo>();
        private volatile IReadOnlyList<CoreTrackInfo> subtitleTracks = Array.Empty<CoreTrackInfo>();
        private int selectedAudio = -1;
        private int videoFps;
        private string interruption;
        private string lastError;
        private volatile bool releasedForBackground;

        public Media3PlayerBackend(Android.Content.Context context, Android.Views.SurfaceView surface, Action<string> log)
        {
            this.context = (context ?? throw new ArgumentNullException(nameof(context))).ApplicationContext ?? context;
            this.log = log;
            poll = new LoopRunnable(Poll);
            listener = new Listener(this);
            if (surface != null)
                MainLooper.Run(() => AttachSurface(surface));
        }

        public event EventHandler<SubtitleCue> SubtitleCue;
        /// Raised on the main thread on every change of the reported state.
        public event EventHandler<CorePlayerState> StateChanged;

        /// Called on the main thread at the start of every OpenAsync, before the new player is built: the composition
        /// stops the trailer preview there, so a title never starts under a trailer (one video at a time).
        public Action BeforeMainPlayback { get; set; }

        /// Set by the composition while the app is in the background: a decoder taken by another app is then an
        /// interruption the session reconciles on return, not a playback error that would end the session unseen.
        public bool InBackground { get; set; }

        /// Tunnelled playback (video and audio timed by the hardware). Off by default: it is unverified on real TVs, and
        /// the composition turns it on with a flag file. Applies to the next OpenAsync.
        public bool TunnelingEnabled { get; set; }

        /// How commands from other threads reach the main thread: the composition sets the UI dispatcher's Post here,
        /// so they wait out the launch intro's held beats as TizenPlayerBackend's do (dispatcher.Post). Only the first
        /// hop of a command goes through it; an open or seek already under way continues on the main looper directly.
        /// Null: post to the main looper.
        public Action<Action> Post { get; set; }

        public CorePlayerState State => state;

        public long PositionMs
        {
            get
            {
                var s = state;
                if (s == CorePlayerState.Idle || s == CorePlayerState.Preparing || s == CorePlayerState.Stopped)
                    return 0;
                long position, at, duration;
                lock (gate) { position = positionMs; at = positionAt; duration = durationMs; }
                if (s == CorePlayerState.Completed && duration > 0)
                    return duration;
                if (advancing)
                    position += Math.Min(MaxExtrapolationMs, Math.Max(0, Environment.TickCount64 - at));
                if (duration > 0 && position > duration)
                    position = duration;
                return Math.Max(0, position);
            }
        }

        public long DurationMs { get { lock (gate) return durationMs; } }
        public IReadOnlyList<CoreTrackInfo> AudioTracks => audioTracks;
        public IReadOnlyList<CoreTrackInfo> EmbeddedSubtitleTracks => subtitleTracks;

        public int? SelectedAudio
        {
            get
            {
                if (audioTracks.Count == 0) return null;
                var selected = Volatile.Read(ref selectedAudio);
                return selected >= 0 ? (int?)selected : null;
            }
        }

        /// Whole frames per second of the open video (23 for 23.976), as Tizen reports it.
        public int? VideoFps { get { var fps = Volatile.Read(ref videoFps); return fps > 0 ? (int?)fps : null; } }

        public string TakeInterruption()
        {
            lock (gate)
            {
                var reason = interruption;
                interruption = null;
                return reason;
            }
        }

        /// True while the main player is starting or holds media the viewer may resume (playing, paused, buffering): a
        /// trailer must not start then. A player released in the background no longer holds a decoder.
        public bool IsBusy
        {
            get
            {
                if (releasedForBackground) return false;
                var s = state;
                return s == CorePlayerState.Preparing || s == CorePlayerState.Playing || s == CorePlayerState.Paused || s == CorePlayerState.Buffering;
            }
        }

        // ---------------- commands ----------------

        public Task OpenAsync(string url, long startMs, CancellationToken token)
        {
            if (string.IsNullOrEmpty(url))
                throw new ArgumentException("A media URL is required.", nameof(url));
            return Detached(OpenCoreAsync(url, startMs, token));
        }

        private async Task OpenCoreAsync(string url, long startMs, CancellationToken token)
        {
            await EnterMain();
            if (disposed) throw new ObjectDisposedException(nameof(Media3PlayerBackend));
            // A request superseded while it waited for the main thread touches nothing.
            token.ThrowIfCancellationRequested();
            try { BeforeMainPlayback?.Invoke(); }
            catch (Exception error) { Log("trailer release: " + error.Message); }
            // An older open still waiting for READY gives up now (its generation is stale, so it touches no state).
            pendingReady?.TrySetCanceled();
            pendingReady = null;
            ReleasePlayer();
            token.ThrowIfCancellationRequested();
            var gen = ++generation;
            currentUrl = url;
            openAsHls = LooksLikeHls(url);
            lock (gate)
            {
                interruption = null;
                overrideState = CorePlayerState.Preparing;
                positionMs = 0;
                durationMs = 0;
                lastError = null;
            }
            releasedForBackground = false;
            audioTracks = Array.Empty<CoreTrackInfo>();
            subtitleTracks = Array.Empty<CoreTrackInfo>();
            audioMap.Clear();
            textMap.Clear();
            Volatile.Write(ref selectedAudio, -1);
            Volatile.Write(ref videoFps, 0);
            selectedSubtitle = null;
            videoAspect = 0;
            Publish();
            IExoPlayer created = null;
            try
            {
                // Inside the try: a player that cannot be built ends in Error, never stuck in Preparing.
                created = Build();
                player = created;
                StartPolling();
                var startAt = Math.Max(0, startMs);
                for (var attempt = 0; ; attempt++)
                {
                    var ready = pendingReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    created.SetMediaItem(MediaItemFor(url, openAsHls), startAt);
                    created.Prepare();
                    try
                    {
                        await WithToken(ready.Task, token).ConfigureAwait(false);
                        await MainLooper.Switch;
                        break;
                    }
                    catch (PlaybackFailure failure) when (attempt == 0 && !openAsHls && failure.Code == PlaybackException.ErrorCodeParsingContainerUnsupported && !IsLoopback(url))
                    {
                        // An HLS playlist served without a .m3u8 name (live variants): retry once as HLS.
                        await MainLooper.Switch;
                        if (gen != generation) throw new OperationCanceledException("A newer source replaced this one.");
                        Log("not a progressive file; retrying as HLS");
                        openAsHls = true;
                    }
                }
                if (token.IsCancellationRequested || gen != generation)
                    throw new OperationCanceledException("A newer source replaced this one.", token);
                ReadDuration(created);
                // Tizen's rule: a resume within the last second (or past the end) starts from the beginning. A start
                // past the end leaves Media3 ENDED (it never reaches READY), even when no duration is known.
                var duration = DurationMs;
                var endedAtOpen = created.PlaybackState == Exo.StateEnded;
                if (startAt > 0 && (endedAtOpen || (duration > 0 && startAt >= duration - 1000)))
                {
                    Log("start position " + startAt + " ms is at the end of " + duration + " ms; starting at 0");
                    var again = pendingReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    created.SeekTo(0);
                    if (created.PlaybackState == Exo.StateReady)
                        again.TrySetResult(true);
                    await WithToken(again.Task, token).ConfigureAwait(false);
                    await MainLooper.Switch;
                    if (token.IsCancellationRequested || gen != generation)
                        throw new OperationCanceledException("A newer source replaced this one.", token);
                }
                pendingReady = null;
                ReadTracks(created.CurrentTracks);
                ReadVideoFormat(created);
                lock (gate)
                    overrideState = null;
                Log($"opened {(openAsHls ? "hls" : "progressive")} duration={DurationMs} ms audio={audioTracks.Count} text={subtitleTracks.Count} fps={VideoFps?.ToString() ?? "-"}");
                Publish();
            }
            catch (Exception error)
            {
                // Tidy up on the main thread before the caller sees the exception, so State already says Idle or Error.
                if (!MainLooper.IsCurrent)
                    await MainLooper.Switch;
                if (gen == generation && !disposed)
                {
                    pendingReady = null;
                    ReleasePlayer();
                    var cancelled = error is OperationCanceledException;
                    lock (gate)
                    {
                        // Never left in Preparing (TizenPlayerBackend defect D1): a cancelled open is Idle, a failed one Error.
                        overrideState = cancelled ? CorePlayerState.Idle : CorePlayerState.Error;
                        if (!cancelled) lastError = error.Message;
                    }
                    Publish();
                }
                if (error is PlaybackFailure failure)
                    throw new InvalidOperationException(failure.Message, failure);
                throw;
            }
        }

        public void Play() => OnMain(() =>
        {
            var current = player;
            if (current == null)
                return;
            var playbackState = current.PlaybackState;
            if (playbackState == Exo.StateIdle || current.PlayerError != null)
            {
                // Play is not possible: report Error so the session recovers instead of showing a black screen as playing.
                lock (gate) overrideState = CorePlayerState.Error;
                Publish();
                return;
            }
            if (playbackState == Exo.StateEnded)
                return;
            lock (gate)
                if (overrideState != CorePlayerState.Preparing) overrideState = null;
            current.PlayWhenReady = true;
            Publish();
        });

        public void Pause() => OnMain(() =>
        {
            var current = player;
            if (current == null) return;
            current.PlayWhenReady = false;
            Publish();
        });

        public Task SeekAsync(long positionMs, CancellationToken token) => Detached(SeekCoreAsync(positionMs, token));

        private async Task SeekCoreAsync(long position, CancellationToken token)
        {
            await EnterMain();
            if (disposed) throw new ObjectDisposedException(nameof(Media3PlayerBackend));
            var current = player ?? throw new InvalidOperationException("No media is open.");
            var s = state;
            if (current.PlaybackState == Exo.StateIdle || s == CorePlayerState.Preparing || s == CorePlayerState.Stopped || s == CorePlayerState.Error)
                throw new InvalidOperationException("The player cannot seek in state " + s + ".");
            var duration = DurationMs;
            var target = Math.Max(0, Math.Min(position, duration > 0 ? duration - 1000 : position));
            var gen = generation;
            pendingSeek?.TrySetCanceled();
            var landed = pendingSeek = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            seekSawBuffering = false;
            seekStartedAt = Environment.TickCount64;
            lock (gate)
                if (overrideState == CorePlayerState.Completed) overrideState = null;
            current.SeekTo(target);
            Publish();
            try
            {
                await WithToken(landed.Task, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await MainLooper.Switch;
                // An abandoned seek leaves the player paused (never restarted here) for the session to reopen or stop.
                if (gen == generation && player == current)
                {
                    if (pendingSeek == landed) pendingSeek = null;
                    current.PlayWhenReady = false;
                    Publish();
                }
                Log($"seek to {target} ms abandoned");
                throw;
            }
        }

        public void Stop() => OnMain(() =>
        {
            // An open still in flight belongs to an older generation now: it gives up without touching the state.
            generation++;
            pendingReady?.TrySetCanceled();
            pendingReady = null;
            ReleasePlayer();
            lock (gate)
            {
                overrideState = CorePlayerState.Stopped;
                positionMs = 0;
            }
            releasedForBackground = false;
            Publish();
        });

        public void SelectAudio(int index) => OnMain(() =>
        {
            var current = player;
            if (current == null || index < 0 || index >= audioMap.Count)
                return;
            var (group, track) = audioMap[index];
            current.TrackSelectionParameters = current.TrackSelectionParameters.BuildUpon()
                .SetTrackTypeDisabled(C.TrackTypeAudio, false)
                .SetOverrideForType(new TrackSelectionOverride(group, track))
                .Build();
            Volatile.Write(ref selectedAudio, index);
        });

        public void SelectEmbeddedSubtitle(int? index) => OnMain(() =>
        {
            selectedSubtitle = index;
            var current = player;
            if (current == null || !index.HasValue || index.Value < 0 || index.Value >= textMap.Count)
            {
                // Off: the text renderer is disabled, so no cue is decoded or raised.
                if (current != null)
                    current.TrackSelectionParameters = current.TrackSelectionParameters.BuildUpon()
                        .ClearOverridesOfType(C.TrackTypeText)
                        .SetTrackTypeDisabled(C.TrackTypeText, true)
                        .Build();
                RaiseCue(Ru7100.Core.Playback.SubtitleCue.Clear);
                return;
            }
            var (group, track) = textMap[index.Value];
            current.TrackSelectionParameters = current.TrackSelectionParameters.BuildUpon()
                .SetTrackTypeDisabled(C.TrackTypeText, false)
                .SetOverrideForType(new TrackSelectionOverride(group, track))
                .Build();
        });

        /// Positive = later, clamped to ±30 s. Kept across opens, like the Tizen backend's offset.
        public void SetEmbeddedSubtitleOffset(int offsetMs) => shift.SetMs(TrackRules.ClampSubtitleOffset(offsetMs));

        public void SetFullscreen() => OnMain(() =>
        {
            roi = null;
            ApplyVideoLayout();
        });

        public void SetVideoArea(int x, int y, int width, int height) => OnMain(() =>
        {
            roi = (x, y, Math.Max(1, width), Math.Max(1, height));
            ApplyVideoLayout();
        });

        /// Main thread only. Frees the decoder of a stopped, finished or failed player (the reported state stays
        /// Stopped, Completed or Error), so a trailer can use it. No-op while busy.
        public void ReleaseIfIdle()
        {
            if (player == null || IsBusy)
                return;
            lock (gate)
                overrideState = state;
            ReleasePlayer();
            Publish();
        }

        /// Main thread only. The app has been in the background for a while (or memory is low there): give the decoder
        /// and the player's buffers back to the system. The state stays Paused, so the session neither recovers nor ends
        /// in the background, and the recorded interruption makes it reopen at the saved position on return
        /// (PlaybackSession.ReconcileAfterForegroundAsync).
        public void ReleaseForBackground()
        {
            if (player == null || releasedForBackground)
                return;
            var s = state;
            if (s != CorePlayerState.Playing && s != CorePlayerState.Paused && s != CorePlayerState.Buffering)
            {
                ReleaseIfIdle();
                return;
            }
            var position = PositionMs;
            Log("background: releasing the player at " + position + " ms");
            generation++;
            ReleasePlayer();
            lock (gate)
            {
                interruption = "Background";
                overrideState = CorePlayerState.Paused;
                positionMs = position;
                positionAt = Environment.TickCount64;
            }
            releasedForBackground = true;
            Publish();
        }

        /// Main thread only. A new Activity (after a re-creation) brings its own SurfaceView.
        public void AttachSurface(SurfaceView view)
        {
            if (surface == view) return;
            DetachSurface(surface);
            surface = view;
            if (view == null) return;
            layoutWatcher = layoutWatcher ?? new LayoutWatcher(this);
            if (view.Parent is View parent)
                WatchParent(parent);
            player?.SetVideoSurfaceView(view);
            ApplyVideoLayout();
        }

        /// Main thread only. The Activity owning `view` is going away.
        public void DetachSurface(SurfaceView view)
        {
            if (view == null || view != surface) return;
            try { player?.ClearVideoSurfaceView(view); } catch (Exception error) { Log("surface: " + error.Message); }
            if (layoutWatcher != null)
                surfaceParent?.RemoveOnLayoutChangeListener(layoutWatcher);
            surfaceParent = null;
            surface = null;
        }

        /// For dev.diagnostics (platform.player). Main thread for the format fields; elsewhere they are left out.
        public object Diagnostics
        {
            get
            {
                string video = null, audio = null;
                var tunneled = false;
                var current = player;
                if (current != null && MainLooper.IsCurrent)
                {
                    try
                    {
                        var v = current.VideoFormat;
                        var a = current.AudioFormat;
                        video = v == null ? null : $"{v.SampleMimeType} {v.Width}x{v.Height} {v.FrameRate:0.###}fps {v.Codecs}";
                        audio = a == null ? null : $"{a.SampleMimeType} {a.ChannelCount}ch {a.SampleRate}Hz";
                        tunneled = current.IsTunnelingEnabled;
                    }
                    catch (Exception) { }
                }
                string lastErr;
                lock (gate) lastErr = lastError;
                var url = currentUrl;
                return new
                {
                    state = State.ToString(),
                    positionMs = PositionMs,
                    durationMs = DurationMs,
                    source = url == null ? null : IsLoopback(url) ? "loopback" : openAsHls ? "hls" : "http",
                    video,
                    audio,
                    audioTracks = audioTracks.Count,
                    subtitleTracks = subtitleTracks.Count,
                    selectedAudio = SelectedAudio,
                    selectedSubtitle,
                    subtitleOffsetMs = shift.OffsetUs / 1000,
                    tunnelingRequested = TunnelingEnabled,
                    tunneling = tunneled,
                    releasedForBackground,
                    lastError = lastErr,
                };
            }
        }

        // ---------------- building ----------------

        private IExoPlayer Build()
        {
            var http = new DefaultHttpDataSource.Factory()
                .SetConnectTimeoutMs(ConnectTimeoutMs)
                .SetReadTimeoutMs(ReadTimeoutMs)
                .SetAllowCrossProtocolRedirects(true);
            var mediaSources = new DefaultMediaSourceFactory(new DefaultDataSource.Factory(context, http));
            mediaSources.SetLoadErrorHandlingPolicy(new DefaultLoadErrorHandlingPolicy(LoadRetries));
            var loadControl = new DefaultLoadControl.Builder()
                .SetBufferDurationsMs(MinBufferMs, MaxBufferMs, BufferForPlaybackMs, BufferAfterRebufferMs)
                .SetTargetBufferBytes(TargetBufferBytes)
                .SetPrioritizeTimeOverSizeThresholds(false)
                .SetBackBuffer(0, false)
                .Build();
            var selector = new DefaultTrackSelector(context);
            // Text starts off: nothing is decoded or raised until core picks an embedded track (it decides after the open).
            var parameters = selector.BuildUponParameters();
            parameters.SetTunnelingEnabled(TunnelingEnabled);
            parameters.SetTrackTypeDisabled(C.TrackTypeText, true);
            selector.SetParameters(parameters);
            var audioAttributes = new AudioAttributes.Builder()
                .SetUsage(C.UsageMedia)
                .SetContentType(C.AudioContentTypeMovie)
                .Build();
            var built = new ExoPlayerBuilder(context, new DirectRenderersFactory(context, shift))
                .SetMediaSourceFactory(mediaSources)
                .SetTrackSelector(selector)
                .SetLoadControl(loadControl)
                .SetLooper(Android.OS.Looper.MainLooper)
                .SetAudioAttributes(audioAttributes, true)
                .SetHandleAudioBecomingNoisy(true)
                .SetSeekParameters(SeekParameters.ClosestSync)
                .SetWakeMode(C.WakeModeNetwork)
                .Build();
            built.PlayWhenReady = false;
            built.AddListener(listener);
            FrameRateProbe probe = null;
            probe = new FrameRateProbe(fps => MainLooper.Handler.Post(() =>
            {
                if (player != built) return;
                if (Volatile.Read(ref videoFps) == 0) Volatile.Write(ref videoFps, fps);
                try { built.ClearVideoFrameMetadataListener(probe); } catch (Exception) { }
            }));
            built.SetVideoFrameMetadataListener(probe);
            if (surface != null)
                built.SetVideoSurfaceView(surface);
            return built;
        }

        private static MediaItem MediaItemFor(string url, bool hls)
        {
            var builder = new MediaItem.Builder().SetUri(url);
            // No MIME hint for progressive URLs: the torrent server always says video/mp4 (even for MKV), and the
            // extractors sniff the real container. HLS needs the hint when the URL does not say .m3u8.
            if (hls)
                builder.SetMimeType(MimeTypes.ApplicationM3u8);
            return builder.Build();
        }

        private static bool LooksLikeHls(string url)
        {
            var path = url;
            var query = path.IndexOfAny(new[] { '?', '#' });
            if (query >= 0) path = path.Substring(0, query);
            return path.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".m3u", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsLoopback(string url) =>
            Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.IsLoopback || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase));

        private void ReleasePlayer()
        {
            var old = player;
            player = null;
            StopPolling();
            pendingSeek?.TrySetCanceled();
            pendingSeek = null;
            advancing = false;
            if (old == null)
                return;
            try
            {
                old.RemoveListener(listener);
                if (surface != null) old.ClearVideoSurfaceView(surface);
                old.Release();
            }
            catch (Exception error) { Log("release: " + error.Message); }
            try { old.Dispose(); } catch (Exception) { }
        }

        // ---------------- cache ----------------

        /// Main thread: recompute the reported state and position from the player and raise StateChanged on an edge.
        private void Publish()
        {
            var current = player;
            CorePlayerState next;
            lock (gate)
            {
                if (overrideState.HasValue)
                    next = overrideState.Value;
                else if (current == null)
                    next = CorePlayerState.Idle;
                else
                {
                    switch (current.PlaybackState)
                    {
                        case Exo.StateBuffering:
                            next = current.PlayWhenReady ? CorePlayerState.Buffering : CorePlayerState.Paused;
                            break;
                        case Exo.StateReady:
                            next = current.PlayWhenReady && current.PlaybackSuppressionReason == Exo.PlaybackSuppressionReasonNone
                                ? CorePlayerState.Playing : CorePlayerState.Paused;
                            break;
                        case Exo.StateEnded:
                            next = CorePlayerState.Completed;
                            break;
                        default:
                            next = current.PlayerError != null ? CorePlayerState.Error : CorePlayerState.Idle;
                            break;
                    }
                }
                if (current != null && !overrideState.HasValue)
                {
                    positionMs = Math.Max(0, current.CurrentPosition);
                    positionAt = Environment.TickCount64;
                }
            }
            advancing = current != null && next == CorePlayerState.Playing && current.IsPlaying;
            if (next == state)
                return;
            state = next;
            try { StateChanged?.Invoke(this, next); }
            catch (Exception error) { Log("state handler: " + error.Message); }
        }

        private void ReadDuration(IExoPlayer current)
        {
            long duration = 0;
            try
            {
                var raw = current.Duration;
                // Live streams report 0, like AVPlay; C.TIME_UNSET (negative) never reaches core.
                if (raw > 0 && !current.IsCurrentMediaItemLive) duration = raw;
            }
            catch (Exception) { }
            lock (gate)
                if (duration > 0) durationMs = duration;
        }

        private void ReadVideoFormat(IExoPlayer current)
        {
            try
            {
                var format = current.VideoFormat;
                if (format == null) return;
                if (format.FrameRate > 0)
                    Volatile.Write(ref videoFps, (int)Math.Floor(format.FrameRate));
                if (format.Width > 0 && format.Height > 0)
                    SetAspect(format.Width * (format.PixelWidthHeightRatio > 0 ? format.PixelWidthHeightRatio : 1f) / format.Height);
            }
            catch (Exception error) { Log("video format: " + error.Message); }
        }

        /// Flattens Media3's track groups into the index lists core uses (Index = position, as SelectAudio takes it).
        /// Audio tracks the device can neither decode nor pass through are left out, so the session never picks a
        /// silent track. Bitmap subtitles (PGS, VobSub, DVB) are left out: the app draws text only.
        private void ReadTracks(Tracks tracks)
        {
            var audio = new List<CoreTrackInfo>();
            var text = new List<CoreTrackInfo>();
            audioMap.Clear();
            textMap.Clear();
            var selected = -1;
            var skipped = new StringBuilder();
            var textKinds = new StringBuilder();
            try
            {
                var groups = tracks.Groups;
                for (var g = 0; g < groups.Size(); g++)
                {
                    var group = (Tracks.Group)groups.Get(g);
                    var type = group.Type;
                    if (type == C.TrackTypeVideo)
                    {
                        // The frame rate and shape from the container, before the decoder reports its own format.
                        for (var t = 0; t < group.Length; t++)
                            if (group.IsTrackSelected(t) || (t == 0 && Volatile.Read(ref videoFps) == 0))
                            {
                                var video = group.GetTrackFormat(t);
                                if (video.FrameRate > 0) Volatile.Write(ref videoFps, (int)Math.Floor(video.FrameRate));
                                if (video.Width > 0 && video.Height > 0)
                                    SetAspect(video.Width * (video.PixelWidthHeightRatio > 0 ? video.PixelWidthHeightRatio : 1f) / video.Height);
                            }
                        continue;
                    }
                    if (type != C.TrackTypeAudio && type != C.TrackTypeText)
                        continue;
                    for (var t = 0; t < group.Length; t++)
                    {
                        var format = group.GetTrackFormat(t);
                        if (type == C.TrackTypeAudio)
                        {
                            if (!group.IsTrackSupported(t))
                            {
                                skipped.Append(' ').Append(format.SampleMimeType).Append('/').Append(format.Language ?? "und");
                                continue;
                            }
                            if (group.IsTrackSelected(t)) selected = audio.Count;
                            audio.Add(Describe(audio.Count, format));
                            audioMap.Add((group.MediaTrackGroup, t));
                        }
                        else
                        {
                            var mime = EffectiveTextMime(format);
                            if (IsBitmapSubtitle(mime) || IsCaptionPlaceholder(mime, format))
                            {
                                skipped.Append(' ').Append(mime).Append('/').Append(format.Language ?? "und");
                                continue;
                            }
                            text.Add(Describe(text.Count, format));
                            textMap.Add((group.MediaTrackGroup, t));
                            textKinds.Append(' ').Append(mime).Append('/').Append(format.Language ?? "und");
                        }
                    }
                }
            }
            catch (Exception error) { Log("tracks: " + error.Message); }
            var summary = (skipped.Length > 0 ? "left out:" + skipped : "") + (textKinds.Length > 0 ? " text:" + textKinds : "");
            if (summary != lastTrackSummary)
            {
                lastTrackSummary = summary;
                if (summary.Length > 0) Log("tracks " + summary.Trim());
            }
            audioTracks = audio;
            subtitleTracks = text;
            Volatile.Write(ref selectedAudio, selected);
        }

        /// With subtitles parsed during extraction (Media3's default) every text track reports the cue format and keeps
        /// its original type in Codecs.
        private static string EffectiveTextMime(Format format)
        {
            var mime = format.SampleMimeType;
            return mime == MimeTypes.ApplicationMedia3Cues && !string.IsNullOrEmpty(format.Codecs) ? format.Codecs : mime;
        }

        /// HLS transport streams get a CEA-608 track even when the stream carries no captions; one the playlist never
        /// declared has no language and no name, and would only add an empty choice to the subtitle menu.
        private static bool IsCaptionPlaceholder(string mime, Format format) =>
            (mime == MimeTypes.ApplicationCea608 || mime == MimeTypes.ApplicationCea708) &&
            string.IsNullOrWhiteSpace(format.Label) && (string.IsNullOrWhiteSpace(format.Language) || format.Language == "und");

        private static bool IsBitmapSubtitle(string mime) =>
            mime == MimeTypes.ApplicationPgs || mime == MimeTypes.ApplicationVobsub || mime == MimeTypes.ApplicationDvbsubs;

        private static CoreTrackInfo Describe(int index, Format format)
        {
            var language = string.IsNullOrWhiteSpace(format.Language) || format.Language == "und" ? null : format.Language;
            // The container's own title ("Commentary", "Forced", "SDH") when it has one: core's track rules read it.
            var label = string.IsNullOrWhiteSpace(format.Label) ? null : format.Label.Trim();
            if (label == null && language != null)
            {
                try { label = CultureInfo.GetCultureInfo(language).NativeName; }
                catch (CultureNotFoundException) { label = language; }
            }
            return new CoreTrackInfo { Index = index, Language = language, Label = label ?? "Track " + (index + 1) };
        }

        private void StartPolling()
        {
            if (polling) return;
            polling = true;
            MainLooper.Handler.PostDelayed(poll, PollMs);
        }

        private void StopPolling()
        {
            polling = false;
            MainLooper.Handler.RemoveCallbacks(poll);
        }

        private void Poll()
        {
            if (!polling || player == null) { polling = false; return; }
            Publish();
            CheckSeekLanded();
            MainLooper.Handler.PostDelayed(poll, PollMs);
        }

        /// A seek has landed once the player is READY (or ENDED) again after it. Media3 reports the seek as BUFFERING
        /// first; a seek inside the buffer may skip that, so READY 300 ms after the seek also counts.
        private void CheckSeekLanded()
        {
            var seek = pendingSeek;
            var current = player;
            if (seek == null || current == null) return;
            var playbackState = current.PlaybackState;
            if (playbackState == Exo.StateBuffering) { seekSawBuffering = true; return; }
            if (playbackState == Exo.StateEnded ||
                (playbackState == Exo.StateReady && (seekSawBuffering || Environment.TickCount64 - seekStartedAt >= 300)))
            {
                pendingSeek = null;
                seek.TrySetResult(true);
            }
        }

        // ---------------- listener callbacks (main thread) ----------------

        private void OnPlaybackStateChanged(int playbackState)
        {
            if (playbackState == Exo.StateReady)
            {
                pendingReady?.TrySetResult(true);
                if (player != null) { ReadDuration(player); ReadVideoFormat(player); }
            }
            else if (playbackState == Exo.StateEnded)
            {
                // An open whose start position is at or past the end goes BUFFERING -> ENDED without READY: the open
                // continues and restarts from 0 (OpenCoreAsync).
                pendingReady?.TrySetResult(true);
            }
            // A cue delayed past the end of the file is never cleared by Media3: clear it with the end.
            if (playbackState == Exo.StateEnded && selectedSubtitle.HasValue)
                RaiseCue(Ru7100.Core.Playback.SubtitleCue.Clear);
            // State first, so a seek that completes here returns with State already Playing or Paused.
            Publish();
            CheckSeekLanded();
        }

        private void OnPlayerError(PlaybackException error)
        {
            var code = error.ErrorCode;
            var message = error.ErrorCodeName + ": " + error.Message;
            Log("player error " + message + (error.Cause != null ? " (" + error.Cause.Message + ")" : ""));
            var ready = pendingReady;
            if (ready != null)
            {
                pendingReady = null;
                ready.TrySetException(new PlaybackFailure(code, message));
                return;
            }
            pendingSeek?.TrySetException(new InvalidOperationException(message));
            pendingSeek = null;
            if (code == PlaybackException.ErrorCodeDecodingResourcesReclaimed && InBackground)
            {
                // Another app took the decoder while we were away: reopen on return instead of ending the session unseen.
                var position = PositionMs;
                ReleasePlayer();
                lock (gate)
                {
                    interruption = "ResourceReclaimed";
                    overrideState = CorePlayerState.Paused;
                    positionMs = position;
                }
                releasedForBackground = true;
                Publish();
                return;
            }
            lock (gate)
            {
                overrideState = CorePlayerState.Error;
                lastError = message;
            }
            Publish();
        }

        private void OnPlayWhenReadyChanged(bool playWhenReady, int reason)
        {
            // Logged only, not recorded as an interruption: after a lost audio focus or unplugged headphones the player is
            // still prepared and Play resumes it, while core reads any recorded interruption as lost media and reopens
            // the source on the next return from the background (PlaybackSession.ReconcileAfterForegroundAsync).
            if (!playWhenReady && (reason == Exo.PlayWhenReadyChangeReasonAudioFocusLoss || reason == Exo.PlayWhenReadyChangeReasonAudioBecomingNoisy))
                Log("playback paused by the system: " + (reason == Exo.PlayWhenReadyChangeReasonAudioFocusLoss ? "audio focus lost" : "audio output unplugged"));
            Publish();
        }

        private void OnTracksChanged(Tracks tracks)
        {
            // Before the open completes the lists are read once at READY; later changes are selections (or HLS
            // renditions arriving), read again so the selected index follows.
            if (pendingReady != null || state == CorePlayerState.Preparing)
                return;
            ReadTracks(tracks);
        }

        private void OnCues(CueGroup group)
        {
            if (!selectedSubtitle.HasValue)
                return;
            var cues = group.Cues;
            var count = cues?.Size() ?? 0;
            var text = new StringBuilder();
            for (var i = 0; i < count; i++)
            {
                var line = ((Cue)cues.Get(i)).Text?.ToString();
                if (string.IsNullOrWhiteSpace(line)) continue;   // bitmap cues carry no text
                if (text.Length > 0) text.Append('\n');
                text.Append(line);
            }
            if (text.Length == 0)
            {
                RaiseCue(Ru7100.Core.Playback.SubtitleCue.Clear);
                return;
            }
            var startUs = group.PresentationTimeUs;
            RaiseCue(new SubtitleCue
            {
                Text = text.ToString(),
                // Media time of the cue (the offset is not in it). Media3 sends an explicit clear when it ends, so no
                // duration is given and core holds the cue until then.
                StartMs = startUs >= 0 ? startUs / 1000 : PositionMs,
                DurationMs = 0,
                Embedded = true,
            });
        }

        private void RaiseCue(SubtitleCue cue)
        {
            try { SubtitleCue?.Invoke(this, cue); }
            catch (Exception error) { Log("subtitle handler: " + error.Message); }
        }

        private void OnVideoSizeChanged(VideoSize size)
        {
            if (size.Width > 0 && size.Height > 0)
                SetAspect(size.Width * (size.PixelWidthHeightRatio > 0 ? size.PixelWidthHeightRatio : 1f) / size.Height);
            if (player != null) ReadVideoFormat(player);
        }

        // ---------------- video area ----------------

        private void SetAspect(float aspect)
        {
            if (aspect <= 0 || Math.Abs(aspect - videoAspect) < 0.001f) return;
            videoAspect = aspect;
            ApplyVideoLayout();
        }

        private void WatchParent(View parent)
        {
            if (surfaceParent == parent) return;
            layoutWatcher = layoutWatcher ?? new LayoutWatcher(this);
            surfaceParent?.RemoveOnLayoutChangeListener(layoutWatcher);
            surfaceParent = parent;
            parent.AddOnLayoutChangeListener(layoutWatcher);
        }

        /// Main thread: sizes the SurfaceView to the video's aspect inside the screen or the requested area (1920×1080
        /// frame coordinates, mapped to the parent the way the stage maps its frame: uniform scale, centred).
        private void ApplyVideoLayout()
        {
            var view = surface;
            if (view == null) return;
            if (surfaceParent == null && view.Parent is View p) WatchParent(p);
            var parent = surfaceParent;
            if (parent == null || parent.Width <= 0 || parent.Height <= 0) return;
            double width = parent.Width, height = parent.Height;
            double ax = 0, ay = 0, aw = width, ah = height;
            if (roi.HasValue)
            {
                var scale = Math.Min(width / Ru7100.Core.Ui.UiFrame.Width, height / Ru7100.Core.Ui.UiFrame.Height);
                var ox = (width - Ru7100.Core.Ui.UiFrame.Width * scale) / 2;
                var oy = (height - Ru7100.Core.Ui.UiFrame.Height * scale) / 2;
                var r = roi.Value;
                ax = ox + r.x * scale; ay = oy + r.y * scale; aw = r.w * scale; ah = r.h * scale;
            }
            double vw = aw, vh = ah;
            if (videoAspect > 0)
            {
                if (aw / ah > videoAspect) vw = ah * videoAspect;
                else vh = aw / videoAspect;
            }
            var left = (int)Math.Round(ax + (aw - vw) / 2);
            var top = (int)Math.Round(ay + (ah - vh) / 2);
            var w = Math.Max(1, (int)Math.Round(vw));
            var h = Math.Max(1, (int)Math.Round(vh));
            if (view.LayoutParameters is FrameLayout.LayoutParams current && current.Width == w && current.Height == h && current.LeftMargin == left && current.TopMargin == top)
                return;
            view.LayoutParameters = new FrameLayout.LayoutParams(w, h, GravityFlags.Left | GravityFlags.Top) { LeftMargin = left, TopMargin = top };
        }

        private sealed class LayoutWatcher : Java.Lang.Object, View.IOnLayoutChangeListener
        {
            private readonly Media3PlayerBackend owner;
            public LayoutWatcher(Media3PlayerBackend owner) => this.owner = owner;

            public void OnLayoutChange(View v, int left, int top, int right, int bottom, int oldLeft, int oldTop, int oldRight, int oldBottom)
            {
                if (v == owner.surfaceParent && (right - left != oldRight - oldLeft || bottom - top != oldBottom - oldTop))
                    // Not inside the layout pass that reported it: changing layout params there is ignored.
                    MainLooper.Handler.Post(owner.ApplyVideoLayout);
            }
        }

        // ---------------- plumbing ----------------

        private sealed class Listener : Java.Lang.Object, IPlayerListener
        {
            private readonly Media3PlayerBackend owner;
            public Listener(Media3PlayerBackend owner) => this.owner = owner;

            // Every callback comes on the main looper (the player's application looper), and only from the current
            // player: a released player's listener is removed first.
            public void OnPlaybackStateChanged(int playbackState) => Guard(() => owner.OnPlaybackStateChanged(playbackState));
            public void OnPlayerError(PlaybackException error) => Guard(() => owner.OnPlayerError(error));
            public void OnPlayWhenReadyChanged(bool playWhenReady, int reason) => Guard(() => owner.OnPlayWhenReadyChanged(playWhenReady, reason));
            public void OnIsPlayingChanged(bool isPlaying) => Guard(owner.Publish);
            public void OnPlaybackSuppressionReasonChanged(int playbackSuppressionReason) => Guard(owner.Publish);
            public void OnTracksChanged(Tracks tracks) => Guard(() => owner.OnTracksChanged(tracks));
            public void OnCues(CueGroup cueGroup) => Guard(() => owner.OnCues(cueGroup));
            public void OnVideoSizeChanged(VideoSize videoSize) => Guard(() => owner.OnVideoSizeChanged(videoSize));
            public void OnTimelineChanged(Timeline timeline, int reason) => Guard(() => { if (owner.player != null) owner.ReadDuration(owner.player); });
            public void OnPositionDiscontinuity(PlayerPositionInfo oldPosition, PlayerPositionInfo newPosition, int reason) => Guard(owner.Publish);

            private void Guard(Action action)
            {
                try { action(); }
                catch (Exception error) { owner.Log("listener: " + error.GetType().Name + " " + error.Message); }
            }
        }

        private sealed class PlaybackFailure : Exception
        {
            public PlaybackFailure(int code, string message) : base(message) => Code = code;
            public int Code { get; }
        }

        private void OnMain(Action action)
        {
            void Run()
            {
                if (disposed) return;
                try { action(); }
                catch (Exception error) { Log("player: " + error.GetType().Name + " " + error.Message); }
            }
            var post = Post;
            if (MainLooper.IsCurrent || post == null) MainLooper.Run(Run);
            else PostOrFallback(post, Run);
        }

        /// A dispatcher that throws (not yet available) must never lose a command or, from an awaiter, end the
        /// process: the work then goes to the main looper directly.
        private static void PostOrFallback(Action<Action> post, Action work)
        {
            try { post(work); }
            catch (Exception) { MainLooper.Handler.Post(work); }
        }

        /// The first hop of OpenAsync / SeekAsync onto the main thread, through Post like OnMain.
        private MainEntry EnterMain() => new MainEntry(Post);

        private readonly struct MainEntry : System.Runtime.CompilerServices.INotifyCompletion
        {
            private readonly Action<Action> post;
            public MainEntry(Action<Action> post) => this.post = post;
            public MainEntry GetAwaiter() => this;
            public bool IsCompleted => MainLooper.IsCurrent;
            public void OnCompleted(Action continuation)
            {
                if (post != null) PostOrFallback(post, continuation);
                else MainLooper.Handler.Post(continuation);
            }
            public void GetResult() { }
        }

        /// The caller's continuations run on the thread pool, never inline on the main thread.
        private static Task Detached(Task work)
        {
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            work.ContinueWith(t =>
            {
                if (t.IsCanceled) done.TrySetCanceled();
                else if (t.IsFaulted) done.TrySetException(t.Exception.InnerExceptions);
                else done.TrySetResult(true);
            }, TaskScheduler.Default);
            return done.Task;
        }

        private static async Task WithToken(Task task, CancellationToken token)
        {
            if (!token.CanBeCanceled || task.IsCompleted)
            {
                await task.ConfigureAwait(false);
                return;
            }
            var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (token.Register(() => cancelled.TrySetResult(true)))
            {
                if (await Task.WhenAny(task, cancelled.Task).ConfigureAwait(false) != task)
                {
                    _ = task.ContinueWith(t => { var _ = t.Exception; }, TaskScheduler.Default);
                    throw new OperationCanceledException(token);
                }
            }
            await task.ConfigureAwait(false);
        }

        private void Log(string message)
        {
            try { log?.Invoke(message); } catch (Exception) { }
        }

        public void Dispose()
        {
            OnMain(() =>
            {
                ReleasePlayer();
                DetachSurface(surface);
                disposed = true;
            });
        }
    }
}
