using System;
using Android.App;
using Android.Runtime;
using Direct.Phone.Media;
using Direct.Phone.Ui;

namespace Direct.Phone.App
{
    /// The process: image cache, notification channels and the one TV link, before any screen or service starts.
    [Application(Name = "org.dudi.direct.phone.PhoneApp")]
    public class PhoneApp : Application
    {
        public PhoneApp(IntPtr handle, JniHandleOwnership transfer) : base(handle, transfer) { }

        public override void OnCreate()
        {
            base.OnCreate();
            Images.Init(this);
            PlayNotifier.CreateChannels(this);
            TvLink.Init(this);
        }
    }
}
