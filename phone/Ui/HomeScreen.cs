// Home (docs/design/phone/01-home.html): the top bar, the TV bar, the hero the TV picked and the rows, edge to edge
// under the system bars, with pull to refresh (sync.snapshot) and the last snapshot shown while the TV is away.
using System;
using Android.App;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Views;
using Android.Widget;
using AndroidX.SwipeRefreshLayout.Widget;
using Direct.Phone.App;
using Direct.Phone.Client;

namespace Direct.Phone.Ui
{
    public sealed class HomeScreen
    {
        private readonly Activity c;
        private readonly TvLink link;
        private readonly FrameLayout root;
        private readonly SwipeRefreshLayout refresh;
        private readonly ScrollView scroll;
        private readonly LinearLayout content;
        private readonly FrameLayout appBar;
        private readonly View appFade;
        private readonly TvBar tvBar;
        private readonly HeroCard hero;
        private readonly FrameLayout heroSlot;
        private readonly LinearLayout rows;
        private readonly BottomBar nav;
        private readonly Snack snack;
        private readonly SheetHost sheets;
        private readonly RemoteSheet remote;
        private readonly PlaySheet playSheet;
        private readonly TvSheet tvSheet;
        private readonly Handler main = new Handler(Looper.MainLooper);
        private readonly Java.Lang.Runnable ticker;
        private string shownVersion;
        private bool entered;
        private DateTime remoteWanted;
        private int top, bottom;
        private bool started;

        public HomeScreen(Activity activity, TvLink link)
        {
            c = activity;
            this.link = link;
            root = new FrameLayout(c);
            root.SetBackgroundColor(Theme.Ink);

            content = new LinearLayout(c) { Orientation = Orientation.Vertical };
            tvBar = new TvBar(c);
            tvBar.Tapped += () => { if (link.Now != null) remote.Show(); else tvSheet.Show(); };
            tvBar.PauseTapped += () => { Haptics.Toggle(tvBar.View, link.Now?.IsPlaying != true); link.TogglePause(); };
            content.AddView(tvBar.View, Lp.Linear(Lp.Match, Lp.Wrap, 0, Theme.Dp(c, 16), Theme.Dp(c, 4), Theme.Dp(c, 16)));
            heroSlot = new FrameLayout(c);
            content.AddView(heroSlot, Lp.Linear(Lp.Match, Lp.Wrap, 0, Theme.Dp(c, 16), Theme.Dp(c, 14), Theme.Dp(c, 16)));
            hero = new HeroCard(c);
            hero.Play += Play;
            hero.Add += tile => { Haptics.Confirm(hero.View); link.AddToList(tile); };
            rows = new LinearLayout(c) { Orientation = Orientation.Vertical };
            content.AddView(rows, Lp.Linear(Lp.Match, Lp.Wrap));

            scroll = new PageScrollView(c) { FillViewport = true };
            scroll.AddView(content, new ViewGroup.LayoutParams(Lp.Match, Lp.Wrap));
            refresh = new SwipeRefreshLayout(c);
            refresh.SetColorSchemeColors(Theme.Text);
            refresh.SetProgressBackgroundColorSchemeColor(Theme.Raised);
            refresh.AddView(scroll, new ViewGroup.LayoutParams(Lp.Match, Lp.Match));
            refresh.Refresh += async (s, e) => { Haptics.Threshold(refresh); await PullAsync(); };
            root.AddView(refresh, Lp.Frame(Lp.Match, Lp.Match));

            // The top bar stays put under the status bar and covers it; scrolled content fades out below it.
            appBar = new FrameLayout(c);
            appBar.SetBackgroundColor(Theme.Ink);
            var bar = new LinearLayout(c) { Orientation = Orientation.Horizontal };
            bar.SetGravity(GravityFlags.CenterVertical);
            var mark = Theme.Icon(c, Resource.Drawable.ic_mark, Theme.Accent, 26);
            bar.AddView(mark, Lp.Linear(Theme.Dp(c, 26), Theme.Dp(c, 22)));
            var word = Theme.NewText(c, Theme.Word, 800, Theme.Text);
            word.Text = "Direct";
            word.LetterSpacing = -0.01f;
            bar.AddView(word, Lp.Linear(0, Lp.Wrap, 1, Theme.Dp(c, 10)));
            var search = Widgets.Ring(c, Resource.Drawable.ic_search, "Search", 44, 22, ring: false);
            search.Click += (s, e) => snack.Show("Search comes in a later version.");
            bar.AddView(search);
            appBar.AddView(bar, Lp.Frame(Lp.Match, Theme.Dp(c, 56), GravityFlags.Bottom, Theme.Dp(c, 16), 0, Theme.Dp(c, 8)));
            root.AddView(appBar, Lp.Frame(Lp.Match, Theme.Dp(c, 56)));
            appFade = new View(c) { Background = Theme.Gradient(GradientDrawable.Orientation.TopBottom, new int[] { Theme.Ink, Theme.InkA(0) }, null) };
            root.AddView(appFade, Lp.Frame(Lp.Match, Theme.Dp(c, 14)));
            // The fade under the top bar only shows once something has scrolled under it.
            appFade.Alpha = 0;
            scroll.ScrollChange += (s, e) => appFade.Alpha = Math.Min(1f, e.ScrollY / (float)Theme.Dp(c, 24));

            nav = new BottomBar(c);
            nav.Search += () => snack.Show("Search comes in a later version.");
            nav.MyList += () => snack.Show("My list comes in a later version.");
            nav.MicTapped += () => snack.Show("The assistant comes in a later version.");
            nav.Tv += () => { if (link.Now != null) remote.Show(); else tvSheet.Show(); };
            nav.Home += () => scroll.SmoothScrollTo(0, 0);
            root.AddView(nav.View);

            snack = new Snack(c);
            root.AddView(snack.View, Lp.Frame(Lp.Match, Lp.Wrap, GravityFlags.Bottom, Theme.Dp(c, 16), 0, Theme.Dp(c, 16), Theme.Dp(c, 100)));

            sheets = new SheetHost(c, root);
            remote = new RemoteSheet(c, sheets, link, snack.Show);
            playSheet = new PlaySheet(c, sheets, link);
            tvSheet = new TvSheet(c, sheets, link, snack.Show);
            ticker = new Java.Lang.Runnable(Tick);
            ApplyInsets(Theme.Dp(c, 32), Theme.Dp(c, 16));
        }

        public View View => root;
        public SheetHost Sheets => sheets;

        public void ApplyInsets(int topInset, int bottomInset)
        {
            top = topInset;
            bottom = bottomInset;
            appBar.LayoutParameters = Lp.Frame(Lp.Match, top + Theme.Dp(c, 56));
            appFade.LayoutParameters = Lp.Frame(Lp.Match, Theme.Dp(c, 14), GravityFlags.Top, 0, top + Theme.Dp(c, 56));
            content.SetPadding(0, top + Theme.Dp(c, 56), 0, Theme.Dp(c, 100) + bottom);
            nav.SetInset(bottom);
            ((FrameLayout.LayoutParams)snack.View.LayoutParameters).BottomMargin = nav.Height + Theme.Dp(c, 4);
            refresh.SetProgressViewOffset(false, top + Theme.Dp(c, 24), top + Theme.Dp(c, 96));
            sheets.BottomInset = bottom;
            root.RequestLayout();
        }

        public void Start()
        {
            if (started) return;
            started = true;
            link.Changed += OnChanged;
            link.Message += snack.Show;
            link.Attach("home");
            OnChanged(LinkChange.Link | LinkChange.Status | LinkChange.Snapshot | LinkChange.Play);
            main.PostDelayed(ticker, 1000);
        }

        public void Stop()
        {
            if (!started) return;
            started = false;
            link.Changed -= OnChanged;
            link.Message -= snack.Show;
            link.Detach("home");
            main.RemoveCallbacks(ticker);
        }

        public bool Back() => sheets.HandleBack();

        /// Opens the remote now, or as soon as the TV reports playback (a cold start from the notification knows the
        /// session only after its first status answer); gives up after a few seconds.
        public void OpenRemote()
        {
            if (link.Now != null) { remote.Show(); return; }
            remoteWanted = DateTime.UtcNow.AddSeconds(5);
        }

        private void Tick()
        {
            tvBar.Tick(link);
            if (remote.IsOpen) remote.Tick();
            if (started) main.PostDelayed(ticker, 1000);
        }

        private void OnChanged(LinkChange change)
        {
            if ((change & (LinkChange.Link | LinkChange.Status | LinkChange.Play)) != 0)
            {
                tvBar.Bind(link);
                if (remote.IsOpen) remote.Bind();
                else if (link.Now != null && DateTime.UtcNow < remoteWanted) { remoteWanted = default; remote.Show(); }
                tvSheet.Bind();
            }
            if ((change & LinkChange.Play) != 0) playSheet.Bind();
            if ((change & (LinkChange.Snapshot | LinkChange.Link)) != 0) Render();
        }

        private void Render()
        {
            var snapshot = link.Snapshot;
            heroSlot.RemoveAllViews();
            if (snapshot?.Hero != null)
            {
                hero.Bind(snapshot.Hero);
                heroSlot.AddView(hero.View, Lp.Frame(Lp.Match, Theme.Dp(c, 272)));
            }
            else if (snapshot == null || snapshot.Rows.Count == 0)
            {
                // Still on its way: the shape of Home, breathing. Anything the viewer has to act on gets words.
                var waiting = snapshot == null && (link.State == LinkState.Searching || link.State == LinkState.Connected);
                heroSlot.AddView(waiting ? Skeleton() : EmptyState(), Lp.Frame(Lp.Match, Lp.Wrap));
            }
            if (snapshot?.Version == shownVersion && rows.ChildCount > 0) return;
            shownVersion = snapshot?.Version;
            // A new Home from the TV keeps each row where the viewer left it.
            var offsets = new System.Collections.Generic.Dictionary<string, int>();
            for (var i = 0; i < rows.ChildCount; i++)
            {
                var rail = RowViews.RailOf(rows.GetChildAt(i));
                if (rail?.Tag != null) offsets[rail.Tag.ToString()] = rail.ScrollX;
            }
            rows.RemoveAllViews();
            if (snapshot == null) return;
            // 28 dp between blocks; the rail above already leaves 8 dp under its cards for their shadows.
            for (var i = 0; i < snapshot.Rows.Count; i++)
            {
                var row = RowViews.Row(c, snapshot.Rows[i], ShowTitle);
                rows.AddView(row, Lp.Linear(Lp.Match, Lp.Wrap, 0, 0, Theme.Dp(c, i == 0 ? 28 : 20)));
                var rail = RowViews.RailOf(row);
                if (rail != null && offsets.TryGetValue(snapshot.Rows[i].Key ?? "", out var x) && x > 0) rail.Post(() => rail.ScrollTo(x, 0));
            }
            // The first Home on screen rises in, the hero first and the rows after it.
            if (!entered && (snapshot.Hero != null || snapshot.Rows.Count > 0))
            {
                entered = true;
                if (snapshot.Hero != null) Motion.Rise(hero.View);
                for (var i = 0; i < rows.ChildCount && i < 4; i++) Motion.Rise(rows.GetChildAt(i), i + 1);
            }
        }

        /// The loading state: blocks where the hero and the first row will be, gently pulsing.
        private View Skeleton()
        {
            var box = new LinearLayout(c) { Orientation = Orientation.Vertical };
            box.AddView(Block(Theme.RPanel), Lp.Linear(Lp.Match, Theme.Dp(c, 272)));
            box.AddView(Block(Theme.RBadge), Lp.Linear(Theme.Dp(c, 150), Theme.Dp(c, 18), 0, 0, Theme.Dp(c, 30)));
            var cards = new LinearLayout(c) { Orientation = Orientation.Horizontal };
            for (var i = 0; i < 3; i++)
            {
                var card = new LinearLayout(c) { Orientation = Orientation.Vertical };
                card.AddView(Block(Theme.RCard), Lp.Linear(Theme.Dp(c, 174), Theme.Dp(c, 98)));
                card.AddView(Block(Theme.RBadge), Lp.Linear(Theme.Dp(c, 110), Theme.Dp(c, 12), 0, 0, Theme.Dp(c, 10)));
                card.AddView(Block(Theme.RBadge), Lp.Linear(Theme.Dp(c, 80), Theme.Dp(c, 10), 0, 0, Theme.Dp(c, 6)));
                cards.AddView(card, Lp.Linear(Lp.Wrap, Lp.Wrap, 0, 0, 0, Theme.Dp(c, 10)));
            }
            box.AddView(cards, Lp.Linear(Lp.Wrap, Lp.Wrap, 0, 0, Theme.Dp(c, 14)));
            var pulse = Android.Animation.ObjectAnimator.OfFloat(box, "alpha", 1f, 0.45f);
            pulse.SetDuration(900);
            pulse.RepeatMode = Android.Animation.ValueAnimatorRepeatMode.Reverse;
            pulse.RepeatCount = Android.Animation.ValueAnimator.Infinite;
            pulse.SetInterpolator(Theme.FadeIn);
            box.ViewAttachedToWindow += (s, e) => pulse.Start();
            box.ViewDetachedFromWindow += (s, e) => pulse.Cancel();
            box.ContentDescription = "Loading your Home";
            return box;
        }

        private View Block(float radiusDp) => new View(c) { Background = Theme.Rounded(Theme.Panel, Theme.Dp(c, radiusDp)) };

        /// Shown in the hero's place when there is no snapshot yet: not paired, searching, or no TV found.
        private View EmptyState()
        {
            var box = new LinearLayout(c) { Orientation = Orientation.Vertical };
            box.SetPadding(Theme.Dp(c, 16), Theme.Dp(c, 18), Theme.Dp(c, 16), Theme.Dp(c, 16));
            box.Background = Theme.Rounded(Theme.Panel, Theme.Dp(c, Theme.RPanel), Theme.White(0.06), Theme.Dp(c, 1));
            var head = Theme.NewText(c, Theme.Head, 700, Theme.Text, 2);
            var body = Theme.NewText(c, Theme.Prose, 500, Theme.Meta, 5);
            box.AddView(head);
            box.AddView(body, Lp.Linear(Lp.Match, Lp.Wrap, 0, 0, Theme.Dp(c, 6)));
            var showAddress = true;
            switch (link.State)
            {
                case LinkState.NotPaired:
                    head.Text = "Not paired";
                    body.Text = "This copy of Direct has no key for a TV, so it can't control one or show its Home.";
                    showAddress = false;
                    break;
                case LinkState.Searching:
                    head.Text = "Looking for your TV…";
                    body.Text = "Direct on the TV answers on the home Wi-Fi.";
                    showAddress = false;
                    break;
                case LinkState.Connected:
                    head.Text = "Getting your Home from the TV…";
                    body.Text = "Pull down to try again.";
                    showAddress = false;
                    break;
                case LinkState.Rejected:
                    head.Text = "The TV refused this phone";
                    body.Text = "This phone's key doesn't match the TV's. Install builds made with the same key on both.";
                    showAddress = false;
                    break;
                default:
                    head.Text = "Can't find your TV";
                    body.Text = "Check that the phone is on the same Wi-Fi as the TV and that Direct is installed there, then pull down to try again.";
                    break;
            }
            if (showAddress)
            {
                var pill = Widgets.Pill(c, "Enter the TV's address", Resource.Drawable.ic_tv, Widgets.PillKind.Glass, small: true);
                pill.Click += (s, e) => tvSheet.Show();
                box.AddView(pill, Lp.Linear(Lp.Wrap, Theme.Dp(c, 44), 0, 0, Theme.Dp(c, 14)));
            }
            return box;
        }

        private async System.Threading.Tasks.Task PullAsync()
        {
            if (link.State != LinkState.Connected)
            {
                link.RequestProbe();
                await System.Threading.Tasks.Task.Delay(1500);
                refresh.Refreshing = false;
                if (link.State != LinkState.Connected && link.State != LinkState.NotPaired)
                    snack.Show(link.Snapshot != null ? "Can't reach the TV. This is the last Home it sent." : "Still looking for your TV.");
                return;
            }
            var ok = await link.RefreshSnapshotAsync();
            refresh.Refreshing = false;
            if (!ok) snack.Show("The TV didn't send a new Home. Showing the last one.");
        }

        private void ShowTitle(Tile tile, ImageView from) => TitleSheet.Show(c, sheets, link, tile, Play, from, PlayEpisode);

        /// An episode picked on the title page: the same Play on TV path, with that season and episode.
        private void PlayEpisode(PlayArgs args, Tile tile)
        {
            if (!link.Client.HasKey)
            {
                snack.Show("Not paired: this copy of Direct can't control a TV.");
                return;
            }
            link.Play(args, tile);
        }

        private void Play(Tile tile)
        {
            if (!link.Client.HasKey)
            {
                snack.Show("Not paired: this copy of Direct can't control a TV.");
                return;
            }
            Haptics.Confirm(root);
            link.Play(PlayArgs.FromTile(tile), tile);
        }
    }
}
