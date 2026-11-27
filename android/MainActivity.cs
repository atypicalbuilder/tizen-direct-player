using System;
using Android.App;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;
using Ru7100.Core.Ui;
using Ru7100.Droid.App;
using CorePlayerState = Ru7100.Core.PlayerState;

namespace Ru7100.Droid
{
    /// The app's one screen: a FrameLayout holding, bottom to top, the video SurfaceView (the main player), the UI stage
    /// (AndroidUiHost.View, transparent wherever the frame has no background, so the video shows through on the player
    /// screen), and while launching the splash (the intro's first frame, the amber front chevron on ink, breathing).
    /// All mirroring is done by the app's own layout, so the views are positioned absolutely, left to right.
    /// The process composition (services, player, API) lives in AppProcess and survives this Activity.
    [Activity(Label = "Direct", MainLauncher = true, Exported = true, Theme = "@style/DirectTheme",
        ScreenOrientation = ScreenOrientation.Landscape, LaunchMode = LaunchMode.SingleTask,
        ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.SmallestScreenSize | ConfigChanges.Keyboard | ConfigChanges.KeyboardHidden | ConfigChanges.Navigation | ConfigChanges.ScreenLayout | ConfigChanges.UiMode | ConfigChanges.Locale | ConfigChanges.LayoutDirection | ConfigChanges.Density)]
    [IntentFilter(new[] { Android.Content.Intent.ActionMain }, Categories = new[] { Android.Content.Intent.CategoryLauncher, Android.Content.Intent.CategoryLeanbackLauncher })]
    public class MainActivity : Activity
    {
        private const int Ink = unchecked((int)0xFF0B0E14);
        private const int Amber = unchecked((int)0xFFFFB23E);

        private FrameLayout root;
        private SurfaceView video;
        private View stage;
        private FrameLayout splash;
        private ImageView splashMark;
        private Android.Animation.ObjectAnimator breathing;
        private TextView fatal;

        protected override void OnCreate(Bundle savedInstanceState)
        {
            base.OnCreate(savedInstanceState);
            VolumeControlStream = Android.Media.Stream.Music;
            root = new FrameLayout(this) { LayoutDirection = LayoutDirection.Ltr };
            // Black behind the letterboxed video; every other screen draws its own ink page over it.
            root.SetBackgroundColor(Color.Black);
            video = new SurfaceView(this);
            root.AddView(video, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent, GravityFlags.Left | GravityFlags.Top));
            // The splash covers the cold start only; a relaunch into a warm process shows Home at once.
            if (!AppProcess.Warm)
                ShowSplash();
            SetContentView(root);
            // The views paint everything from here on; a window background would only be overdraw.
            Window.SetBackgroundDrawable(null);
            ApplyImmersiveFlags();
            AppProcess.Attach(this, video);
        }

        private void ApplyImmersiveFlags()
        {
#pragma warning disable CA1422, CS0618 // SystemUiVisibility: the API 26 way; TVs mostly have no bars anyway
            Window.DecorView.SystemUiVisibility = (StatusBarVisibility)(SystemUiFlags.Fullscreen | SystemUiFlags.HideNavigation |
                SystemUiFlags.ImmersiveSticky | SystemUiFlags.LayoutStable | SystemUiFlags.LayoutHideNavigation | SystemUiFlags.LayoutFullscreen);
#pragma warning restore CA1422, CS0618
        }

        public override void OnWindowFocusChanged(bool hasFocus)
        {
            base.OnWindowFocusChanged(hasFocus);
            if (hasFocus) ApplyImmersiveFlags();
        }

        // ---------------- splash ----------------

        /// The intro's first frame, as on the TV (Program.ShowSplash): the mark at 40 × 3.3 = 132 frame px, centred,
        /// amber on ink, breathing between 70 % and 100 % with a 1.6 s period while the services are built.
        private void ShowSplash()
        {
            splash = new FrameLayout(this);
            splash.SetBackgroundColor(new Color(Ink));
            try
            {
                Bitmap bitmap;
                using (var stream = Assets.Open("ui/glyph-" + UiGlyphs.MarkFront + "-" + UiGlyphs.RasterSize(UiGlyphs.MarkFront) + ".png"))
                    bitmap = BitmapFactory.DecodeStream(stream);
                splashMark = new ImageView(this);
                splashMark.SetImageBitmap(bitmap);
                splashMark.SetScaleType(ImageView.ScaleType.FitCenter);
                splashMark.SetColorFilter(new Color(Amber), PorterDuff.Mode.SrcIn);
                var metrics = Resources.DisplayMetrics;
                var scale = Math.Min(metrics.WidthPixels / (double)UiFrame.Width, metrics.HeightPixels / (double)UiFrame.Height);
                var size = (int)Math.Round(Math.Round(UiWordmark.MarkSize * LaunchIntro.Scale) * scale);
                splash.AddView(splashMark, new FrameLayout.LayoutParams(size, size, GravityFlags.Center));
                // 100 % -> 70 % -> 100 % on a cosine (AccelerateDecelerate is half a cosine wave), run by the platform
                // with no managed code per frame.
                breathing = Android.Animation.ObjectAnimator.OfFloat(splashMark, "alpha", 1f, 0.7f);
                breathing.SetDuration(800);
                breathing.RepeatCount = Android.Animation.ValueAnimator.Infinite;
                breathing.RepeatMode = Android.Animation.ValueAnimatorRepeatMode.Reverse;
                breathing.SetInterpolator(new Android.Views.Animations.AccelerateDecelerateInterpolator());
                breathing.Start();
            }
            catch (Exception error) { AppProcess.Trace("splash: " + error.Message); }
            root.AddView(splash, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        }

        /// Settles the splash at full strength before the UI is built (building holds the main thread, and a frozen
        /// half-faded mark would read as a hitch).
        internal void StopBreathing()
        {
            breathing?.Cancel();
            breathing = null;
            if (splashMark != null) splashMark.Alpha = 1f;
        }

        /// Removes the splash once the stage has drawn its first frame under it.
        internal void HideSplashAfterNextFrame()
        {
            var cover = splash;
            if (cover == null) return;
            root.PostOnAnimation(new Java.Lang.Runnable(() => root.PostOnAnimation(new Java.Lang.Runnable(() =>
            {
                StopBreathing();
                root.RemoveView(cover);
                if (splash == cover) { splash = null; splashMark = null; }
            }))));
        }

        // ---------------- composition hooks ----------------

        /// Places the UI stage above the video and below the splash.
        internal void SetStage(View view)
        {
            if (stage == view) return;
            if (stage != null) root.RemoveView(stage);
            stage = view;
            if (view.Parent is ViewGroup old) old.RemoveView(view);
            view.LayoutDirection = LayoutDirection.Ltr;
            root.AddView(view, 1, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent, GravityFlags.Left | GravityFlags.Top));
            view.RequestFocus();
        }

        /// The screen stays on only while a title is starting or playing, so the screensaver can run on Home or in a
        /// long pause.
        internal void OnPlayerState(CorePlayerState state)
        {
            var on = state == CorePlayerState.Playing || state == CorePlayerState.Buffering || state == CorePlayerState.Preparing;
            if (root != null && root.KeepScreenOn != on) root.KeepScreenOn = on;
        }

        /// Back on Home: leave the app by moving the task back, as the TV lowers its window. The Activity, its UI host
        /// and Home stay, so a relaunch is a resume (focus, rows and art as they were); onStop still saves and arms the
        /// trim. Finishes only if the task could not be moved.
        internal void ExitToBackground()
        {
            AppProcess.ExitedWithBack();
            if (!MoveTaskToBack(true))
                Finish();
        }

        /// Keeps the app open with the error on screen instead of silently returning to the launcher.
        internal void ShowFatal(Exception error)
        {
            try
            {
                StopBreathing();
                if (fatal == null)
                {
                    fatal = new TextView(this);
                    fatal.SetBackgroundColor(Color.Black);
                    fatal.SetTextColor(Color.White);
                    fatal.SetTextSize(Android.Util.ComplexUnitType.Px, 26f * Resources.DisplayMetrics.HeightPixels / UiFrame.Height);
                    var pad = (int)(60f * Resources.DisplayMetrics.HeightPixels / UiFrame.Height);
                    fatal.SetPadding(pad, pad, pad, pad);
                    root.AddView(fatal, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
                }
                fatal.Text = "Startup error\n" + error;
            }
            catch (Exception) { }
        }

        // ---------------- keys and lifecycle ----------------

        /// Remote and keyboard keys go to the UI host (it consumes DOWN and UP of every key it maps, Back included, so
        /// the system never finishes the Activity on its own); volume, mute, Home and power fall through to the system.
        public override bool DispatchKeyEvent(KeyEvent e)
        {
            if (fatal == null && AppProcess.DispatchKey(e))
                return true;
            return base.DispatchKeyEvent(e);
        }

        protected override void OnStart()
        {
            base.OnStart();
            AppProcess.OnStarted(this);
        }

        protected override void OnResume()
        {
            base.OnResume();
            AppProcess.OnForeground(this);
        }

        protected override void OnPause()
        {
            AppProcess.OnBackground(this);
            base.OnPause();
        }

        protected override void OnStop()
        {
            AppProcess.OnStopped(this);
            base.OnStop();
        }

        protected override void OnDestroy()
        {
            StopBreathing();
            AppProcess.Detach(this, video);
            base.OnDestroy();
        }
    }
}
