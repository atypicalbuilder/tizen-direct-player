using System;
using Android.Content;
using Android.Media;

namespace Ru7100.Droid.App
{
    /// The launch intro's sting (assets/launch.wav, the same file as the Samsung build), preloaded into a SoundPool at
    /// process start so Play() starts at once with the intro's first frame. Home calls UiServices.LaunchSound once,
    /// when the intro actually starts and the "Launch sound" setting is on; any failure just means silence.
    internal sealed class LaunchSoundPlayer : Java.Lang.Object, SoundPool.IOnLoadCompleteListener
    {
        /// A request that arrives before the file has loaded still plays if the load finishes within this time.
        private const long LateStartMs = 600;
        private readonly SoundPool pool;
        private readonly Action<string> log;
        private int soundId;
        private volatile bool loaded;
        private long requestedAt = -1;

        public LaunchSoundPlayer(Context context, Action<string> log)
        {
            this.log = log;
            try
            {
                var attributes = new AudioAttributes.Builder()
                    .SetUsage(AudioUsageKind.Media)
                    .SetContentType(AudioContentType.Sonification)
                    .Build();
                pool = new SoundPool.Builder().SetMaxStreams(1).SetAudioAttributes(attributes).Build();
                pool.SetOnLoadCompleteListener(this);
                using (var file = context.Assets.OpenFd("launch.wav"))
                    soundId = pool.Load(file, 1);
            }
            catch (Exception error)
            {
                log?.Invoke("launch sound unavailable: " + error.Message);
                pool = null;
            }
        }

        public void Play()
        {
            if (pool == null) return;
            if (!loaded)
            {
                requestedAt = Environment.TickCount64;
                return;
            }
            try { pool.Play(soundId, 1f, 1f, 1, 0, 1f); }
            catch (Exception error) { log?.Invoke("launch sound: " + error.Message); }
        }

        public void OnLoadComplete(SoundPool soundPool, int sampleId, int status)
        {
            if (status != 0)
            {
                log?.Invoke("launch sound failed to load (" + status + ")");
                return;
            }
            loaded = true;
            if (requestedAt >= 0 && Environment.TickCount64 - requestedAt <= LateStartMs)
            {
                requestedAt = -1;
                Play();
            }
        }
    }
}
