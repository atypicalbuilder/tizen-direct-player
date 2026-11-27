using System;
using Android.App;
using Android.Content;
using Android.Runtime;

namespace Ru7100.Droid.App
{
    /// Process start: crash hooks, the log, the run log and the launch sound, before any Activity exists. The
    /// composition itself is built by the first MainActivity (AppProcess.Attach), since the player needs its surface.
    /// Memory callbacks come here rather than to the Activity, so they also arrive while no Activity exists (after
    /// Back, the process stays cached with the engine warm). The application element's attributes live in AndroidManifest.xml.
    [Application]
    public sealed class DirectApplication : Application
    {
        public DirectApplication(IntPtr handle, JniHandleOwnership ownership) : base(handle, ownership) { }

        public override void OnCreate()
        {
            base.OnCreate();
            AppProcess.InitProcess(this);
        }

        public override void OnTrimMemory(TrimMemory level)
        {
            base.OnTrimMemory(level);
            AppProcess.OnTrimMemory(level);
        }

        public override void OnLowMemory()
        {
            base.OnLowMemory();
            AppProcess.OnLowMemory();
        }
    }
}
