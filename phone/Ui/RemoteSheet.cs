// The remote sheet, from the approved mock docs/design/phone/04-remote.html: what plays (its art fading into the
// sheet), the scrub bar, back/forward 10 s, play/pause, next episode, subtitles and audio, keep playing or stop after
// this episode, power (a placeholder: the TV's API has none yet) and the TV's volume (its remote's keys).
using System;
using System.Linq;
using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Views;
using Android.Widget;
using Direct.Phone.App;
using Direct.Phone.Client;

namespace Direct.Phone.Ui
{
    public sealed class RemoteSheet
    {
        private readonly Activity c;
        private readonly SheetHost sheets;
        private readonly TvLink link;
        private readonly Action<string> say;
        private readonly LinearLayout panel;
        private readonly CoverImageView banner;
        private readonly TextView tvName;
        private readonly View dot;
        private readonly ImageView logo;
        private readonly TextView nameText;
        private readonly TextView meta;
        private readonly ScrubBar scrub;
        private readonly TextView elapsed;
        private readonly TextView remaining;
        private readonly FrameLayout playPause;
        private readonly FrameLayout next;
        private readonly TextView subtitleValue;
        private readonly TextView audioValue;
        private readonly LinearLayout keep;
        private readonly LinearLayout stopAfter;
        private readonly View segThumb;
        private string artKey;
        private string logoUrl;
        private bool? shownPlaying;
        private bool thumbPlaced;
        private Android.Animation.ValueAnimator thumbAnimator;

        public RemoteSheet(Activity c, SheetHost sheets, TvLink link, Action<string> say)
        {
            this.c = c;
            this.sheets = sheets;
            this.link = link;
            this.say = say;
            panel = sheets.NewPanel(handle: false, sidePaddingDp: 0);
            var g = Theme.Dp(c, Theme.Gutter);

            // The banner: the artwork across the head of the sheet, fading into it.
            var head = new FrameLayout(c);
            banner = new CoverImageView(c, 0.5f, 0.3f);
            head.AddView(banner, Lp.Frame(Lp.Match, Lp.Match));
            head.AddView(new View(c)
            {
                Background = Theme.Gradient(GradientDrawable.Orientation.TopBottom,
                    new int[] { Theme.RaisedA(0.72), Theme.RaisedA(0.10), Theme.RaisedA(0.20), Theme.RaisedA(0.86), Theme.Raised },
                    new[] { 0f, 0.34f, 0.5f, 0.82f, 1f }),
            }, Lp.Frame(Lp.Match, Lp.Match));
            var top = new LinearLayout(c) { Orientation = Orientation.Vertical };
            top.SetPadding(g, Theme.Dp(c, 10), g, 0);
            var handle = SheetHost.Handle(c);
            top.AddView(handle, Lp.Linear(Theme.Dp(c, 36), Theme.Dp(c, 4), 0, 0, 0, 0, Theme.Dp(c, 14)));
            ((LinearLayout.LayoutParams)handle.LayoutParameters).Gravity = GravityFlags.CenterHorizontal;
            var nameRow = new LinearLayout(c) { Orientation = Orientation.Horizontal };
            nameRow.SetGravity(GravityFlags.CenterVertical);
            dot = Widgets.LiveDot(c, true);
            nameRow.AddView(dot);
            tvName = Theme.NewText(c, Theme.MetaSize, 500, Theme.Text);
            tvName.SetShadowLayer(Theme.Dp(c, 8), 0, Theme.Dp(c, 1), Color.Argb(153, 0, 0, 0));
            nameRow.AddView(tvName);
            top.AddView(nameRow);
            head.AddView(top, Lp.Frame(Lp.Match, Lp.Wrap));
            var what = new LinearLayout(c) { Orientation = Orientation.Vertical };
            var nameSlot = new FrameLayout(c);
            nameText = Theme.NewText(c, Theme.Title, 700, Theme.Text);
            nameText.SetShadowLayer(Theme.Dp(c, 10), 0, Theme.Dp(c, 2), Color.Argb(153, 0, 0, 0));
            nameSlot.AddView(nameText, Lp.Frame(Lp.Wrap, Lp.Wrap, GravityFlags.Bottom | GravityFlags.Left));
            logo = new ImageView(c) { Visibility = ViewStates.Gone };
            logo.SetAdjustViewBounds(true);
            logo.SetScaleType(ImageView.ScaleType.FitStart);
            logo.SetMaxHeight(Theme.Dp(c, 28));
            logo.SetMaxWidth(Theme.Dp(c, 220));
            nameSlot.AddView(logo, Lp.Frame(Lp.Wrap, Theme.Dp(c, 28), GravityFlags.Bottom | GravityFlags.Left));
            what.AddView(nameSlot);
            meta = Theme.NewText(c, Theme.MetaSize, 500, Theme.Meta);
            what.AddView(meta, Lp.Linear(Lp.Match, Lp.Wrap, 0, 0, Theme.Dp(c, 8)));
            head.AddView(what, Lp.Frame(Lp.Match, Lp.Wrap, GravityFlags.Bottom, g, 0, g, Theme.Dp(c, 4)));
            panel.AddView(head, Lp.Linear(Lp.Match, Theme.Dp(c, 176)));

            // Scrub bar and times.
            scrub = new ScrubBar(c);
            scrub.Started += () => Haptics.DragStart(scrub);
            scrub.Dragging += f => { var s = link.Now; if (s != null) ShowTimes((long)(f * s.DurationMs), s.DurationMs); };
            scrub.Released += f => { Haptics.DragEnd(scrub); var s = link.Now; if (s != null && s.DurationMs > 0) link.SeekTo((long)(f * s.DurationMs)); };
            panel.AddView(scrub, Lp.Linear(Lp.Match, Theme.Dp(c, 44), 0, g - Theme.Dp(c, 4), Theme.Dp(c, 2), g - Theme.Dp(c, 4)));
            var times = new LinearLayout(c) { Orientation = Orientation.Horizontal };
            elapsed = Theme.NewText(c, Theme.MetaSize, 500, Theme.Text);
            remaining = Theme.NewText(c, Theme.MetaSize, 500, Theme.Meta);
            remaining.Gravity = GravityFlags.Right;
            times.AddView(elapsed, Lp.Linear(0, Lp.Wrap, 1));
            times.AddView(remaining, Lp.Linear(0, Lp.Wrap, 1));
            panel.AddView(times, Lp.Linear(Lp.Match, Lp.Wrap, 0, g, -Theme.Dp(c, 6), g));

            // Transport: five equal slots keep play/pause on the centre line; next episode sits at the right.
            var transport = new LinearLayout(c) { Orientation = Orientation.Horizontal };
            transport.SetGravity(GravityFlags.CenterVertical);
            transport.AddView(new View(c), Lp.Linear(0, 1, 1));
            transport.AddView(Slot(Big(Resource.Drawable.ic_back10, "Back 10 seconds", () => link.SeekBy(-10))), Lp.Linear(0, Lp.Wrap, 1));
            playPause = new FrameLayout(c) { Clickable = true, Focusable = true, ContentDescription = "Pause" };
            playPause.Background = Theme.Pressable(Theme.Oval(Theme.Text), Theme.Oval(Color.Rgb(0xD9, 0xDD, 0xE3)));
            playPause.Elevation = Theme.Dp(c, 8);
            playPause.OutlineProvider = ViewOutlineProvider.Background;
            playPause.AddView(Theme.Icon(c, Resource.Drawable.ic_pause, Theme.Ink, 34), Lp.Frame(Theme.Dp(c, 34), Theme.Dp(c, 34), GravityFlags.Center));
            Motion.Press(playPause, 0.94f);
            playPause.Click += (s, e) => { Haptics.Toggle(playPause, link.Now?.IsPlaying != true); link.TogglePause(); };
            var ppSlot = new FrameLayout(c);
            ppSlot.AddView(playPause, Lp.Frame(Theme.Dp(c, 72), Theme.Dp(c, 72), GravityFlags.Center));
            transport.AddView(ppSlot, Lp.Linear(0, Lp.Wrap, 1));
            transport.AddView(Slot(Big(Resource.Drawable.ic_fwd10, "Forward 10 seconds", () => link.SeekBy(10))), Lp.Linear(0, Lp.Wrap, 1));
            next = Big(Resource.Drawable.ic_next, "Next episode", () => link.NextEpisode());
            transport.AddView(Slot(next), Lp.Linear(0, Lp.Wrap, 1));
            panel.AddView(transport, Lp.Linear(Lp.Match, Lp.Wrap, 0, g, Theme.Dp(c, 10), g));

            // Subtitles and audio.
            var opts = new LinearLayout(c) { Orientation = Orientation.Horizontal };
            var subs = Option(Resource.Drawable.ic_subs, "Subtitles", out subtitleValue);
            subs.Click += (s, e) => PickTrack(subtitles: true);
            var audio = Option(Resource.Drawable.ic_vol, "Audio", out audioValue);
            audio.Click += (s, e) => PickTrack(subtitles: false);
            opts.AddView(subs, Lp.Linear(0, Theme.Dp(c, 56), 1));
            opts.AddView(audio, Lp.Linear(0, Theme.Dp(c, 56), 1, Theme.Dp(c, 8)));
            panel.AddView(opts, Lp.Linear(Lp.Match, Lp.Wrap, 0, g, Theme.Dp(c, 18), g));

            // Keep playing / stop after this episode: the selected one is amber (the viewer's state).
            // The amber thumb sits behind the segments and slides to the selected one.
            var segFrame = new FrameLayout(c);
            segFrame.SetPadding(Theme.Dp(c, 4), Theme.Dp(c, 4), Theme.Dp(c, 4), Theme.Dp(c, 4));
            segFrame.Background = Theme.Rounded(Theme.Panel, Theme.Dp(c, 26), Theme.White(0.07), Theme.Dp(c, 1));
            segThumb = new View(c) { Background = Theme.Rounded(Theme.Accent, Theme.Dp(c, 22)), Visibility = ViewStates.Invisible };
            segFrame.AddView(segThumb, Lp.Frame(0, Theme.Dp(c, 44)));
            var seg = new LinearLayout(c) { Orientation = Orientation.Horizontal };
            keep = Segment("Keep playing", false);
            stopAfter = Segment("Stop after this episode", true);
            seg.AddView(keep, Lp.Linear(0, Theme.Dp(c, 44), 0.42f));
            seg.AddView(stopAfter, Lp.Linear(0, Theme.Dp(c, 44), 0.58f));
            segFrame.AddView(seg, Lp.Frame(Lp.Match, Lp.Wrap));
            panel.AddView(segFrame, Lp.Linear(Lp.Match, Lp.Wrap, 0, g, Theme.Dp(c, 10), g));

            // Power: a placeholder until the TV's API has it. Volume: the TV remote's own keys; hold to repeat.
            var foot = new LinearLayout(c) { Orientation = Orientation.Horizontal };
            foot.SetGravity(GravityFlags.CenterVertical);
            var power = Widgets.Ring(c, Resource.Drawable.ic_power, "TV power", 48, 22);
            power.Click += (s, e) => say("Turning the TV off from the phone isn't available yet.");
            foot.AddView(power, Lp.Linear(Theme.Dp(c, 48), Theme.Dp(c, 48)));
            var volume = new LinearLayout(c) { Orientation = Orientation.Horizontal };
            volume.SetGravity(GravityFlags.CenterVertical);
            volume.SetPadding(Theme.Dp(c, 6), 0, Theme.Dp(c, 6), 0);
            volume.Background = Theme.Rounded(Theme.Panel, Theme.Dp(c, 24), Theme.White(0.07), Theme.Dp(c, 1));
            var down = Widgets.Ring(c, Resource.Drawable.ic_voldown, "Volume down", 44, 22, ring: false);
            var up = Widgets.Ring(c, Resource.Drawable.ic_volup, "Volume up", 44, 22, ring: false);
            Holding(down, -1);
            Holding(up, 1);
            volume.AddView(down, Lp.Linear(Theme.Dp(c, 44), Theme.Dp(c, 44)));
            var label = Theme.NewText(c, Theme.MetaSize, 500, Theme.Meta);
            label.Text = "Volume";
            label.Gravity = GravityFlags.Center;
            volume.AddView(label, Lp.Linear(0, Lp.Wrap, 1));
            volume.AddView(up, Lp.Linear(Theme.Dp(c, 44), Theme.Dp(c, 44)));
            foot.AddView(volume, Lp.Linear(0, Theme.Dp(c, 48), 1, Theme.Dp(c, 10)));
            panel.AddView(foot, Lp.Linear(Lp.Match, Lp.Wrap, 0, g, Theme.Dp(c, 10), g));
        }

        /// A volume button works like the remote's: finger down holds the TV's key, finger up lets go, and the TV
        /// repeats it at its own pace in between (a quick tap is one step). A light tick every 200 ms while held.
        /// TalkBack's click is one step.
        private void Holding(View button, int direction)
        {
            var handler = new Android.OS.Handler(Android.OS.Looper.MainLooper);
            Java.Lang.Runnable tick = null;
            tick = new Java.Lang.Runnable(() =>
            {
                Haptics.Tick(button);
                handler.PostDelayed(tick, 200);
            });
            button.Touch += (s, e) =>
            {
                switch (e.Event.ActionMasked)
                {
                    case MotionEventActions.Down:
                        button.Pressed = true;
                        link.VolumeHold(direction);
                        Haptics.Tick(button);
                        handler.PostDelayed(tick, 400);
                        break;
                    case MotionEventActions.Up:
                    case MotionEventActions.Cancel:
                        button.Pressed = false;
                        handler.RemoveCallbacks(tick);
                        link.VolumeRelease();
                        break;
                }
                e.Handled = true;
            };
            button.Click += (s, e) => link.Volume(direction);
        }

        public bool IsOpen => sheets.Contains(panel);

        public void Show()
        {
            Bind();
            if (!IsOpen) sheets.Show(panel);
        }

        public void Bind()
        {
            var s = link.Now;
            if (s == null)
            {
                if (IsOpen) sheets.Close(panel);
                return;
            }
            tvName.Text = link.TvName;
            var key = s.Id + ":" + s.Season + ":" + s.Episode;
            if (key != artKey)
            {
                artKey = key;
                Images.Load(banner, Artwork.Backgrounds(s, link.Snapshot), c.Resources.DisplayMetrics.WidthPixels, Theme.Dp(c, 176));
                ShowLogo(Artwork.Logo(s, link.Snapshot));
            }
            nameText.Text = s.Name;
            var episode = Formats.Episode(s.Season, s.Episode);
            var length = s.DurationMs > 0 ? Formats.Duration(s.DurationMs) : null;
            meta.Text = string.Join(Formats.Sep, new[] { episode, length }.Where(x => x != null));
            var icon = (ImageView)playPause.GetChildAt(0);
            var image = s.IsPlaying ? Resource.Drawable.ic_pause : Resource.Drawable.ic_play;
            if (shownPlaying != null && shownPlaying != s.IsPlaying && IsOpen) Motion.Swap(icon, () => icon.SetImageResource(image));
            else icon.SetImageResource(image);
            shownPlaying = s.IsPlaying;
            playPause.ContentDescription = s.IsPlaying ? "Pause" : "Play";
            next.Visibility = s.IsSeries ? ViewStates.Visible : ViewStates.Invisible;
            subtitleValue.Text = s.SelectedSubtitle < 0 ? "Off" : Formats.Track(s.SubtitleTracks.FirstOrDefault(t => t.Index == s.SelectedSubtitle));
            audioValue.Text = s.AudioTracks.Count == 0 ? "Default" : Formats.Track(s.AudioTracks.FirstOrDefault(t => t.Index == s.SelectedAudio));
            Select(keep, !s.StopAfterCurrent);
            Select(stopAfter, s.StopAfterCurrent);
            MoveThumb(s.StopAfterCurrent ? stopAfter : keep);
            Tick();
        }

        public void Tick()
        {
            var s = link.Now;
            if (s == null || scrub.IsDragging) return;
            var position = link.PositionNow();
            scrub.Fraction = (float)PlaybackClock.Fraction(position, s.DurationMs);
            ShowTimes(position, s.DurationMs);
        }

        private void ShowTimes(long position, long duration)
        {
            elapsed.Text = Formats.Clock(position);
            remaining.Text = Formats.Remaining(position, duration);
        }

        private void ShowLogo(string url)
        {
            logoUrl = url;
            logo.Visibility = ViewStates.Gone;
            nameText.Visibility = ViewStates.Visible;
            if (string.IsNullOrEmpty(url)) return;
            Images.GetAsync(url, Theme.Dp(c, 220), Theme.Dp(c, 24)).ContinueWith(t =>
            {
                var bitmap = t.Status == System.Threading.Tasks.TaskStatus.RanToCompletion ? t.Result : null;
                var bright = bitmap != null && Images.Brightness(bitmap) > 0.35;
                panel.Post(() =>
                {
                    if (logoUrl != url || !bright) return;
                    logo.SetImageBitmap(bitmap);
                    logo.Visibility = ViewStates.Visible;
                    nameText.Visibility = ViewStates.Gone;
                });
            });
        }

        private FrameLayout Big(int icon, string description, Action tap)
        {
            var button = Widgets.Ring(c, icon, description, 56, 32, ring: false);
            button.Click += (s, e) => { Haptics.Tick(button); tap(); };
            return button;
        }

        private FrameLayout Slot(View button)
        {
            var slot = new FrameLayout(c);
            slot.AddView(button, Lp.Frame(Theme.Dp(c, 56), Theme.Dp(c, 56), GravityFlags.Center));
            return slot;
        }

        private LinearLayout Option(int icon, string caption, out TextView value)
        {
            var opt = new LinearLayout(c) { Orientation = Orientation.Horizontal, Clickable = true, Focusable = true, ContentDescription = caption };
            opt.SetGravity(GravityFlags.CenterVertical);
            opt.SetPadding(Theme.Dp(c, 12), 0, Theme.Dp(c, 10), 0);
            var radius = Theme.Dp(c, Theme.RPanel);
            opt.Background = Theme.Pressable(Theme.Rounded(Theme.Panel, radius, Theme.White(0.07), Theme.Dp(c, 1)), Theme.Rounded(Theme.White(0.15), radius));
            opt.AddView(Theme.Icon(c, icon, Theme.Meta, 22));
            var text = new LinearLayout(c) { Orientation = Orientation.Vertical };
            text.AddView(Widgets.Caption(c, caption));
            value = Theme.NewText(c, Theme.MetaSize, 700, Theme.Text);
            text.AddView(value);
            opt.AddView(text, Lp.Linear(0, Lp.Wrap, 1, Theme.Dp(c, 10)));
            opt.AddView(Theme.Icon(c, Resource.Drawable.ic_down, Theme.Dim, 18));
            Motion.Press(opt, 0.98f);
            return opt;
        }

        private LinearLayout Segment(string text, bool stop)
        {
            var seg = new LinearLayout(c) { Orientation = Orientation.Horizontal, Clickable = true, Focusable = true, ContentDescription = text };
            seg.SetGravity(GravityFlags.Center);
            seg.SetPadding(Theme.Dp(c, 10), 0, Theme.Dp(c, 10), 0);
            var check = Theme.Icon(c, Resource.Drawable.ic_check, Theme.OnAccent, 18);
            seg.AddView(check);
            var label = Theme.NewText(c, Theme.MetaSize, 700, Theme.Meta);
            label.Text = text;
            seg.AddView(label, Lp.Linear(Lp.Wrap, Lp.Wrap, 0, Theme.Dp(c, 6)));
            seg.Click += (s, e) =>
            {
                if (link.Now == null || link.Now.StopAfterCurrent == stop) return;
                Haptics.Segment(seg);
                link.SetStopAfterCurrent(stop);
            };
            Motion.Press(seg, 0.97f);
            return seg;
        }

        private void Select(LinearLayout seg, bool selected)
        {
            var radius = Theme.Dp(c, 22);
            seg.Background = selected ? null : Theme.Pressable(new ColorDrawable(Color.Transparent), Theme.Rounded(Theme.White(0.15), radius));
            seg.GetChildAt(0).Visibility = selected ? ViewStates.Visible : ViewStates.Gone;
            ((TextView)seg.GetChildAt(1)).SetTextColor(selected ? Theme.OnAccent : Theme.Meta);
            seg.Selected = selected;
        }

        /// Slides the amber thumb under the selected segment (travel on the move curve); placed directly the first time.
        private void MoveThumb(View target)
        {
            if (target.Width == 0) { target.Post(() => MoveThumb(target)); return; }
            var lp = segThumb.LayoutParameters;
            if (!thumbPlaced || !IsOpen)
            {
                thumbAnimator?.Cancel();
                segThumb.TranslationX = target.Left;
                lp.Width = target.Width;
                segThumb.LayoutParameters = lp;
                segThumb.Visibility = ViewStates.Visible;
                thumbPlaced = true;
                return;
            }
            if (Math.Abs(segThumb.TranslationX - target.Left) < 1 && lp.Width == target.Width) return;
            thumbAnimator?.Cancel();
            float fromX = segThumb.TranslationX, toX = target.Left;
            int fromW = lp.Width, toW = target.Width;
            thumbAnimator = Android.Animation.ValueAnimator.OfFloat(0f, 1f);
            thumbAnimator.SetDuration(260);
            thumbAnimator.SetInterpolator(Theme.Move);
            thumbAnimator.Update += (o, e) =>
            {
                var f = (float)e.Animation.AnimatedValue;
                segThumb.TranslationX = fromX + (toX - fromX) * f;
                var p = segThumb.LayoutParameters;
                p.Width = (int)Math.Round(fromW + (toW - fromW) * f);
                segThumb.LayoutParameters = p;
            };
            thumbAnimator.Start();
        }

        /// A list of the TV's tracks; the selected one is amber with a tick.
        private void PickTrack(bool subtitles)
        {
            var s = link.Now;
            if (s == null) return;
            var list = sheets.NewPanel();
            var title = Theme.NewText(c, Theme.Head, 700, Theme.Text);
            title.Text = subtitles ? "Subtitles" : "Audio";
            list.AddView(title, Lp.Linear(Lp.Match, Lp.Wrap, 0, 0, 0, 0, Theme.Dp(c, 8)));
            var options = subtitles
                ? new[] { new TvTrack { Index = -1, Label = "Off" } }.Concat(s.SubtitleTracks).ToList()
                : s.AudioTracks.ToList();
            if (options.Count == 0)
            {
                var none = Theme.NewText(c, Theme.Prose, 500, Theme.Meta, 3);
                none.Text = "The TV hasn't reported any audio tracks for this video.";
                list.AddView(none, Lp.Linear(Lp.Match, Lp.Wrap, 0, 0, Theme.Dp(c, 8)));
            }
            var selected = subtitles ? s.SelectedSubtitle : s.SelectedAudio;
            // Anime releases can carry a dozen or more subtitle tracks: the list scrolls inside the sheet.
            var scroller = sheets.NewList();
            var items = new LinearLayout(c) { Orientation = Orientation.Vertical };
            scroller.AddView(items, new ViewGroup.LayoutParams(Lp.Match, Lp.Wrap));
            list.AddView(scroller, Lp.Linear(Lp.Match, Lp.Wrap));
            View selectedRow = null;
            foreach (var track in options)
            {
                var row = new LinearLayout(c) { Orientation = Orientation.Horizontal, Clickable = true, Focusable = true };
                row.SetGravity(GravityFlags.CenterVertical);
                row.SetPadding(Theme.Dp(c, 12), 0, Theme.Dp(c, 12), 0);
                row.Background = Theme.Pressable(new ColorDrawable(Color.Transparent), Theme.Rounded(Theme.White(0.15), Theme.Dp(c, 12)));
                var on = track.Index == selected;
                var label = Theme.NewText(c, Theme.Prose, on ? 700 : 500, on ? Theme.Accent : Theme.Text);
                label.Text = track.Index < 0 ? "Off" : Formats.Track(track);
                row.AddView(label, Lp.Linear(0, Lp.Wrap, 1));
                if (on) row.AddView(Theme.Icon(c, Resource.Drawable.ic_check, Theme.Accent, 20));
                var index = track.Index;
                row.Click += (o, e) =>
                {
                    Haptics.Confirm(row);
                    if (subtitles) link.SelectSubtitle(index); else link.SelectAudio(index);
                    sheets.Close(list);
                };
                items.AddView(row, Lp.Linear(Lp.Match, Theme.Dp(c, 52)));
                if (on) selectedRow = row;
            }
            sheets.Show(list);
            // Open with the selected track in view.
            if (selectedRow != null) scroller.Post(() => scroller.ScrollTo(0, Math.Max(0, selectedRow.Top - Theme.Dp(c, 52))));
        }
    }
}
