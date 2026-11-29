using System;
using Android;
using Android.App;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using Direct.Phone.App;
using Direct.Phone.Ui;

namespace Direct.Phone
{
    /// The app's one screen: Home, edge to edge under transparent system bars, with its sheets on top.
    [Activity(Name = "org.dudi.direct.phone.MainActivity", Label = "Direct", MainLauncher = true, Exported = true, Theme = "@style/DirectPhoneTheme",
        ScreenOrientation = ScreenOrientation.Portrait, LaunchMode = LaunchMode.SingleTask,
        WindowSoftInputMode = SoftInput.AdjustNothing,
        ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode | ConfigChanges.Keyboard | ConfigChanges.KeyboardHidden)]
    public class MainActivity : Activity
    {
        private HomeScreen home;

        protected override void OnCreate(Bundle savedInstanceState)
        {
            base.OnCreate(savedInstanceState);
            Window.SetDecorFitsSystemWindows(false);
            home = new HomeScreen(this, TvLink.Instance);
            home.View.SetOnApplyWindowInsetsListener(new Insets(home));
            SetContentView(home.View);
            // Light system icons on the ink page.
            Window.InsetsController?.SetSystemBarsAppearance(0, (int)(WindowInsetsControllerAppearance.LightStatusBars | WindowInsetsControllerAppearance.LightNavigationBars));
            if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu && CheckSelfPermission(Manifest.Permission.PostNotifications) != Permission.Granted)
                RequestPermissions(new[] { Manifest.Permission.PostNotifications }, 1);
            if (savedInstanceState == null) Open(Intent);
        }

        protected override void OnNewIntent(Android.Content.Intent intent)
        {
            base.OnNewIntent(intent);
            Intent = intent;
            Open(intent);
        }

        /// The now-playing notification and media card land on the remote.
        private void Open(Android.Content.Intent intent)
        {
            if (intent?.GetStringExtra(Media.PlayNotifier.OpenExtra) != Media.PlayNotifier.OpenRemote) return;
            intent.RemoveExtra(Media.PlayNotifier.OpenExtra);
            // After the first layout pass, so the sheet is padded for the real navigation bar (insets arrive then).
            home.View.Post(home.OpenRemote);
        }

        protected override void OnStart()
        {
            base.OnStart();
            home.Start();
        }

        protected override void OnStop()
        {
            home.Stop();
            base.OnStop();
        }

#pragma warning disable CS0618, CS0672 // Android 12 (minSdk 31) has no OnBackInvokedDispatcher; 13+ uses SheetHost's callback.
        public override void OnBackPressed()
        {
            if (!home.Back()) base.OnBackPressed();
        }
#pragma warning restore CS0618, CS0672

        private sealed class Insets : Java.Lang.Object, View.IOnApplyWindowInsetsListener
        {
            private readonly HomeScreen home;
            public Insets(HomeScreen home) { this.home = home; }

            public WindowInsets OnApplyWindowInsets(View v, WindowInsets insets)
            {
                var bars = insets.GetInsets(WindowInsets.Type.SystemBars());
                var ime = insets.GetInsets(WindowInsets.Type.Ime());
                home.ApplyInsets(bars.Top, bars.Bottom);
                home.Sheets.SetImeInset(Math.Max(0, ime.Bottom - bars.Bottom));
                return insets;
            }
        }
    }
}
