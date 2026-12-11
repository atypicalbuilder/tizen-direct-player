using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Android.OS;
using Android.Views;
using AndroidX.Media3.Common;
using AndroidX.Media3.ExoPlayer;
using Org.Dudi.Direct.UI;
using Ru7100.Core.Trailers;
using Ru7100.Core.Ui;

namespace Ru7100.Droid.Ui
{
    /// Lets the main player take the decoder from the trailer before it opens a title (Tizen's TrailerGate).
    public static class AndroidTrailerGate
    {
        /// Called on the main thread at the top of the main player's OpenAsync: stops a trailer at once, no fade.
        public static Action BeforeMainPlayback;
    }

    /// Trailer previews with Media3 in a TextureView placed in the stage at the Trailer node's z-position.
    ///
    /// Same rules as the TV's TizenTrailerPlayer: the official trailer from IMDb (full-length MP4, or HLS), played once
    /// in the node's rect, letterboxed on black, never stretched. Nothing shows until the first frame is rendered;
    /// then the picture fades in linearly over 300 ms (the still art underneath stays until then, so a failure never
    /// shows black) and the sound ramps to 60 % of the player's volume over 1.5 s. Hide fades picture and sound out over
    /// 300 ms and releases the player; a card-sized trailer's picture closes at once (only its sound fades), as on the
    /// TV. Only one trailer plays at a time, never while the main player is busy, and a stopped main player is
    /// released first (decoder sharing). Main thread only; async work runs under a generation number.
    public sealed class AndroidTrailerPlayer : ITrailerPlayer, IDisposable
    {
        public const int PictureFadeMs = 300;
        public const int SoundFadeInMs = 1500;
        public const int FadeOutMs = 300;
        /// Preview sound level as a fraction of the player's full volume.
        public const float DefaultPreviewLevel = 0.6f;
        private const int SoundStepMs = 33;

        private readonly Android.Content.Context context;
        private readonly IUiDispatcher dispatcher;
        private readonly Func<bool> mainBusy;
        private readonly Action releaseMainIfIdle;
        private readonly Action<string> log;
        private readonly ImdbTrailerResolver imdb = new ImdbTrailerResolver();
        internal ImdbTrailerResolver TrailerLookup => imdb;
        private readonly Handler main = new Handler(Looper.MainLooper);
        private readonly Stopwatch clock = new Stopwatch();
        private readonly Stopwatch soundClock = new Stopwatch();
        private readonly Action soundStep;
        private MotionStage stage;
        private VideoFrame frame;
        private TextureView surface;
        private IExoPlayer player;
        private PlayerEvents events;
        private CancellationTokenSource resolving;
        private ImdbTrailer direct;
        private int generation;
        private bool muted;
        private int areaX, areaY, areaW = 1, areaH = 1;
        private bool fadingOut;
        private bool reportEnd;
        private string reportId;
        private double volume, volumeFrom, volumeTo, volumeMs = 1;
        private bool soundRunning;
        private bool disposed;
        private bool suspended;

        // Diagnostics (written on the main thread).
        private string videoId;
        private string state = "idle";
        private string lastError, lastEnd;
        private long resolveMs = -1, prepareMs = -1, firstFrameMs = -1, failedAtMs = -1;
        private int shows, failures;
        private int videoW, videoH;

        /// mainPlayerBusy / releaseMainIfIdle: the decoder-sharing hooks the Tizen trailer player takes.
        public AndroidTrailerPlayer(Android.Content.Context context, IUiDispatcher dispatcher, Func<bool> mainPlayerBusy, Action releaseMainIfIdle, Action<string> log)
        {
            this.context = context ?? throw new ArgumentNullException(nameof(context));
            this.dispatcher = dispatcher ?? new AndroidDispatcher();
            mainBusy = mainPlayerBusy ?? (() => false);
            this.releaseMainIfIdle = releaseMainIfIdle ?? (() => { });
            this.log = log ?? (_ => { });
            soundStep = SoundStep;
            AndroidTrailerGate.BeforeMainPlayback = StopForMainPlayback;
        }

        /// The trailer's first frames are on screen (the UI turns the trailer view compact). Gets the youTubeId given to
        /// Show (may be null). AndroidUiHost wires it to UiServices.ReportTrailerStarted unless set.
        public Action<string> Started { get; set; }

        /// The preview ended by itself (played to its end, or failed). Gets the youTubeId given to Show. AndroidUiHost
        /// wires it to UiServices.ReportTrailerEnded unless set.
        public Action<string> Ended { get; set; }

        /// Preview sound level, 0..1 of the player's full volume.
        public float PreviewLevel { get; set; } = DefaultPreviewLevel;

        /// Trailer frames are on screen.
        public bool ShowingVideo { get; private set; }

        /// The Activity is paused (a panel over the app, Home, another app): nothing may start or keep playing. Setting
        /// it hides the current preview; while it is set, Show, a resolve finishing late and a first frame all stop
        /// there. Android keeps the UI host ticking after onPause (a Tizen app is suspended instead), so a card or
        /// billboard dwell that ends meanwhile would otherwise start a preview behind the panel.
        public bool Suspended
        {
            get => suspended;
            set
            {
                if (suspended == value)
                    return;
                suspended = value;
                if (value && !disposed)
                    Hide();
            }
        }

        /// The stage that shows the video (AndroidUiHost attaches it).
        internal void AttachStage(MotionStage target)
        {
            stage = target;
            if (frame == null)
            {
                frame = new VideoFrame(context);
                surface = new TextureView(context);
                frame.AddView(surface);
                frame.Alpha = 0;
                frame.Visibility = ViewStates.Invisible;
            }
            stage.SetVideoFrame(frame);
        }

        public void Show(string titleId, string youTubeId, int x, int y, int w, int h, bool muted)
        {
            if (disposed)
                return;
            Stop(null);   // a preview still fading out goes at once
            if (suspended)
            {
                // Reported as ended (like a failure), so the page leaves the trailer view instead of waiting over still
                // art for a preview that will not start; it is not asked for again until focus moves.
                videoId = youTubeId;
                state = "suspended: app paused";
                var skipped = generation;
                main.Post(() => { if (skipped == generation && !disposed) Ended?.Invoke(youTubeId); });
                return;
            }
            var gen = generation;
            shows++;
            videoId = youTubeId;
            this.muted = muted;
            SetArea(x, y, w, h);
            if (frame != null)
            {
                // Visible but transparent: the TextureView only creates its surface once it is drawn, and the decoder
                // renders no first frame without one. The picture fades in from alpha 0 once it does.
                frame.Alpha = 0;
                frame.Visibility = ViewStates.Visible;
            }
            direct = null;
            resolveMs = prepareMs = firstFrameMs = failedAtMs = -1;
            lastError = null;
            lastEnd = null;
            if (mainBusy())
            {
                state = "blocked: main playback active";
                return;
            }
            state = "resolving";
            clock.Restart();
            var cts = resolving = new CancellationTokenSource();
            var token = cts.Token;
            Task.Run(async () =>
            {
                try
                {
                    // Full-length trailers from IMDb; titles without one keep their still art.
                    ImdbTrailer full = null;
                    try { full = await imdb.ResolveAsync(titleId, token).ConfigureAwait(false); }
                    catch (Exception error) when (!token.IsCancellationRequested) { log("trailer: imdb " + titleId + ": " + error.Message); }
                    token.ThrowIfCancellationRequested();
                    if (full != null)
                    {
                        dispatcher.Post(() => StartDirect(gen, full));
                        return;
                    }
                    throw new TrailerUnavailableException(TrailerFailure.Unplayable, "No trailer on IMDb.");
                }
                catch (System.OperationCanceledException) when (token.IsCancellationRequested)
                {
                    // Superseded: Stop already moved on.
                }
                catch (Exception error)
                {
                    var message = error is TrailerUnavailableException t ? t.Reason + ": " + t.Message : error.GetType().Name + ": " + error.Message;
                    dispatcher.Post(() => Fail(gen, message));
                }
            });
        }

        /// The Trailer node moved or resized (e.g. the title page's trailer going full screen with the same key).
        /// The stage already follows the node's rect; this keeps the full-screen test current.
        internal void UpdateRect(int x, int y, int w, int h) => SetArea(x, y, w, h);

        private void SetArea(int x, int y, int w, int h)
        {
            areaX = x;
            areaY = y;
            areaW = Math.Max(1, w);
            areaH = Math.Max(1, h);
        }

        /// The trailer covers the whole stage (Home's trailer view, the title page's Trailer button): its picture
        /// fades out. A smaller one (pop-out card, title page header) closes at once.
        private bool FullScreen => areaX <= 0 && areaY <= 0 && areaW >= UiFrame.Width && areaH >= UiFrame.Height;

        private void StartDirect(int gen, ImdbTrailer trailer)
        {
            if (gen != generation || disposed || suspended)
                return;
            direct = trailer;
            resolveMs = clock.ElapsedMilliseconds;
            if (mainBusy())
            {
                state = "blocked: main playback active";
                return;
            }
            try
            {
                releaseMainIfIdle();
                var built = new ExoPlayerBuilder(context).SetHandleAudioBecomingNoisy(false).Build();
                player = built;
                state = "preparing";
                var attributes = new AudioAttributes.Builder().SetUsage(C.UsageMedia).SetContentType(C.AudioContentTypeMovie).Build();
                built.SetAudioAttributes(attributes, false);   // never take audio focus from or for main playback
                built.Volume = 0;
                built.RepeatMode = 0;   // play once
                if (surface != null)
                    built.SetVideoTextureView(surface);
                events = new PlayerEvents(this, gen, built);
                built.AddListener(events);
                var item = new MediaItem.Builder().SetUri(trailer.Url);
                if (trailer.IsHls)
                    item.SetMimeType(MimeTypes.ApplicationM3u8);
                built.SetMediaItem(item.Build());
                built.Prepare();
                built.PlayWhenReady = true;
                frame?.SetVideoAspect(trailer.Height > 0 ? 16f / 9f : 0f);
                log("trailer: imdb " + trailer.TitleId + " " + trailer.VideoId + " " + (trailer.IsHls ? "hls" : trailer.Height + "p mp4") + " " + trailer.RuntimeSeconds + " s");
            }
            catch (Exception error)
            {
                Fail(gen, "start: " + error.GetType().Name + ": " + error.Message);
            }
        }

        // ---- player events (main looper) ----

        private void OnReady(int gen)
        {
            if (gen != generation || player == null || prepareMs >= 0)
                return;
            prepareMs = clock.ElapsedMilliseconds;
            state = "playing";
        }

        private void OnFirstFrame(int gen)
        {
            if (gen != generation || player == null || ShowingVideo)
                return;
            if (suspended)
            {
                Stop("app paused");
                return;
            }
            firstFrameMs = clock.ElapsedMilliseconds;
            ShowingVideo = true;
            if (frame != null)
            {
                frame.Visibility = ViewStates.Visible;
                frame.Animate().Cancel();
                frame.Animate().Alpha(1).SetDuration(PictureFadeMs).SetInterpolator(new Android.Views.Animations.LinearInterpolator()).Start();
            }
            RampSound(PreviewLevel, SoundFadeInMs);
            Started?.Invoke(videoId);
        }

        private void OnVideoSize(int gen, int width, int height, float pixelRatio)
        {
            if (gen != generation || width <= 0 || height <= 0)
                return;
            videoW = width;
            videoH = height;
            frame?.SetVideoAspect(width * (pixelRatio > 0 ? pixelRatio : 1f) / height);
        }

        private void OnEnded(int gen)
        {
            if (gen != generation || player == null || fadingOut)
                return;
            FadeOut("completed", report: true);
        }

        private void OnError(int gen, string message)
        {
            if (gen != generation)
                return;
            Fail(gen, "player: " + message);
        }

        // ---- controls ----

        public void SetMuted(bool muted)
        {
            if (this.muted == muted)
                return;
            this.muted = muted;
            // The ramp keeps its level while muted; unmuting applies the current level.
            ApplyVolume();
        }

        public void Hide()
        {
            if (player != null && ShowingVideo && !fadingOut)
            {
                FadeOut(null, false);
                return;
            }
            if (fadingOut)
                return;   // already on its way out
            Stop(null);
            if (videoId != null && state != "ended" && !state.StartsWith("error", StringComparison.Ordinal))
                state = "hidden";
        }

        /// Stops at once with no fade, for main playback (also AndroidTrailerGate.BeforeMainPlayback).
        public void StopForMainPlayback()
        {
            if (AndroidDispatcher.IsMainThread)
                Stop("main playback");
            else
                using (var done = new ManualResetEventSlim())
                {
                    main.Post(() => { try { Stop("main playback"); } finally { done.Set(); } });
                    done.Wait(2000);
                }
        }

        /// Fades out, then releases. `report`: the preview ended by itself (tell the UI).
        private void FadeOut(string reason, bool report)
        {
            generation++;   // pending resolve work and late events stop here
            CancelResolve();
            fadingOut = true;
            lastEnd = reason ?? lastEnd;
            reportEnd = report;
            reportId = videoId;
            state = report ? "ending" : "fading out";
            var finishGen = generation;
            if (frame != null)
            {
                frame.Animate().Cancel();
                if (FullScreen)
                    frame.Animate().Alpha(0).SetDuration(FadeOutMs).SetInterpolator(new Android.Views.Animations.LinearInterpolator()).Start();
                else
                {
                    frame.Alpha = 0;   // a card-sized hole closes at once; only the sound fades
                    frame.Visibility = ViewStates.Invisible;
                }
            }
            RampSound(0, FadeOutMs);
            main.PostDelayed(() =>
            {
                if (finishGen != generation || !fadingOut)
                    return;
                var report = reportEnd;
                var id = reportId;
                Stop(null);
                state = report ? "ended" : "hidden";
                if (report)
                    Ended?.Invoke(id);
            }, FadeOutMs);
        }

        private void RampSound(double to, double ms)
        {
            volumeFrom = volume;
            volumeTo = to;
            volumeMs = Math.Max(1, ms);
            soundClock.Restart();
            if (!soundRunning)
            {
                soundRunning = true;
                main.Post(soundStep);
            }
        }

        private void SoundStep()
        {
            if (!soundRunning)
                return;
            var v = Math.Min(1, soundClock.Elapsed.TotalMilliseconds / volumeMs);
            volume = volumeFrom + (volumeTo - volumeFrom) * v;
            ApplyVolume();
            if (v < 1)
                main.PostDelayed(soundStep, SoundStepMs);
            else
                soundRunning = false;
        }

        private void ApplyVolume()
        {
            if (player == null)
                return;
            try { player.Volume = muted ? 0f : (float)Math.Max(0, Math.Min(1, volume)); }
            catch (Exception error) { lastError = "volume: " + error.Message; }
        }

        private void CancelResolve()
        {
            var cts = resolving;
            resolving = null;
            if (cts != null)
            {
                try { cts.Cancel(); }
                catch (ObjectDisposedException) { }
            }
        }

        /// Ends the current preview at once (no fade) and invalidates pending work.
        private void Stop(string reason)
        {
            generation++;
            CancelResolve();
            soundRunning = false;
            main.RemoveCallbacks(soundStep);
            fadingOut = false;
            reportEnd = false;
            var old = player;
            player = null;
            if (old != null)
            {
                Release(old);
                if (reason != null)
                {
                    lastEnd = reason;
                    state = "released: " + reason;
                }
            }
            volume = 0;
            ShowingVideo = false;
            if (frame != null)
            {
                frame.Animate().Cancel();
                frame.Alpha = 0;
                frame.Visibility = ViewStates.Invisible;
            }
        }

        private void Fail(int gen, string message)
        {
            if (gen != generation)
                return;
            failures++;
            failedAtMs = SafePosition();
            var id = videoId;
            Stop(null);
            lastError = message;
            state = "error";
            log("trailer: " + id + " failed: " + message);
            Ended?.Invoke(id);   // the page leaves the trailer view instead of waiting over still art
        }

        private long SafePosition()
        {
            try { return player?.CurrentPosition ?? 0; }
            catch (Exception) { return 0; }
        }

        private void Release(IExoPlayer old)
        {
            try
            {
                if (events != null)
                    old.RemoveListener(events);
                old.ClearVideoTextureView(surface);
                old.Stop();
                old.Release();
            }
            catch (Exception error) { log("trailer: release: " + error.Message); }
            events = null;
        }

        /// Trailer diagnostics for the admin API (dev.diagnostics → platform.ui.trailer); same fields as the TV's.
        /// ExoPlayer may only be touched on the main thread, so a call from elsewhere hops there (up to 1 s).
        public object Diagnostics
        {
            get
            {
                if (AndroidDispatcher.IsMainThread)
                    return Snapshot();
                object result = null;
                using (var done = new ManualResetEventSlim())
                {
                    main.Post(() => { try { result = Snapshot(); } finally { done.Set(); } });
                    done.Wait(1000);
                }
                return result ?? new { state, videoId, error = "main thread did not answer within 1 s" };
            }
        }

        private object Snapshot() => new
        {
            state,
            videoId,
            muted,
            showingVideo = ShowingVideo,
            coverOpacity = frame == null ? 1 : Math.Round(1 - frame.Alpha, 2),
            volume = Math.Round(volume, 2),
            playerVolume = SafeVolume(),
            previewLevel = PreviewLevel,
            positionMs = SafePosition(),
            resolveMs,
            prepareMs,
            firstFrameMs,
            lastError,
            lastEnd,
            failedAtMs,
            shows,
            failures,
            roi = areaW + "x" + areaH + "@" + areaX + "," + areaY,
            video = videoW > 0 ? videoW + "x" + videoH : null,
            fullScreen = FullScreen,
        };

        private float? SafeVolume()
        {
            try { return player?.Volume; }
            catch (Exception) { return null; }
        }

        public void Dispose()
        {
            if (disposed)
                return;
            Stop(null);
            disposed = true;
            if (AndroidTrailerGate.BeforeMainPlayback == (Action)StopForMainPlayback)
                AndroidTrailerGate.BeforeMainPlayback = null;
            stage?.SetVideoFrame(null);
        }

        /// ExoPlayer events on the main looper, tagged with the generation that created the player.
        private sealed class PlayerEvents : Java.Lang.Object, IPlayerListener
        {
            private readonly AndroidTrailerPlayer owner;
            private readonly int gen;
            private readonly IExoPlayer player;

            public PlayerEvents(AndroidTrailerPlayer owner, int gen, IExoPlayer player)
            {
                this.owner = owner;
                this.gen = gen;
                this.player = player;
            }

            void IPlayerListener.OnRenderedFirstFrame() => owner.OnFirstFrame(gen);

            void IPlayerListener.OnPlaybackStateChanged(int playbackState)
            {
                if (playbackState == 3)
                    owner.OnReady(gen);
                else if (playbackState == 4)
                    owner.OnEnded(gen);
            }

            void IPlayerListener.OnPlayerError(PlaybackException error) => owner.OnError(gen, error?.ErrorCodeName + ": " + error?.Message);

            void IPlayerListener.OnVideoSizeChanged(VideoSize size)
            {
                if (size != null)
                    owner.OnVideoSize(gen, size.Width, size.Height, size.PixelWidthHeightRatio);
            }
        }
    }
}
