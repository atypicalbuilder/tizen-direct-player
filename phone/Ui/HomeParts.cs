// Home's parts, from the approved mock docs/design/phone/01-home.html: the TV bar (a mini player), the hero card,
// the rows of landscape cards and posters, and the bottom bar with the docked mic.
using System;
using System.Collections.Generic;
using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Text;
using Android.Text.Style;
using Android.Views;
using Android.Widget;
using Direct.Phone.App;
using Direct.Phone.Client;

namespace Direct.Phone.Ui
{
    /// .tvbar: what the TV shows now, its progress along the foot (amber), and play/pause.
    public sealed class TvBar
    {
        private readonly Context c;
        private readonly FrameLayout view;
        private readonly CoverImageView thumb;
        private readonly ImageView thumbIcon;
        private readonly View dot;
        private readonly TextView name;
        private readonly TextView now;
        private readonly FrameLayout button;
        private readonly View spinner;
        private readonly ProgressLine progress;
        private readonly LinearLayout text;
        private string thumbUrl;
        private bool? shownPlaying;
        private int shownMode = -1;

        public TvBar(Context c)
        {
            this.c = c;
            view = new FrameLayout(c) { Clickable = true, Focusable = true, DefaultFocusHighlightEnabled = false };
            var radius = Theme.Dp(c, Theme.RPanel);
            var bg = Theme.Gradient(GradientDrawable.Orientation.LeftRight, new int[] { Theme.Raised, Theme.Panel, Theme.Panel }, new[] { 0f, 0.7f, 1f });
            bg.SetCornerRadius(radius);
            bg.SetStroke(Theme.Dp(c, 1), Theme.White(0.06));
            view.Background = bg;
            view.Foreground = Theme.PressRing(c, Theme.RPanel);
            view.Elevation = Theme.Dp(c, 8);
            Theme.ClipRounded(view, radius);
            Motion.Press(view, 0.98f);

            var row = new LinearLayout(c) { Orientation = Orientation.Horizontal };
            row.SetGravity(GravityFlags.CenterVertical);
            row.SetPadding(Theme.Dp(c, 8), Theme.Dp(c, 8), Theme.Dp(c, 8), Theme.Dp(c, 10));

            var thumbFrame = new FrameLayout(c) { Background = Theme.Rounded(Theme.Ink, Theme.Dp(c, 8)) };
            Theme.ClipRounded(thumbFrame, Theme.Dp(c, 8));
            thumb = new CoverImageView(c, 0.5f, 0.3f);
            thumbFrame.AddView(thumb, Lp.Frame(Lp.Match, Lp.Match));
            thumbIcon = Theme.Icon(c, Resource.Drawable.ic_tv, Theme.Dim, 22);
            thumbFrame.AddView(thumbIcon, Lp.Frame(Theme.Dp(c, 22), Theme.Dp(c, 22), GravityFlags.Center));
            row.AddView(thumbFrame, Lp.Linear(Theme.Dp(c, 78), Theme.Dp(c, 44)));

            text = new LinearLayout(c) { Orientation = Orientation.Vertical };
            var nameRow = new LinearLayout(c) { Orientation = Orientation.Horizontal };
            nameRow.SetGravity(GravityFlags.CenterVertical);
            dot = Widgets.LiveDot(c, false);
            nameRow.AddView(dot);
            name = Theme.NewText(c, Theme.Label, 700, Theme.Meta);
            name.LetterSpacing = 0.02f;
            nameRow.AddView(name, Lp.Linear(0, Lp.Wrap, 1));
            text.AddView(nameRow);
            now = Theme.NewText(c, Theme.MetaSize, 700, Theme.Text);
            text.AddView(now, Lp.Linear(Lp.Match, Lp.Wrap, 0, 0, Theme.Dp(c, 2)));
            row.AddView(text, Lp.Linear(0, Lp.Wrap, 1, Theme.Dp(c, 12), 0, Theme.Dp(c, 12)));

            var actions = new FrameLayout(c);
            button = Widgets.Ring(c, Resource.Drawable.ic_pause, "Pause");
            button.Click += (s, e) => PauseTapped?.Invoke();
            actions.AddView(button, Lp.Frame(Theme.Dp(c, 44), Theme.Dp(c, 44), GravityFlags.Center));
            spinner = Widgets.Spinner(c, 22);
            actions.AddView(spinner, Lp.Frame(Theme.Dp(c, 22), Theme.Dp(c, 22), GravityFlags.Center));
            row.AddView(actions, Lp.Linear(Theme.Dp(c, 44), Theme.Dp(c, 44)));
            view.AddView(row, Lp.Frame(Lp.Match, Lp.Wrap));

            progress = new ProgressLine(c, Theme.White(0.12), rounded: false);
            view.AddView(progress, Lp.Frame(Lp.Match, Theme.Dp(c, 2), GravityFlags.Bottom));
            view.Click += (s, e) => Tapped?.Invoke();
        }

        public View View => view;
        public event Action Tapped;
        public event Action PauseTapped;

        public void Bind(TvLink link)
        {
            name.Text = link.TvName;
            var session = link.Now;
            var play = link.Progress;
            Widgets.SetLive(dot, link.Reachable || session != null);
            button.Visibility = ViewStates.Gone;
            spinner.Visibility = ViewStates.Gone;
            progress.Visibility = ViewStates.Gone;
            view.ContentDescription = null;
            if (play != null && play.Step != PlayStep.Playing && play.Step != PlayStep.Failed)
            {
                Mode(0);
                shownPlaying = null;
                now.SetTextColor(Theme.Text);
                now.Text = play.Text;
                spinner.Visibility = ViewStates.Visible;
                SetThumb(link.ProgressTile == null ? null : Artwork.Wide(link.ProgressTile));
                return;
            }
            if (session != null)
            {
                Mode(1);
                SetThumb(Artwork.Backgrounds(session, link.Snapshot));
                button.Visibility = ViewStates.Visible;
                var playing = session.IsPlaying;
                var icon = playing ? Resource.Drawable.ic_pause : Resource.Drawable.ic_play;
                if (shownPlaying != null && shownPlaying != playing) Motion.Swap(button.GetChildAt(0), () => Widgets.SetIcon(button, icon));
                else Widgets.SetIcon(button, icon);
                shownPlaying = playing;
                button.ContentDescription = session.IsPlaying ? "Pause" : "Play";
                progress.Visibility = ViewStates.Visible;
                view.ContentDescription = "Open the remote";
                Tick(link);
                return;
            }
            Mode(2 + (int)link.State);
            shownPlaying = null;
            SetThumb(null);
            now.SetTextColor(Theme.Text);
            switch (link.State)
            {
                case LinkState.Searching:
                    now.Text = "Looking for your TV…";
                    spinner.Visibility = ViewStates.Visible;
                    break;
                case LinkState.Connected:
                    now.Text = "On · nothing playing";
                    break;
                case LinkState.NotFound:
                    now.Text = "Not found on this Wi-Fi";
                    break;
                case LinkState.Unreachable:
                    now.Text = "Off or not answering";
                    break;
                case LinkState.NotPaired:
                    now.Text = "Not paired";
                    break;
                case LinkState.Rejected:
                    now.Text = "This phone's key was refused";
                    break;
            }
        }

        /// A new kind of content (starting, playing, a link state) fades in rather than snapping.
        private void Mode(int mode)
        {
            if (mode == shownMode) return;
            var first = shownMode < 0;
            shownMode = mode;
            if (first) return;
            text.Animate().Cancel();
            text.Alpha = 0;
            text.TranslationX = Theme.Dp(c, 6);
            text.Animate().Alpha(1).TranslationX(0).SetDuration(220).SetInterpolator(Theme.Move).Start();
        }

        /// Moves the time and the progress line on between status answers.
        public void Tick(TvLink link)
        {
            var session = link.Now;
            if (session == null || link.Progress != null && link.Progress.Step != PlayStep.Playing && link.Progress.Step != PlayStep.Failed) return;
            var position = link.PositionNow();
            var title = Formats.NowTitle(session);
            var time = session.IsStarting ? "starting…" : Formats.Clock(position);
            var text = new SpannableString(title + " · " + time);
            text.SetSpan(new ForegroundColorSpan(Theme.Meta), title.Length, text.Length(), SpanTypes.ExclusiveExclusive);
            text.SetSpan(new TypefaceSpan(Theme.Weight(500)), title.Length, text.Length(), SpanTypes.ExclusiveExclusive);
            now.TextFormatted = text;
            progress.Fraction = (float)PlaybackClock.Fraction(position, session.DurationMs);
        }

        private void SetThumb(string[] urls)
        {
            var url = urls == null || System.Array.TrueForAll(urls, string.IsNullOrEmpty) ? null : string.Join("\n", urls);
            if (url == thumbUrl) return;
            thumbUrl = url;
            thumbIcon.Visibility = url == null ? ViewStates.Visible : ViewStates.Gone;
            Images.Load(thumb, urls, Theme.Dp(c, 78), Theme.Dp(c, 44));
        }
    }

    /// The lead card: the hero the TV picked (HomeHero rules), its artwork fading into ink, its name, facts and actions.
    public sealed class HeroCard
    {
        private readonly Context c;
        private readonly FrameLayout view;
        private readonly CoverImageView art;
        private readonly TextView badge;
        private readonly TextView title;
        private readonly ImageView logo;
        private readonly TextView facts;
        private readonly LinearLayout play;
        private readonly TextView playLabel;
        private Tile tile;
        private string logoUrl;
        private string artKey;

        public HeroCard(Context c)
        {
            this.c = c;
            var radius = Theme.Dp(c, Theme.RPanel);
            view = new FrameLayout(c) { Background = Theme.Rounded(Theme.Panel, radius) };
            view.Elevation = Theme.Dp(c, 14);
            Theme.ClipRounded(view, radius);
            art = new CoverImageView(c, 0.64f, 0f);
            view.AddView(art, Lp.Frame(Lp.Match, Lp.Match));
            var shade = new View(c)
            {
                Background = Theme.Gradient(GradientDrawable.Orientation.TopBottom,
                    new int[] { Theme.InkA(0.28), Theme.InkA(0), Theme.InkA(0), Theme.InkA(0.78), Theme.InkA(0.97) },
                    new[] { 0f, 0.22f, 0.40f, 0.66f, 1f }),
            };
            shade.Foreground = Theme.Rounded(Color.Transparent, radius, Theme.White(0.08), Theme.Dp(c, 1));
            view.AddView(shade, Lp.Frame(Lp.Match, Lp.Match));
            badge = Widgets.Badge(c, "");
            view.AddView(badge, Lp.Frame(Lp.Wrap, Theme.Dp(c, 22), GravityFlags.Left | GravityFlags.Top, Theme.Dp(c, 12), Theme.Dp(c, 12)));

            var foot = new LinearLayout(c) { Orientation = Orientation.Vertical };
            var nameSlot = new FrameLayout(c);
            title = Theme.NewText(c, Theme.Display, 800, Theme.Text, 2);
            title.LetterSpacing = -0.02f;
            title.SetShadowLayer(Theme.Dp(c, 16), 0, Theme.Dp(c, 2), Color.Argb(128, 0, 0, 0));
            nameSlot.AddView(title, Lp.Frame(Lp.Match, Lp.Wrap, GravityFlags.Bottom | GravityFlags.Left));
            logo = new ImageView(c) { Visibility = ViewStates.Gone };
            logo.SetAdjustViewBounds(true);
            logo.SetScaleType(ImageView.ScaleType.FitStart);
            logo.SetMaxHeight(Theme.Dp(c, 64));
            nameSlot.AddView(logo, Lp.Frame(Lp.Wrap, Lp.Wrap, GravityFlags.Bottom | GravityFlags.Left));
            foot.AddView(nameSlot, Lp.Linear(Lp.Match, Lp.Wrap));
            facts = Theme.NewText(c, Theme.MetaSize, 500, Theme.Text);
            foot.AddView(facts, Lp.Linear(Lp.Match, Lp.Wrap, 0, 0, Theme.Dp(c, 4)));

            var acts = new LinearLayout(c) { Orientation = Orientation.Horizontal };
            play = Widgets.Pill(c, "Play on TV", Resource.Drawable.ic_play, Widgets.PillKind.Play);
            playLabel = (TextView)play.GetChildAt(1);
            play.Click += (s, e) => { if (tile != null) Play?.Invoke(tile); };
            acts.AddView(play, Lp.Linear(0, Theme.Dp(c, 48), 1));
            var add = Widgets.Ring(c, Resource.Drawable.ic_plus, "Add to My list", 48, 22);
            add.Background = Theme.Pressable(Theme.Oval(Theme.White(0.10), Theme.White(0.22), Theme.Dp(c, 1.5f)), Theme.Oval(Theme.FocusFill));
            add.Click += (s, e) => { if (tile != null) Add?.Invoke(tile); };
            acts.AddView(add, Lp.Linear(Theme.Dp(c, 48), Theme.Dp(c, 48), 0, Theme.Dp(c, 10)));
            foot.AddView(acts, Lp.Linear(Lp.Match, Lp.Wrap, 0, 0, Theme.Dp(c, 14)));
            view.AddView(foot, Lp.Frame(Lp.Match, Lp.Wrap, GravityFlags.Bottom, Theme.Dp(c, 14), 0, Theme.Dp(c, 14), Theme.Dp(c, 14)));
        }

        public View View => view;
        public event Action<Tile> Play;
        public event Action<Tile> Add;

        public void Bind(HeroPick hero)
        {
            tile = hero.Tile;
            var b = Formats.HeroBadge(hero);
            badge.Text = b ?? "";
            badge.Visibility = string.IsNullOrEmpty(b) ? ViewStates.Gone : ViewStates.Visible;
            title.Text = tile.Name;
            facts.TextFormatted = Spans.Facts(Formats.HeroFacts(tile, DateTime.Now));
            playLabel.Text = Formats.PlayLabel(tile);
            play.ContentDescription = playLabel.Text + ": " + tile.Name;
            // Home re-renders on every link change; reloading the same art would blink it.
            var urls = Artwork.Wide(tile);
            var key = string.Join("\n", urls);
            // The key is kept only once the art is up, so a failed load (no network yet) is tried again next time.
            if (key != artKey) Images.Load(art, urls, c.Resources.DisplayMetrics.WidthPixels, Theme.Dp(c, 272), _ => artKey = key);
            ShowLogo(tile.Logo);
        }

        /// The logo replaces the name only when it is light enough to read on the dark foot (the TV's dark-logo rule).
        private void ShowLogo(string url)
        {
            if (url == logoUrl) return;
            logoUrl = url;
            logo.Visibility = ViewStates.Gone;
            title.Visibility = ViewStates.Visible;
            if (string.IsNullOrEmpty(url)) return;
            var maxWidth = (int)(c.Resources.DisplayMetrics.WidthPixels * 0.58f);
            logo.SetMaxWidth(maxWidth);
            Images.GetAsync(url, maxWidth, Theme.Dp(c, 64)).ContinueWith(t =>
            {
                var bitmap = t.Status == System.Threading.Tasks.TaskStatus.RanToCompletion ? t.Result : null;
                var bright = bitmap != null && Images.Brightness(bitmap) > 0.35;
                view.Post(() =>
                {
                    if (logoUrl != url || !bright) return;
                    logo.SetImageBitmap(bitmap);
                    logo.Visibility = ViewStates.Visible;
                    title.Visibility = ViewStates.Invisible;
                });
            });
        }
    }

    public static class Spans
    {
        /// "S2:E4 · out today": the separators dim, with a little air around them (.sep).
        public static Java.Lang.ICharSequence Facts(string text)
        {
            if (string.IsNullOrEmpty(text)) return new Java.Lang.String("");
            var parts = text.Split(new[] { Formats.Sep }, StringSplitOptions.None);
            var builder = new SpannableStringBuilder();
            for (var i = 0; i < parts.Length; i++)
            {
                if (i > 0)
                {
                    var start = builder.Length();
                    builder.Append(" · ");
                    builder.SetSpan(new ForegroundColorSpan(Theme.Dim), start, builder.Length(), SpanTypes.ExclusiveExclusive);
                }
                builder.Append(parts[i]);
            }
            return builder;
        }
    }

    /// The rows: landscape cards (amber progress on Continue watching, badges on new episodes), posters for For you.
    public static class RowViews
    {
        public static View Row(Context c, SnapshotRow row, Action<Tile, ImageView> tap)
        {
            var box = new LinearLayout(c) { Orientation = Orientation.Vertical };
            var title = Theme.NewText(c, Theme.Head, 700, Theme.Text);
            title.Text = row.Title;
            title.SetPadding(Theme.Dp(c, Theme.Gutter), 0, Theme.Dp(c, Theme.Gutter), 0);
            box.AddView(title, Lp.Linear(Lp.Match, Lp.Wrap, 0, 0, 0, 0, Theme.Dp(c, 14)));
            var scroll = new RailScrollView(c) { Tag = row.Key ?? "" };
            scroll.SetClipToPadding(false);
            var rail = new LinearLayout(c) { Orientation = Orientation.Horizontal };
            rail.SetPadding(Theme.Dp(c, Theme.Gutter), 0, Theme.Dp(c, Theme.Gutter - 10), Theme.Dp(c, 8));
            var posters = row.Key == "foryou";
            var today = DateTime.Now;
            foreach (var tile in row.Items)
            {
                CoverImageView image;
                var card = posters ? Poster(c, tile, out image) : Land(c, tile, row.Key == "continue", today, out image);
                card.Click += (s, e) => tap(tile, image);
                rail.AddView(card, posters
                    ? Lp.Linear(Theme.Dp(c, 112), Theme.Dp(c, 168), 0, 0, 0, Theme.Dp(c, 10))
                    : Lp.Linear(Theme.Dp(c, 174), Lp.Wrap, 0, 0, 0, Theme.Dp(c, 10)));
            }
            scroll.AddView(rail);
            box.AddView(scroll, Lp.Linear(Lp.Match, Lp.Wrap));
            return box;
        }

        /// The row's horizontal scroller (tagged with the row's key), or null.
        public static RailScrollView RailOf(View row) =>
            row is ViewGroup box && box.ChildCount > 1 ? box.GetChildAt(1) as RailScrollView : null;

        private static View Land(Context c, Tile tile, bool progress, DateTime today, out CoverImageView image)
        {
            var card = new LinearLayout(c) { Orientation = Orientation.Vertical, Clickable = true, Focusable = true };
            card.ContentDescription = tile.Name;
            var w = Theme.Dp(c, 174);
            var h = Theme.Dp(c, 98);
            var art = ArtFrame(c, w, h);
            image = new CoverImageView(c);
            art.AddView(image, 0, Lp.Frame(Lp.Match, Lp.Match));
            Images.Load(image, Artwork.Wide(tile), w, h);
            if (progress && (tile.Progress ?? 0) > 0)
            {
                var shade = new View(c)
                {
                    Background = Theme.Gradient(GradientDrawable.Orientation.TopBottom, new int[] { Theme.InkA(0), Theme.InkA(0.72) }, null),
                };
                art.AddView(shade, 1, Lp.Frame(Lp.Match, h / 2, GravityFlags.Bottom));
                var line = new ProgressLine(c, Theme.White(0.3)) { Fraction = (float)tile.Progress.Value };
                art.AddView(line, Lp.Frame(Lp.Match, Theme.Dp(c, 3), GravityFlags.Bottom, Theme.Dp(c, 8), 0, Theme.Dp(c, 8), Theme.Dp(c, 7)));
            }
            if (!string.IsNullOrEmpty(tile.Badge) && !progress)
                art.AddView(Widgets.Badge(c, tile.Badge), Lp.Frame(Lp.Wrap, Theme.Dp(c, 22), GravityFlags.Left | GravityFlags.Top, Theme.Dp(c, 7), Theme.Dp(c, 7)));
            card.AddView(art, Lp.Linear(w, h));
            var name = Theme.NewText(c, Theme.MetaSize, 700, Theme.Text);
            name.Text = tile.Name;
            card.AddView(name, Lp.Linear(w, Lp.Wrap, 0, 0, Theme.Dp(c, 8)));
            var caption = Theme.NewText(c, Theme.MetaSize, 500, Theme.Meta);
            caption.Text = Formats.Caption(tile, today);
            card.AddView(caption, Lp.Linear(w, Lp.Wrap, 0, 0, Theme.Dp(c, 2)));
            return card;
        }

        private static View Poster(Context c, Tile tile, out CoverImageView image)
        {
            var w = Theme.Dp(c, 112);
            var h = Theme.Dp(c, 168);
            var art = ArtFrame(c, w, h);
            art.Clickable = true;
            art.Focusable = true;
            art.ContentDescription = tile.Name;
            var fallback = Theme.NewText(c, Theme.MetaSize, 700, Theme.Meta, 3);
            fallback.Text = tile.Name;
            fallback.Gravity = GravityFlags.Center;
            fallback.SetPadding(Theme.Dp(c, 8), 0, Theme.Dp(c, 8), 0);
            art.AddView(fallback, 0, Lp.Frame(Lp.Match, Lp.Match));
            image = new CoverImageView(c);
            art.AddView(image, 1, Lp.Frame(Lp.Match, Lp.Match));
            Images.Load(image, Artwork.Tall(tile), w, h, _ => fallback.Visibility = ViewStates.Gone);
            art.LayoutParameters = new ViewGroup.LayoutParams(w, h);
            return art;
        }

        /// A rounded art box with the soft inner hairline and the white press ring.
        private static FrameLayout ArtFrame(Context c, int w, int h)
        {
            var radius = Theme.Dp(c, Theme.RCard);
            var art = new FrameLayout(c) { Background = Theme.Rounded(Theme.Panel, radius) };
            Theme.ClipRounded(art, radius);
            art.Elevation = Theme.Dp(c, 6);
            var hairline = Theme.Rounded(Color.Transparent, radius, Theme.White(0.07), Theme.Dp(c, 1));
            var ring = Theme.Rounded(Color.Transparent, radius, Theme.Text, Theme.Dp(c, 2));
            art.Foreground = Theme.Pressable(hairline, ring);
            art.DuplicateParentStateEnabled = true;
            Motion.Press(art, 0.96f);
            return art;
        }
    }

    /// .nav: Home, Search, the docked mic, My list, TV. The page fades to ink above it (no band).
    public sealed class BottomBar
    {
        private readonly Context c;
        private readonly FrameLayout view;
        private readonly LinearLayout items;

        public BottomBar(Context c)
        {
            this.c = c;
            view = new FrameLayout(c);
            items = new LinearLayout(c) { Orientation = Orientation.Horizontal };
            items.AddView(Item(Resource.Drawable.ic_home, "Home", true, () => Home?.Invoke()), Lp.Linear(0, Lp.Match, 1));
            items.AddView(Item(Resource.Drawable.ic_search, "Search", false, () => Search?.Invoke()), Lp.Linear(0, Lp.Match, 1));
            items.AddView(Mic(), Lp.Linear(Theme.Dp(c, 76), Lp.Match));
            items.AddView(Item(Resource.Drawable.ic_list, "My list", false, () => MyList?.Invoke()), Lp.Linear(0, Lp.Match, 1));
            items.AddView(Item(Resource.Drawable.ic_tv, "TV", false, () => Tv?.Invoke()), Lp.Linear(0, Lp.Match, 1));
            view.AddView(items, Lp.Frame(Lp.Match, Lp.Match));
            SetInset(0);
        }

        public View View => view;
        public int Height { get; private set; }
        public event Action Home, Search, MicTapped, MyList, Tv;

        public void SetInset(int bottom)
        {
            Height = Theme.Dp(c, 84) + bottom;
            var fade = Theme.Dp(c, 12) / (float)Height;
            var solid = Theme.Dp(c, 20) / (float)Height;
            view.Background = Theme.Gradient(GradientDrawable.Orientation.TopBottom, new int[] { Theme.InkA(0), Theme.InkA(0.88), Theme.Ink, Theme.Ink }, new[] { 0f, fade, solid, 1f });
            items.SetPadding(Theme.Dp(c, 6), Theme.Dp(c, 20), Theme.Dp(c, 6), bottom);
            view.LayoutParameters = Lp.Frame(Lp.Match, Height, GravityFlags.Bottom);
        }

        private View Item(int icon, string label, bool on, Action tap)
        {
            var item = new LinearLayout(c) { Orientation = Orientation.Vertical, Clickable = true, Focusable = true, ContentDescription = label };
            item.SetGravity(GravityFlags.Center);
            var color = on ? Theme.Text : Theme.Dim;
            var image = Theme.Icon(c, icon, color, 24);
            image.ImageTintList = Theme.PressColors(color, Theme.Text);
            image.DuplicateParentStateEnabled = true;
            item.AddView(image);
            var text = Theme.NewText(c, Theme.Label, 600, color);
            text.Text = label;
            text.SetTextColor(Theme.PressColors(color, Theme.Text));
            text.DuplicateParentStateEnabled = true;
            item.AddView(text, Lp.Linear(Lp.Wrap, Lp.Wrap, 0, 0, Theme.Dp(c, 4)));
            Motion.Press(image, 0.88f);
            item.Click += (s, e) => tap();
            return item;
        }

        private View Mic()
        {
            var slot = new FrameLayout(c);
            var mic = new FrameLayout(c) { Clickable = true, Focusable = true, ContentDescription = "Ask Direct" };
            var ring = Theme.Oval(Theme.White(0.10));
            var face = Theme.Oval(Theme.Text);
            var layers = new LayerDrawable(new Drawable[] { ring, face });
            var inset = Theme.Dp(c, 5);
            layers.SetLayerInset(1, inset, inset, inset, inset);
            var pressedFace = new LayerDrawable(new Drawable[] { Theme.Oval(Theme.White(0.10)), Theme.Oval(Theme.FocusFill) });
            pressedFace.SetLayerInset(1, inset, inset, inset, inset);
            mic.Background = Theme.Pressable(layers, pressedFace);
            mic.Elevation = Theme.Dp(c, 8);
            mic.OutlineProvider = ViewOutlineProvider.Background;
            var icon = Theme.Icon(c, Resource.Drawable.ic_mic, Theme.Ink, 26);
            mic.AddView(icon, Lp.Frame(Theme.Dp(c, 26), Theme.Dp(c, 26), GravityFlags.Center));
            Motion.Press(mic, 0.94f);
            mic.Click += (s, e) => MicTapped?.Invoke();
            slot.AddView(mic, Lp.Frame(Theme.Dp(c, 66), Theme.Dp(c, 66), GravityFlags.Center));
            return slot;
        }
    }
}
