using System;
using System.Runtime.CompilerServices;
using Android.OS;

namespace Ru7100.Droid.Player
{
    /// The Android main (UI) looper as a post target and an awaitable: `await MainLooper.Switch;` continues on the main
    /// thread (at once when already there). ExoPlayer, views and the SurfaceView are touched only there.
    internal static class MainLooper
    {
        private static Handler handler;

        public static Handler Handler => handler ?? (handler = new Handler(Looper.MainLooper));

        public static bool IsCurrent => Looper.MyLooper() == Looper.MainLooper;

        /// Runs `action` on the main thread: inline when already there, else posted.
        public static void Run(Action action)
        {
            if (IsCurrent) action();
            else Handler.Post(action);
        }

        public static SwitchAwaitable Switch => default;

        public readonly struct SwitchAwaitable : INotifyCompletion
        {
            public SwitchAwaitable GetAwaiter() => this;
            public bool IsCompleted => IsCurrent;
            public void OnCompleted(Action continuation) => Handler.Post(continuation);
            public void GetResult() { }
        }
    }

    /// A reusable Java Runnable for repeating Handler posts (one allocation, not one per post).
    internal sealed class LoopRunnable : Java.Lang.Object, Java.Lang.IRunnable
    {
        private readonly Action action;
        public LoopRunnable(Action action) => this.action = action;
        public void Run() => action();
    }
}
