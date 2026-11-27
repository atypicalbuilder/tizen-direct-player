// CONTRACT STUB (track A implements; track B composes against it). Mirrors TvUiHost's public surface.
using System;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Views;
using Ru7100.Core.Ui;

namespace Ru7100.Droid.Ui
{
    /// Runs the shared UI (TvShell, UiLayout) on Android: builds the target frame once per change and hands it to the
    /// Java motion stage, which animates on the UI thread's Choreographer with no managed code per frame.
    public sealed class AndroidUiHost : IDisposable, Ru7100.Core.App.IUiDevTools
    {
        public AndroidUiHost(Activity activity, UiServices services, string posterCacheDirectory, Action exitApp, AndroidTrailerPlayer trailers = null)
            => throw new NotImplementedException();

        /// The stage view (1920x1080 scaled to the surface). Transparent wherever the frame has no background, so a
        /// video SurfaceView placed below it shows through.
        public View View => throw new NotImplementedException();
        public TvShell Shell => throw new NotImplementedException();
        public ITrailerPlayer Trailers => throw new NotImplementedException();
        public bool TrailersSupported => throw new NotImplementedException();
        public object PosterStats => throw new NotImplementedException();
        public UiPerfStats Perf => throw new NotImplementedException();
        /// Called with launch-trace lines such as "intro: done" (the host's launch profile listens for them).
        public Action<string> Trace { get; set; }

        public void Start(Screen root) => throw new NotImplementedException();
        /// Remote and keyboard keys. Returns true when consumed (DOWN and UP of every mapped key), false for keys the
        /// system should handle (volume, mute, home, power).
        public bool DispatchKey(KeyEvent e) => throw new NotImplementedException();
        public void Repaint() => throw new NotImplementedException();
        /// After onResume or a surface re-creation: rebind and redraw everything.
        public void Invalidate() => throw new NotImplementedException();
        /// Light snapshot for the diagnostics command; full adds the stacking dump.
        public object Diagnostics(bool full) => throw new NotImplementedException();

        public Task<object> KeyAsync(RemoteKey key, int repeat, int gapMs, int settleMs, CancellationToken token) => throw new NotImplementedException();
        public Task<object> FrameAsync(bool nodes, bool overflow, bool reset, CancellationToken token) => throw new NotImplementedException();
        public void Dispose() { }
    }

    /// IUiDispatcher on the Android main looper, with the same Hold semantics as Tizen's EcoreDispatcher (posted
    /// work is held during the launch intro's beats).
    public sealed class AndroidDispatcher : IUiDispatcher
    {
        public static Func<bool> Hold;
        public void Post(Action action) => throw new NotImplementedException();
        public static void DrainHeld() => throw new NotImplementedException();
    }

    /// Trailer previews with Media3 in a TextureView placed in the stage at the Trailer node's z-position.
    public sealed class AndroidTrailerPlayer : ITrailerPlayer, IDisposable
    {
        /// mainPlayerBusy / releaseMainIfIdle: the decoder-sharing hooks the Tizen trailer player takes.
        public AndroidTrailerPlayer(Android.Content.Context context, IUiDispatcher dispatcher, Func<bool> mainPlayerBusy, Action releaseMainIfIdle, Action<string> log)
            => throw new NotImplementedException();
        public void Show(string titleId, string youTubeId, int x, int y, int w, int h, bool muted) => throw new NotImplementedException();
        public void SetMuted(bool muted) => throw new NotImplementedException();
        public void Hide() => throw new NotImplementedException();
        public void Dispose() { }
    }
}
