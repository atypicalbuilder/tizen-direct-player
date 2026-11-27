using Android.App;
using Android.Content.PM;
using Android.OS;
using Android.Views;

namespace Ru7100.Droid
{
    [Activity(Label = "Direct", MainLauncher = true, Exported = true, Theme = "@android:style/Theme.DeviceDefault.NoActionBar.Fullscreen",
        ScreenOrientation = ScreenOrientation.Landscape, LaunchMode = LaunchMode.SingleTask,
        ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.Keyboard | ConfigChanges.KeyboardHidden | ConfigChanges.Navigation | ConfigChanges.ScreenLayout | ConfigChanges.UiMode | ConfigChanges.Locale | ConfigChanges.LayoutDirection)]
    [IntentFilter(new[] { Android.Content.Intent.ActionMain }, Categories = new[] { Android.Content.Intent.CategoryLauncher, Android.Content.Intent.CategoryLeanbackLauncher })]
    public class MainActivity : Activity
    {
        protected override void OnCreate(Bundle savedInstanceState)
        {
            base.OnCreate(savedInstanceState);
            Window.AddFlags(WindowManagerFlags.KeepScreenOn);
            var view = new View(this);
            view.SetBackgroundColor(Android.Graphics.Color.ParseColor("#0B0E14"));
            SetContentView(view);
        }
    }
}
