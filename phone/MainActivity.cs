using Android.App;
using Android.Content.PM;
using Android.OS;
using Android.Widget;

namespace Direct.Phone
{
    [Activity(Name = "org.dudi.direct.phone.MainActivity", Label = "Direct", MainLauncher = true, Exported = true, Theme = "@style/DirectPhoneTheme",
        ScreenOrientation = ScreenOrientation.Portrait, LaunchMode = LaunchMode.SingleTask)]
    public class MainActivity : Activity
    {
        protected override void OnCreate(Bundle savedInstanceState)
        {
            base.OnCreate(savedInstanceState);
            var text = new TextView(this) { Text = "Direct" };
            SetContentView(text);
        }
    }
}
