// Sheets the mocks don't draw on their own, built from the approved components:
// - Play on TV progress: the assistant mock's card (poster, title, the three steps with tick / spinner / dot);
// - a title sheet (the M1 stand-in for the title page): artwork, Play on TV, My list and the TV's feedback;
// - the TV sheet: which TV, the address typed by hand, search again, the phone key.
using System;
using System.Linq;
using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Text;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using Direct.Phone.App;
using Direct.Phone.Client;

namespace Direct.Phone.Ui
{
    public sealed class PlaySheet
    {
        private readonly Activity c;
        private readonly SheetHost sheets;
        private readonly TvLink link;
        private LinearLayout panel;
        private LinearLayout steps;
        private TextView failure;
        private LinearLayout acts;
        private TextView name;
        private TextView meta;
        private CoverImageView poster;

        public PlaySheet(Activity c, SheetHost sheets, TvLink link)
        {
            this.c = c;
            this.sheets = sheets;
            this.link = link;
        }

        public bool IsOpen => panel != null && sheets.Contains(panel);

        public void Bind()
        {
            var progress = link.Progress;
            if (progress == null)
            {
                if (IsOpen) sheets.Close(panel);
                return;
            }
            if (!IsOpen) Build();
            var tile = link.ProgressTile;
            var args = link.ProgressArgs;
            name.Text = args?.Name ?? tile?.Name ?? "Playing";
            meta.Text = string.Join(Formats.Sep, new[] { Formats.Episode(args?.Season, args?.Episode), tile?.EpisodeTitle }.Where(x => !string.IsNullOrEmpty(x)));
            Images.Load(poster, Artwork.Tall(tile), Theme.Dp(c, 84), Theme.Dp(c, 126));

            steps.RemoveAllViews();
            var failed = progress.Step == PlayStep.Failed;
            var step = progress.Step;
            var tvOn = progress.TvOn || step == PlayStep.Opening || step == PlayStep.Starting || step == PlayStep.Playing;
            var appOpen = progress.AppOpen || step == PlayStep.Starting || step == PlayStep.Playing;
            Step(tvOn ? "TV is on" : step == PlayStep.Waking && !failed ? "Waking the TV…" : "Waking the TV",
                tvOn ? 2 : step == PlayStep.Waking && !failed ? 1 : 0, !tvOn && (step == PlayStep.Waking || failed));
            Step(appOpen ? "Direct is open" : step == PlayStep.Opening && !failed ? "Opening Direct…" : "Opening Direct",
                appOpen ? 2 : step == PlayStep.Opening && !failed ? 1 : 0, tvOn && !appOpen);
            Step(step == PlayStep.Playing ? "Playing" : step == PlayStep.Starting && !failed ? progress.Text : "Playing",
                step == PlayStep.Playing ? 2 : step == PlayStep.Starting && !failed ? 1 : 0, appOpen);
            failure.Visibility = failed ? ViewStates.Visible : ViewStates.Gone;
            failure.Text = failed ? progress.Text : "";

            acts.RemoveAllViews();
            if (failed)
            {
                var retry = Widgets.Pill(c, "Try again", 0, Widgets.PillKind.Glass, small: true);
                retry.Click += (s, e) => { var a = link.ProgressArgs; var t = link.ProgressTile; if (a != null) link.Play(a, t); };
                acts.AddView(retry, Lp.Linear(0, Theme.Dp(c, 44), 1));
                var close = Widgets.Pill(c, "Close", Resource.Drawable.ic_close, Widgets.PillKind.Glass, small: true);
                close.Click += (s, e) => link.CancelPlay(stopTv: false);
                acts.AddView(close, Lp.Linear(0, Theme.Dp(c, 44), 1, Theme.Dp(c, 10)));
            }
            else if (step != PlayStep.Playing)
            {
                var stop = Widgets.Pill(c, "Stop", Resource.Drawable.ic_close, Widgets.PillKind.Glass, small: true);
                stop.Click += (s, e) => link.CancelPlay(stopTv: true);
                acts.AddView(stop, Lp.Linear(Lp.Wrap, Theme.Dp(c, 44)));
            }
        }

        private void Build()
        {
            panel = sheets.NewPanel();
            var card = new LinearLayout(c) { Orientation = Orientation.Horizontal };
            card.SetPadding(Theme.Dp(c, 12), Theme.Dp(c, 12), Theme.Dp(c, 12), Theme.Dp(c, 12));
            card.Background = Theme.Rounded(Theme.Panel, Theme.Dp(c, Theme.RPanel), Theme.White(0.06), Theme.Dp(c, 1));
            var frame = new FrameLayout(c) { Background = Theme.Rounded(Theme.Raised, Theme.Dp(c, 8)) };
            Theme.ClipRounded(frame, Theme.Dp(c, 8));
            poster = new CoverImageView(c);
            frame.AddView(poster, Lp.Frame(Lp.Match, Lp.Match));
            card.AddView(frame, Lp.Linear(Theme.Dp(c, 84), Theme.Dp(c, 126)));
            var info = new LinearLayout(c) { Orientation = Orientation.Vertical };
            name = Theme.NewText(c, Theme.Head, 700, Theme.Text);
            info.AddView(name);
            meta = Theme.NewText(c, Theme.MetaSize, 500, Theme.Meta);
            info.AddView(meta, Lp.Linear(Lp.Match, Lp.Wrap, 0, 0, Theme.Dp(c, 2)));
            steps = new LinearLayout(c) { Orientation = Orientation.Vertical };
            info.AddView(steps, Lp.Linear(Lp.Match, Lp.Wrap, 0, 0, Theme.Dp(c, 10)));
            card.AddView(info, Lp.Linear(0, Lp.Wrap, 1, Theme.Dp(c, 14)));
            panel.AddView(card, Lp.Linear(Lp.Match, Lp.Wrap));
            failure = Theme.NewText(c, Theme.MetaSize, 600, Theme.Text, 4);
            panel.AddView(failure, Lp.Linear(Lp.Match, Lp.Wrap, 0, Theme.Dp(c, 4), Theme.Dp(c, 12), Theme.Dp(c, 4)));
            acts = new LinearLayout(c) { Orientation = Orientation.Horizontal };
            panel.AddView(acts, Lp.Linear(Lp.Match, Lp.Wrap, 0, 0, Theme.Dp(c, 12)));
            sheets.Show(panel, () => { if (link.Progress?.Step == PlayStep.Playing || link.Progress?.Step == PlayStep.Failed) link.ClearProgress(); });
        }

        /// state: 0 still to come (dim dot), 1 in progress (spinner, bold), 2 done (green tick).
        private void Step(string text, int state, bool _)
        {
            var row = new LinearLayout(c) { Orientation = Orientation.Horizontal };
            row.SetGravity(GravityFlags.CenterVertical);
            row.SetPadding(0, Theme.Dp(c, 5), 0, Theme.Dp(c, 5));
            View mark;
            if (state == 2) mark = Theme.Icon(c, Resource.Drawable.ic_check, Theme.Ok, 18);
            else if (state == 1) mark = Widgets.Spinner(c, 18);
            else
            {
                mark = new View(c) { Background = Theme.Oval(Color.Transparent, Theme.Dim, Theme.Dp(c, 2)) };
                mark.LayoutParameters = new ViewGroup.LayoutParams(Theme.Dp(c, 18), Theme.Dp(c, 18));
            }
            row.AddView(mark, new LinearLayout.LayoutParams(Theme.Dp(c, 18), Theme.Dp(c, 18)));
            var label = Theme.NewText(c, Theme.MetaSize, state == 1 ? 700 : 500, state == 0 ? Theme.Dim : Theme.Text);
            label.Text = text;
            row.AddView(label, Lp.Linear(0, Lp.Wrap, 1, Theme.Dp(c, 10)));
            steps.AddView(row);
        }
    }

    public static class TitleSheet
    {
        public static void Show(Activity c, SheetHost sheets, TvLink link, Tile tile, Action<Tile> play, ImageView from = null,
            Action<PlayArgs, Tile> playEpisode = null)
        {
            var panel = sheets.NewPanel(handle: false, sidePaddingDp: 0);
            // One scrolling page (header, actions, seasons and episodes) up to 90% of the screen; dragging the sheet
            // down waits until the page is back at its top.
            var page = sheets.NewList(0.9f);
            var body = new LinearLayout(c) { Orientation = Orientation.Vertical };
            page.AddView(body, new ViewGroup.LayoutParams(Lp.Match, Lp.Wrap));
            panel.AddView(page, Lp.Linear(Lp.Match, Lp.Wrap));
            var g = Theme.Dp(c, Theme.Gutter);
            var head = new FrameLayout(c);
            var art = new CoverImageView(c, 0.5f, 0.3f);
            head.AddView(art, Lp.Frame(Lp.Match, Lp.Match));
            Images.Load(art, Artwork.Wide(tile), c.Resources.DisplayMetrics.WidthPixels, Theme.Dp(c, 176));
            head.AddView(new View(c)
            {
                Background = Theme.Gradient(GradientDrawable.Orientation.TopBottom,
                    new int[] { Theme.RaisedA(0.5), Theme.RaisedA(0.05), Theme.RaisedA(0.2), Theme.RaisedA(0.9), Theme.Raised },
                    new[] { 0f, 0.3f, 0.5f, 0.85f, 1f }),
            }, Lp.Frame(Lp.Match, Lp.Match));
            var handle = SheetHost.Handle(c);
            head.AddView(handle, Lp.Frame(Theme.Dp(c, 36), Theme.Dp(c, 4), GravityFlags.Top | GravityFlags.CenterHorizontal, 0, Theme.Dp(c, 10)));
            if (!string.IsNullOrEmpty(tile.Badge))
                head.AddView(Widgets.Badge(c, tile.Badge), Lp.Frame(Lp.Wrap, Theme.Dp(c, 22), GravityFlags.Top | GravityFlags.Left, g, Theme.Dp(c, 28)));
            var what = new LinearLayout(c) { Orientation = Orientation.Vertical };
            var name = Theme.NewText(c, Theme.Title, 700, Theme.Text, 2);
            name.Text = tile.Name;
            name.LetterSpacing = -0.01f;
            name.SetShadowLayer(Theme.Dp(c, 10), 0, Theme.Dp(c, 2), Color.Argb(153, 0, 0, 0));
            what.AddView(name);
            var facts = Theme.NewText(c, Theme.MetaSize, 500, Theme.Meta);
            var line = Formats.Caption(tile, DateTime.Now);
            if (!string.IsNullOrEmpty(tile.EpisodeTitle)) line = (string.IsNullOrEmpty(line) ? "" : line + Formats.Sep) + tile.EpisodeTitle;
            facts.TextFormatted = Spans.Facts(line);
            what.AddView(facts, Lp.Linear(Lp.Match, Lp.Wrap, 0, 0, Theme.Dp(c, 4)));
            head.AddView(what, Lp.Frame(Lp.Match, Lp.Wrap, GravityFlags.Bottom, g, 0, g, Theme.Dp(c, 4)));
            body.AddView(head, Lp.Linear(Lp.Match, Theme.Dp(c, 176)));

            var playButton = Widgets.Pill(c, Formats.PlayLabel(tile), Resource.Drawable.ic_play, Widgets.PillKind.Play);
            playButton.Click += (s, e) => { sheets.Close(panel); play(tile); };
            body.AddView(playButton, Lp.Linear(Lp.Match, Theme.Dp(c, 48), 0, g, Theme.Dp(c, 14), g));

            var chips = new LinearLayout(c) { Orientation = Orientation.Horizontal };
            chips.AddView(Chip(c, "My list", Resource.Drawable.ic_plus, () => link.AddToList(tile)));
            var up = Chip(c, null, Resource.Drawable.ic_thumb, () => link.Feedback(tile, "thumbs_up"), "I like it");
            chips.AddView(up, Lp.Linear(Theme.Dp(c, 44), Theme.Dp(c, 44), 0, Theme.Dp(c, 8)));
            var down = Chip(c, null, Resource.Drawable.ic_thumb, () => link.Feedback(tile, "thumbs_down"), "Not for me");
            ((ImageView)down.GetChildAt(0)).ScaleY = -1;
            chips.AddView(down, Lp.Linear(Theme.Dp(c, 44), Theme.Dp(c, 44), 0, Theme.Dp(c, 8)));
            chips.AddView(Chip(c, "Not interested", 0, () => { link.Feedback(tile, "not_interested"); sheets.Close(panel); }), Lp.Linear(Lp.Wrap, Theme.Dp(c, 44), 0, Theme.Dp(c, 8)));
            body.AddView(chips, Lp.Linear(Lp.Match, Lp.Wrap, 0, g, Theme.Dp(c, 12), g));
            if (tile.IsSeries && playEpisode != null && !string.IsNullOrEmpty(tile.Id))
            {
                var episodes = new EpisodesSection(c, sheets, link, tile, playEpisode, () => sheets.Close(panel));
                body.AddView(episodes.View, Lp.Linear(Lp.Match, Lp.Wrap, 0, 0, 0, 0, Theme.Dp(c, 4)));
            }
            sheets.Show(panel);
            if (from != null) Grow.Into(c, from, art, panel, Theme.Dp(c, Theme.RSheet));
        }

        /// .chip: 44 dp, panel fill; white with ink while pressed.
        internal static LinearLayout Chip(Context c, string text, int icon, Action tap, string description = null)
        {
            var chip = new LinearLayout(c) { Orientation = Orientation.Horizontal, Clickable = true, Focusable = true, ContentDescription = description ?? text };
            chip.SetGravity(GravityFlags.Center);
            chip.SetMinimumHeight(Theme.Dp(c, 44));
            chip.SetPadding(text == null ? 0 : Theme.Dp(c, 16), 0, text == null ? 0 : Theme.Dp(c, 16), 0);
            var radius = Theme.Dp(c, 22);
            chip.Background = Theme.Pressable(Theme.Rounded(Theme.Panel, radius, Theme.White(0.07), Theme.Dp(c, 1)), Theme.Rounded(Theme.FocusFill, radius));
            Motion.Press(chip, 0.95f);
            var fg = Theme.PressColors(Theme.Text, Theme.Ink);
            if (icon != 0)
            {
                var image = Theme.Icon(c, icon, Theme.Text, 18);
                image.ImageTintList = fg;
                image.DuplicateParentStateEnabled = true;
                chip.AddView(image);
            }
            if (text != null)
            {
                var label = Theme.NewText(c, Theme.MetaSize, 600, Theme.Text);
                label.Text = text;
                label.SetTextColor(fg);
                label.DuplicateParentStateEnabled = true;
                chip.AddView(label, Lp.Linear(Lp.Wrap, Lp.Wrap, 0, icon != 0 ? Theme.Dp(c, 6) : 0));
            }
            chip.Click += (s, e) => { Haptics.Confirm(chip); tap(); };
            return chip;
        }
    }

    public sealed class TvSheet
    {
        private readonly Activity c;
        private readonly SheetHost sheets;
        private readonly TvLink link;
        private readonly Action<string> say;
        private LinearLayout panel;
        private TextView status;
        private TextView name;
        private EditText address;

        public TvSheet(Activity c, SheetHost sheets, TvLink link, Action<string> say)
        {
            this.c = c;
            this.sheets = sheets;
            this.link = link;
            this.say = say;
        }

        public bool IsOpen => panel != null && sheets.Contains(panel);

        public void Show()
        {
            panel = sheets.NewPanel();
            var header = new LinearLayout(c) { Orientation = Orientation.Horizontal };
            header.SetGravity(GravityFlags.CenterVertical);
            header.AddView(Theme.Icon(c, Resource.Drawable.ic_tv, Theme.Meta, 22));
            var text = new LinearLayout(c) { Orientation = Orientation.Vertical };
            name = Theme.NewText(c, Theme.Head, 700, Theme.Text);
            text.AddView(name);
            status = Theme.NewText(c, Theme.MetaSize, 500, Theme.Meta, 3);
            text.AddView(status, Lp.Linear(Lp.Match, Lp.Wrap, 0, 0, Theme.Dp(c, 2)));
            header.AddView(text, Lp.Linear(0, Lp.Wrap, 1, Theme.Dp(c, 12)));
            panel.AddView(header);

            panel.AddView(Widgets.Caption(c, "TV address"), Lp.Linear(Lp.Match, Lp.Wrap, 0, 0, Theme.Dp(c, 20), 0, Theme.Dp(c, 8)));
            var row = new LinearLayout(c) { Orientation = Orientation.Horizontal };
            row.SetGravity(GravityFlags.CenterVertical);
            address = new EditText(c)
            {
                Hint = "Like 192.168.1.20",
                InputType = InputTypes.ClassText | InputTypes.TextVariationUri,
                ImeOptions = ImeAction.Go,
            };
            address.SetSingleLine(true);
            Theme.Size(address, Theme.Prose);
            address.SetTextColor(Theme.Text);
            address.SetHintTextColor(Theme.Dim);
            address.SetPadding(Theme.Dp(c, 14), 0, Theme.Dp(c, 14), 0);
            address.Background = Theme.Rounded(Theme.Panel, Theme.Dp(c, Theme.RPanel), Theme.White(0.07), Theme.Dp(c, 1));
            address.Text = link.Store.ManualAddress?.ToString() ?? "";
            address.EditorAction += (s, e) => { if (e.ActionId == ImeAction.Go) Connect(); };
            row.AddView(address, Lp.Linear(0, Theme.Dp(c, 48), 1));
            var connect = Widgets.Pill(c, "Connect", 0, Widgets.PillKind.Glass, small: true);
            connect.Click += (s, e) => Connect();
            row.AddView(connect, Lp.Linear(Lp.Wrap, Theme.Dp(c, 44), 0, Theme.Dp(c, 10)));
            panel.AddView(row);

            var search = Widgets.Pill(c, "Search this Wi-Fi again", Resource.Drawable.ic_search, Widgets.PillKind.Glass, small: true);
            search.Click += (s, e) => { link.SearchAgain(); Bind(); };
            panel.AddView(search, Lp.Linear(Lp.Match, Theme.Dp(c, 44), 0, 0, Theme.Dp(c, 12)));

            var key = Theme.NewText(c, Theme.MetaSize, 500, Theme.Meta, 4);
            key.Text = link.Client.HasKey
                ? "This phone has a built-in key for your TV, so there's nothing to pair."
                : "Not paired: this copy of Direct has no key for a TV, so it can't control one.";
            panel.AddView(key, Lp.Linear(Lp.Match, Lp.Wrap, 0, 0, Theme.Dp(c, 18)));
            sheets.Show(panel, () => panel = null);
            Bind();
        }

        public void Bind()
        {
            if (!IsOpen) return;
            name.Text = link.TvName;
            var where = link.Client.Address?.ToString();
            switch (link.State)
            {
                case LinkState.Connected: status.Text = "Connected" + (where == null ? "" : " at " + where); break;
                case LinkState.Searching: status.Text = "Looking for your TV on this Wi-Fi…"; break;
                case LinkState.NotFound: status.Text = "Not found on this Wi-Fi. Enter its address below."; break;
                case LinkState.Unreachable: status.Text = "Off or not answering" + (where == null ? "" : " at " + where) + "."; break;
                case LinkState.NotPaired: status.Text = link.Hello != null ? "Found at " + where + ", but not paired" : "Not paired"; break;
                case LinkState.Rejected: status.Text = link.StateMessage ?? "The TV refused this phone's key."; break;
            }
        }

        private async void Connect()
        {
            var parsed = TvAddress.Parse(address.Text);
            if (parsed == null)
            {
                say("That doesn't look like an address. Try something like 192.168.1.20.");
                return;
            }
            var input = (InputMethodManager)c.GetSystemService(Context.InputMethodService);
            input.HideSoftInputFromWindow(address.WindowToken, HideSoftInputFlags.None);
            status.Text = "Trying " + parsed + "…";
            var ok = await link.UseManualAddressAsync(parsed);
            if (ok)
            {
                say(link.Client.HasKey ? "Connected to " + link.TvName : "Found " + link.TvName + ", but this phone isn't paired with it.");
                if (IsOpen) sheets.Close(panel);
            }
            else
            {
                status.Text = "Nothing answered at " + parsed + ". Check that Direct is open on the TV.";
            }
        }
    }
}
