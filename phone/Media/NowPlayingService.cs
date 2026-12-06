// The now-playing notification: a media session in a foreground service (type mediaPlayback), like a cast app's.
// It shows what the TV plays (the episode still, the title, the TV's name, a seek bar) with back 10 s, play/pause,
// forward 10 s and next episode, and its buttons call the TV's API. The phone's volume buttons step the TV's volume. It follows TvLink's one status.wait loop, starts
// when playback is seen, and stops when playback ends or the TV becomes unreachable.
using System;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Media;
using Android.Media.Session;
using Android.OS;
using Android.Util;
using Direct.Phone.App;
using Direct.Phone.Client;
using Direct.Phone.Ui;

namespace Direct.Phone.Media
{
    [Service(Name = "org.dudi.direct.phone.NowPlayingService", Exported = false, ForegroundServiceType = ForegroundService.TypeMediaPlayback)]
    public class NowPlayingService : Service
    {
        private const string ActionToggle = "org.dudi.direct.phone.action.TOGGLE";
        private const string ActionBack = "org.dudi.direct.phone.action.BACK10";
        private const string ActionForward = "org.dudi.direct.phone.action.FWD10";
        private const string ActionNext = "org.dudi.direct.phone.action.NEXT";
        private const string CustomBack = "back10";
        private const string CustomForward = "fwd10";
        private const string CustomNext = "next";

        private MediaSession session;
        private TvLink link;
        private Bitmap art;
        private string artFor;
        private bool foreground;

        public static bool Running { get; private set; }

        /// Starts the service if it is not running (from the app while it is on screen, so the start is allowed).
        public static void Ensure(Context context)
        {
            if (Running) return;
            try { context.StartForegroundService(new Intent(context, typeof(NowPlayingService))); }
            catch (Exception error) { Log.Warn(TvLink.Tag, "now-playing service not started: " + error.Message); }
        }

        public override IBinder OnBind(Intent intent) => null;

        public override void OnCreate()
        {
            base.OnCreate();
            Running = true;
            link = TvLink.Instance;
            session = new MediaSession(this, "Direct");
            session.SetCallback(new Callback(link));
            // The phone's volume buttons change the TV's volume while the TV plays, like a cast app's.
            session.SetPlaybackToRemote(new TvVolume(link));
            session.SetSessionActivity(PlayNotifier.OpenApp(this, remote: true));
            session.Active = true;
            link.Changed += OnChanged;
            link.Attach("media");
        }

        public override StartCommandResult OnStartCommand(Intent intent, StartCommandFlags flags, int startId)
        {
            // Always go to the foreground first: a started foreground service must, even when it stops right after.
            if (!foreground)
            {
                StartForeground(PlayNotifier.NowPlayingId, Build(link.Now), ForegroundService.TypeMediaPlayback);
                foreground = true;
            }
            switch (intent?.Action)
            {
                case ActionToggle: link.TogglePause(); break;
                case ActionBack: link.SeekBy(-10); break;
                case ActionForward: link.SeekBy(10); break;
                case ActionNext: link.NextEpisode(); break;
            }
            Update();
            return StartCommandResult.NotSticky;
        }

        public override void OnDestroy()
        {
            Running = false;
            link.Changed -= OnChanged;
            link.Detach("media");
            session.Active = false;
            session.Release();
            base.OnDestroy();
        }

        private void OnChanged(LinkChange change)
        {
            if ((change & (LinkChange.Status | LinkChange.Link | LinkChange.Snapshot)) != 0) Update();
        }

        private void Update()
        {
            var now = link.Now;
            if (now == null)
            {
                // Playback ended, or the TV became unreachable.
                StopForeground(StopForegroundFlags.Remove);
                foreground = false;
                StopSelf();
                return;
            }
            UpdateSession(now);
            var manager = (NotificationManager)GetSystemService(NotificationService);
            manager.Notify(PlayNotifier.NowPlayingId, Build(now));
            LoadArt(now);
        }

        private string Subtitle(TvSession now)
        {
            var episode = Formats.Episode(now.Season, now.Episode);
            return (episode == null ? "" : episode + Formats.Sep) + link.TvName;
        }

        private void UpdateSession(TvSession now)
        {
            var meta = new MediaMetadata.Builder()
                .PutString(MediaMetadata.MetadataKeyTitle, now.Name ?? "Playing")
                .PutString(MediaMetadata.MetadataKeyArtist, Subtitle(now))
                .PutString(MediaMetadata.MetadataKeyDisplaySubtitle, Subtitle(now))
                .PutLong(MediaMetadata.MetadataKeyDuration, Math.Max(0, now.DurationMs));
            if (art != null) meta.PutBitmap(MediaMetadata.MetadataKeyArt, art).PutBitmap(MediaMetadata.MetadataKeyAlbumArt, art);
            session.SetMetadata(meta.Build());

            var code = now.IsPlaying ? PlaybackStateCode.Playing : now.IsPaused ? PlaybackStateCode.Paused : PlaybackStateCode.Buffering;
            // Android 13+ draws the buttons from this state: play/pause in the middle, the first custom action in the
            // "previous" slot (no skip-to-previous), the second in the "next" slot, the third beside them.
            var state = new PlaybackState.Builder()
                .SetActions(PlaybackState.ActionPlay | PlaybackState.ActionPause | PlaybackState.ActionPlayPause | PlaybackState.ActionSeekTo)
                .SetState(code, link.PositionNow(), now.IsPlaying ? 1f : 0f, SystemClock.ElapsedRealtime())
                .AddCustomAction(new PlaybackState.CustomAction.Builder(CustomBack, "Back 10 seconds", Resource.Drawable.ic_back10).Build())
                .AddCustomAction(new PlaybackState.CustomAction.Builder(CustomForward, "Forward 10 seconds", Resource.Drawable.ic_fwd10).Build());
            if (now.IsSeries) state.AddCustomAction(new PlaybackState.CustomAction.Builder(CustomNext, "Next episode", Resource.Drawable.ic_next).Build());
            session.SetPlaybackState(state.Build());
        }

        private Notification Build(TvSession now)
        {
            var playing = now?.IsPlaying ?? false;
            var builder = new Notification.Builder(this, PlayNotifier.NowPlayingChannel)
                .SetSmallIcon(Resource.Drawable.ic_stat_mark)
                .SetColor(Ui.Theme.Accent)
                .SetContentTitle(now?.Name ?? "Direct")
                .SetContentText(now == null ? link.TvName : Subtitle(now))
                .SetContentIntent(PlayNotifier.OpenApp(this, remote: true))
                .SetOngoing(true)
                .SetShowWhen(false)
                .SetOnlyAlertOnce(true)
                .SetVisibility(NotificationVisibility.Public)
                .SetCategory(Notification.CategoryTransport)
                .AddAction(Action(Resource.Drawable.ic_back10, "Back 10 seconds", ActionBack, 1))
                .AddAction(Action(playing ? Resource.Drawable.ic_pause : Resource.Drawable.ic_play, playing ? "Pause" : "Play", ActionToggle, 2))
                .AddAction(Action(Resource.Drawable.ic_fwd10, "Forward 10 seconds", ActionForward, 3))
                .AddAction(Action(Resource.Drawable.ic_next, "Next episode", ActionNext, 4))
                .SetStyle(new Notification.MediaStyle().SetMediaSession(session.SessionToken).SetShowActionsInCompactView(0, 1, 2));
            if (art != null) builder.SetLargeIcon(art);
            return builder.Build();
        }

        private Notification.Action Action(int icon, string title, string action, int code)
        {
            var intent = new Intent(this, typeof(NowPlayingService)).SetAction(action);
            var pending = PendingIntent.GetForegroundService(this, code, intent, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
            return new Notification.Action.Builder(Icon.CreateWithResource(this, icon), title, pending).Build();
        }

        /// The episode still (or the show's background when there is none), decoded small, off the main thread.
        private void LoadArt(TvSession now)
        {
            var key = now.Id + ":" + now.Season + ":" + now.Episode;
            if (artFor == key) return;
            artFor = key;
            art = null;
            var backgrounds = Artwork.Backgrounds(now, link.Snapshot);
            var urls = new[] { Artwork.Still(now, link.Snapshot), backgrounds[0], backgrounds[1] };
            Task.Run(async () =>
            {
                var bitmap = await Images.GetFirstAsync(urls, 640, 360).ConfigureAwait(false);
                if (bitmap == null) return;
                new Handler(Looper.MainLooper).Post(() =>
                {
                    if (artFor != key || !Running) return;
                    art = bitmap;
                    Update();
                });
            });
        }

        /// Relative volume: each press of the phone's volume buttons is one press of the TV remote's volume key. The
        /// TV's level can't be read over its remote socket, so the phone's slider stays in the middle.
        private sealed class TvVolume : VolumeProvider
        {
            private readonly TvLink link;

            public TvVolume(TvLink link) : base(VolumeControl.Relative, 100, 50) { this.link = link; }

            public override void OnAdjustVolume(Adjust direction)
            {
                switch (direction)
                {
                    case Adjust.Raise: link.Volume(1); break;
                    case Adjust.Lower: link.Volume(-1); break;
                    // The TV has one mute key that toggles; its state can't be read, so all three toggle it.
                    case Adjust.ToggleMute:
                    case Adjust.Mute:
                    case Adjust.Unmute: link.ToggleMute(); break;
                }
            }
        }

        private sealed class Callback : MediaSession.Callback
        {
            private readonly TvLink link;

            public Callback(TvLink link) { this.link = link; }

            public override void OnPlay() { if (link.Now != null && !link.Now.IsPlaying) link.TogglePause(); }
            public override void OnPause() { if (link.Now != null && link.Now.IsPlaying) link.TogglePause(); }
            public override void OnSeekTo(long pos) => link.SeekTo(pos);
            public override void OnSkipToNext() => link.NextEpisode();
            public override void OnFastForward() => link.SeekBy(10);
            public override void OnRewind() => link.SeekBy(-10);

            public override void OnCustomAction(string action, Bundle extras)
            {
                switch (action)
                {
                    case CustomBack: link.SeekBy(-10); break;
                    case CustomForward: link.SeekBy(10); break;
                    case CustomNext: link.NextEpisode(); break;
                }
            }
        }
    }
}
