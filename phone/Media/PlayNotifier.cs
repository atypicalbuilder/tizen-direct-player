// Notification channels, and the Play on TV progress notification ("Starting Severance on the TV", "Waking the TV…").
using Android.App;
using Android.Content;
using Android.OS;
using Direct.Phone.Client;

namespace Direct.Phone.Media
{
    public static class PlayNotifier
    {
        public const string NowPlayingChannel = "now_playing";
        public const string PlayChannel = "play_on_tv";
        public const int NowPlayingId = 1;
        public const int PlayId = 2;

        public static void CreateChannels(Context context)
        {
            var manager = (NotificationManager)context.GetSystemService(Context.NotificationService);
            var now = new NotificationChannel(NowPlayingChannel, "Playing on the TV", NotificationImportance.Low)
            {
                Description = "The remote for what the TV is playing",
            };
            now.SetShowBadge(false);
            var play = new NotificationChannel(PlayChannel, "Play on TV", NotificationImportance.Low)
            {
                Description = "Waking the TV and starting what you picked",
            };
            play.SetShowBadge(false);
            manager.CreateNotificationChannel(now);
            manager.CreateNotificationChannel(play);
        }

        /// Asks MainActivity to open the remote on arrival (the now-playing notification and media card).
        public const string OpenExtra = "org.dudi.direct.open";
        public const string OpenRemote = "remote";

        /// Opens the app; remote: straight onto the remote sheet. Each kind has its own request code, so neither
        /// pending intent overwrites the other's extras.
        public static PendingIntent OpenApp(Context context, bool remote = false)
        {
            var intent = new Intent(context, typeof(MainActivity)).SetFlags(ActivityFlags.SingleTop | ActivityFlags.NewTask);
            if (remote) intent.PutExtra(OpenExtra, OpenRemote);
            return PendingIntent.GetActivity(context, remote ? 1 : 0, intent, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        }

        public static void Show(Context context, string title, PlayProgress progress)
        {
            if (progress == null) return;
            var manager = (NotificationManager)context.GetSystemService(Context.NotificationService);
            if (progress.Step == PlayStep.Playing)
            {
                // The now-playing notification takes over from here.
                manager.Cancel(PlayId);
                return;
            }
            var failed = progress.Step == PlayStep.Failed;
            var builder = new Notification.Builder(context, PlayChannel)
                .SetSmallIcon(Resource.Drawable.ic_stat_mark)
                .SetColor(Ui.Theme.Accent)
                .SetContentTitle(failed ? "Couldn't start " + (title ?? "it") + " on the TV" : "Starting " + (title ?? "it") + " on the TV")
                .SetContentText(progress.Text)
                .SetContentIntent(OpenApp(context))
                .SetOnlyAlertOnce(true)
                .SetOngoing(!failed)
                .SetAutoCancel(failed)
                .SetCategory(Notification.CategoryProgress);
            if (!failed) builder.SetProgress(0, 0, true);
            manager.Notify(PlayId, builder.Build());
        }

        public static void Cancel(Context context)
        {
            var manager = (NotificationManager)context.GetSystemService(Context.NotificationService);
            manager.Cancel(PlayId);
        }
    }
}
