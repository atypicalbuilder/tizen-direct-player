using System;
using System.Collections.Generic;
using Android.OS;
using Ru7100.Core.Ui;

namespace Ru7100.Droid.Ui
{
    /// IUiDispatcher on the Android main looper, with the same semantics as Tizen's EcoreDispatcher:
    /// - a post made on the main thread runs inline (it bypasses Hold);
    /// - a post from another thread goes through the looper, and Hold is tested when it runs, not when it is posted:
    ///   while Hold() is true (the launch intro's animated beats) it waits in a queue, drained in order once Hold turns
    ///   false (DrainHeld, called by the host's ticks). A post that runs after the hold ended can overtake items still
    ///   queued until the next drain, exactly as on the TV.
    public sealed class AndroidDispatcher : IUiDispatcher
    {
        public static Func<bool> Hold;

        private static readonly Queue<Action> held = new Queue<Action>();
        private static Handler handler;
        private static bool drainScheduled;

        /// Where failures of posted work are reported (the host sets it; Android's log otherwise).
        public static Action<string> Log;

        /// Told how long each posted action ran (ms), so the host can tell heavy main-thread work.
        public static Action<double> Work;

        private static Handler Main => handler ?? (handler = new Handler(Looper.MainLooper));

        public static bool IsMainThread => Looper.MyLooper() == Looper.MainLooper;

        public void Post(Action action)
        {
            if (action == null)
                return;
            if (IsMainThread)
            {
                action();
                return;
            }
            Main.Post(() =>
            {
                if (Hold != null && Hold())
                {
                    held.Enqueue(action);
                    ScheduleDrain();
                    return;
                }
                Run(action);
            });
        }

        /// Main thread: runs work held during the intro's beats, once the hold is over.
        public static void DrainHeld()
        {
            if (held.Count == 0 || (Hold != null && Hold()))
                return;
            while (held.Count > 0)
                Run(held.Dequeue());
        }

        /// While work is held, check every 33 ms (the TV drains on its 30 Hz tick).
        private static void ScheduleDrain()
        {
            if (drainScheduled)
                return;
            drainScheduled = true;
            Main.PostDelayed(DrainTick, 33);
        }

        private static void DrainTick()
        {
            drainScheduled = false;
            DrainHeld();
            if (held.Count > 0)
                ScheduleDrain();
        }

        private static void Run(Action action)
        {
            var started = Android.OS.SystemClock.UptimeMillis();
            try
            {
                action();
                Work?.Invoke(Android.OS.SystemClock.UptimeMillis() - started);
            }
            catch (Exception error)
            {
                // An exception on the main looper would end the process; report it instead.
                var line = "ui: posted work failed: " + error;
                if (Log != null) Log(line);
                else Android.Util.Log.Error("Direct", line);
            }
        }
    }
}
