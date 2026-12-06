using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ru7100.Core;
using Ru7100.Core.Addons;
using Ru7100.Core.Ui;
using Xunit;
using Xunit.Abstractions;

namespace Ru7100.Tests.Ui
{
        /// Layout audit of the new Home: every row kind (Continue watching with labels, New episodes, Your shows, New for
        /// you, Top picks, Services, Because you watched, Start something new, Top 10, Short episodes, Your library),
        /// at the first, second and last card, resting, popped and in the popped card's buttons, plus the menu bar,
        /// the trailer view and a service page, checked against the geometry rules a viewer would notice.
    public class HomeLayoutAuditTests
    {
        private readonly ITestOutputHelper output;
        public HomeLayoutAuditTests(ITestOutputHelper output) => this.output = output;

        private sealed class RowsFeed : IRecommendationRowsFeed
        {
            public IReadOnlyList<RecommendationRowView> Rows = Array.Empty<RecommendationRowView>();
            public Task<IReadOnlyList<RecommendationRowView>> GetRowsAsync(CancellationToken token) => Task.FromResult(Rows);
            public Task<IReadOnlyList<RecommendationItem>> GetAsync(CancellationToken token) =>
                Task.FromResult<IReadOnlyList<RecommendationItem>>(Rows.SelectMany(r => r.Items).ToList());
        }

        private sealed class ManyTitleServices : IServiceCatalog
        {
            private static ServiceTitle T(int i) => new ServiceTitle { Meta = new MetaSummary { Id = "tt00002" + i.ToString("00"), Name = "Glass Harbor " + i, Type = MediaType.Series, ReleaseInfo = "2024" }, Rating = "7.0" };

            public Task<ServicePage> GetTitlesAsync(StreamingService service, MediaType? type, string genre, int skip, int count, CancellationToken token) =>
                Task.FromResult(new ServicePage { Titles = Enumerable.Range(0, 12).Select(T).ToArray(), Total = 12 });

            public Task<IReadOnlyList<ServiceTitle>> GetNewAsync(StreamingService service, DateTime today, int maxDays, int count, CancellationToken token) =>
                Task.FromResult<IReadOnlyList<ServiceTitle>>(Enumerable.Range(0, 12).Select(T).ToArray());
        }

        private static RecommendationItem Item(string id, string name, string reason, MediaType type = MediaType.Series) =>
            new RecommendationItem { Meta = new MetaSummary { Id = id, Type = type, Name = name, Poster = "https://img/" + id + ".jpg" }, Reason = reason };

        /// The richest Home: every row kind, long row titles and long corner labels.
        internal static UiHarness RichHome()
        {
            var h = LayoutGridTests.FullHome();
            var now = h.Clock.UtcNow;
            // A followed show with a new season out yesterday: Continue watching with its "New Season" label.
            h.Catalog.Metas["tt7000001"] = new MetaDetail
            {
                Summary = new MetaSummary { Id = "tt7000001", Type = MediaType.Series, Name = "The Long Running Show With A Long Name" },
                Videos = new[]
                {
                    new VideoInfo { Id = "tt7000001:1:1", Season = 1, Episode = 1, Released = now.AddDays(-400) },
                    new VideoInfo { Id = "tt7000001:2:1", Season = 2, Episode = 1, Released = now.AddDays(-1) },
                }
            };
            h.Library.WatchedIds.Add("tt7000001:1:1");
            h.Library.Entries["tt7000001"] = new LibraryEntry
            {
                Id = "tt7000001", Name = "The Long Running Show With A Long Name", Type = MediaType.Series, Modified = now.AddDays(-5), Created = now.AddDays(-500),
                State = new LibraryState { VideoId = "tt7000001:1:1", TimeOffsetMs = 0, TimesWatched = 1, LastWatched = now.AddDays(-400) }
            };
            h.Shell.Services.ServiceCatalog = new ManyTitleServices();
            h.Shell.Services.CatalogRows = new StaticCatalogRows(new[]
            {
                new CatalogRowSpec { AddonId = "com.linvo.cinemeta", CatalogId = "top", Type = MediaType.Movie, Title = "Popular movies" },
                new CatalogRowSpec { AddonId = "com.linvo.cinemeta", CatalogId = "year", Type = MediaType.Series, Title = "New series" }
            });
            var ids = Enumerable.Range(0, 26).Select(i => "tt90000" + i.ToString("00")).ToArray();
            string[] labels = { "Next episode · today", "Season 3 · Jan 14", "New Season", "Next episode · Fri", "Season 12 · Dec 30" };
            h.Shell.Services.Recommendations = new RowsFeed
            {
                Rows = new[]
                {
                    new RecommendationRowView { Id = "your-shows", Title = "Your shows: new and coming up", Items = ids.Take(10).Select((id, i) => Item(id, "Your Show " + i, labels[i % labels.Length])).ToArray() },
                    new RecommendationRowView { Id = "new-for-you", Title = "New for you", Items = ids.Skip(10).Take(8).Select((id, i) => Item(id, "Fresh " + i, "New this week")).ToArray() },
                    new RecommendationRowView { Id = "top-picks", Title = "Top picks for you", Items = ids.Skip(14).Take(10).Select((id, i) => Item(id, "Pick " + i, "Because you liked Dark")).ToArray() },
                    new RecommendationRowView { Id = "because-tt0903747", Title = "Because you watched Avatar: The Last Airbender and The Legend of Korra Book Four", Items = ids.Skip(4).Take(12).Select((id, i) => Item(id, "Linked " + i, "Like Breaking Bad")).ToArray() },
                    new RecommendationRowView { Id = "anime", Title = "Anime for you", Items = ids.Skip(2).Take(9).Select((id, i) => Item(id, "Anime " + i, "Anime")).ToArray() },
                }
            };
            return h;
        }

        private static (int X, int Y, int R, int B) Rect(UiNode n) => (n.X, n.Y, n.X + n.W, n.Y + n.H);

        private static bool MustFit(string key) =>
            key.EndsWith(":badge", StringComparison.Ordinal) || key.EndsWith(":card:rank", StringComparison.Ordinal) || key == "hero:facts" || key == "hero:tv:facts"
            || key.EndsWith(":card:facts", StringComparison.Ordinal) || key.EndsWith(":card:q", StringComparison.Ordinal)
            || key.StartsWith("menu:", StringComparison.Ordinal) || key.StartsWith("svc:chip", StringComparison.Ordinal);

        /// Problems a viewer would see in one settled frame.
        internal static List<string> Problems(UiFrame frame, HomeViewModel home)
        {
            var problems = new List<string>();
            void Check(Action a)
            {
                try { a(); }
                catch (Exception e) { problems.Add(e.Message.Split('\n')[0]); }
            }
            // A service page's "Services" crumb sits just above the name, where the approved mock puts it
            // (docs/design/11-services-page.html: crumb 34 px above the 76 px header, above SafeTop too); only their
            // line boxes touch, not the glyphs. Moving the header down would push the billboard into the rows.
            bool Crumb(UiNode n) => n.Key == "svc:crumb";
            Check(() => FrameChecks.NoTextOverlap(frame, "overlap", (a, b) => Crumb(a) || Crumb(b)));
            Check(() => FrameChecks.TextIsReadable(frame, "readable"));
            Check(() => FrameChecks.LinesFitTheirBoxes(frame, "lines"));
            Check(() => FrameChecks.WrappedTextShowsWholeLines(frame, "wrapped"));
            Check(() => FrameChecks.TextInSafeArea(frame, "safe", n => Crumb(n) || n.Key.StartsWith("row:", StringComparison.Ordinal) && !n.Key.Contains(":card:") && !(n.Key.EndsWith(":title", StringComparison.Ordinal) && n.Y < 900)));

            // Labels the painter must not cut: the facts under the billboard, the popped card's facts and quality badge,
            // menu labels and chips. Corner labels (card badges, the popped card's rank) are cut to their plate by
            // the layout itself ("…"), so their text always fits the box they get.
            foreach (var n in frame.Nodes.Where(n => n.Kind == UiNodeKind.Text && !n.Wrap && !string.IsNullOrEmpty(n.Text) && n.Opacity > 0.05 && MustFit(n.Key)))
            {
                var need = (int)Math.Ceiling(n.Text.Length * n.FontSize * UiFormat.GlyphWidth);
                if (need > n.W)
                    problems.Add(n.Key + " \"" + n.Text + "\" needs " + need + " px in a " + n.W + " px box");
            }

            // Hero zone [0, H) and rows zone [H, 1080): billboard nodes stay in their zone (Home; a service page and
            // the trailer view have their own geometry).
            if (!home.Immersive && home.Service == null)
            {
                var shelves = home.Rows.Where(r => !r.IsMenu).ToList();
                var scrolled = !home.FocusedRow.IsMenu && shelves.FindIndex(r => r.Key == home.FocusedRow.Key) > 0;
                var zone = scrolled ? UiLayout.ScrolledHeroBottom : UiLayout.HeroBottomFor(shelves[0].Style);
                foreach (var n in frame.Nodes.Where(n => n.Key.StartsWith("hero:", StringComparison.Ordinal) && n.Kind != UiNodeKind.Gradient))
                    if (n.Y < 0 || n.Y + n.H > zone)
                        problems.Add(n.Key + " (" + n.Y + ".." + (n.Y + n.H) + ") leaves the hero zone [0, " + zone + ")");
            }

            // Corner labels stay on their card (a label wider than a poster runs onto the next card).
            foreach (var badge in frame.Nodes.Where(n => n.Key.EndsWith(":badge:bg", StringComparison.Ordinal)))
            {
                var card = badge.Key.Substring(0, badge.Key.Length - ":badge:bg".Length);
                var ph = frame.Nodes.FirstOrDefault(n => n.Key == card + ":ph");
                if (ph != null && (badge.X < ph.X || badge.X + badge.W > ph.X + ph.W - 8))
                    problems.Add("badge " + badge.Key + " (" + badge.X + ".." + (badge.X + badge.W) + ") leaves its card (" + ph.X + ".." + (ph.X + ph.W) + ")");
                var label = frame.Nodes.FirstOrDefault(n => n.Key == card + ":badge");
                if (label != null && (label.X < badge.X || label.X + label.W > badge.X + badge.W))
                    problems.Add("badge label " + label.Key + " leaves its plate");
            }

            // A popped card: inside the safe area, its row title above it, nothing of the panel outside the card.
            if (home.PoppedTile != null)
            {
                var prefix = "row:" + home.PoppedRowKey + ":" + home.FocusedColumn(home.FocusedRow) + ":";
                var ph = frame.Nodes.FirstOrDefault(n => n.Key == prefix + "ph");
                if (ph == null)
                    problems.Add("popped card has no panel " + prefix + "ph");
                else
                {
                    if (ph.X < UiScale.SafeX || ph.X + ph.W > UiScale.Right || ph.Y < UiScale.SafeTop || ph.Y + ph.H > UiScale.Bottom)
                        problems.Add("popped card leaves the safe area: " + Rect(ph));
                    foreach (var n in frame.Nodes.Where(n => n.Key.StartsWith(prefix + "card:", StringComparison.Ordinal) && n.Opacity > 0))
                        if (n.X < ph.X || n.Y < ph.Y || n.X + n.W > ph.X + ph.W || n.Y + n.H > ph.Y + ph.H)
                            if (!(n.Kind == UiNodeKind.Text && string.IsNullOrEmpty(n.Text)))
                                problems.Add("popped card part " + n.Key + " " + Rect(n) + " leaves the card " + Rect(ph));
                    var title = frame.Nodes.LastOrDefault(n => n.Key == "row:" + home.PoppedRowKey + ":title");
                    if (title == null)
                        problems.Add("popped card has no row title");
                    else
                    {
                        if (title.Y + title.H > ph.Y - 4 && title.Y < ph.Y + ph.H && title.X < ph.X + ph.W && title.X + UiScale.TextW(title.Text, title.FontSize) > ph.X)
                            problems.Add("popped row title " + Rect(title) + " runs into the card " + Rect(ph));
                        if (title.Y < UiScale.SafeTop)
                            problems.Add("popped row title above the safe area");
                    }
                    // The dim covers the rows (the neighbours and the rows below), never the billboard art above the
                    // rows: started inside the hero zone it drew a hard edge across the backdrop on the first view.
                    var dim = frame.Nodes.FirstOrDefault(n => n.Key == "home:pop-dim");
                    var band = frame.Nodes.FirstOrDefault(n => n.Key == "home:band");
                    if (dim != null && band != null && dim.Y < band.Y + band.H)
                        problems.Add("pop dim starts at y " + dim.Y + ", inside the hero zone [0, " + (band.Y + band.H) + ")");
                    if (dim != null && title != null && frame.Nodes.IndexOf(title) < frame.Nodes.IndexOf(dim))
                        problems.Add("popped row title drawn under the dim");
                    if (dim != null)
                        foreach (var t in FrameChecks.VisibleText(frame).Where(t => (t.Key.StartsWith("hero:", StringComparison.Ordinal) || t.Key.StartsWith("menu:", StringComparison.Ordinal)) && t.Y + t.H > dim.Y))
                            problems.Add("pop dim covers " + t.Key + " \"" + t.Text + "\"");
                    // Ring hugs the card.
                    var ring = frame.Nodes.FirstOrDefault(n => n.Key == prefix + "ring");
                    if (ring != null && (ring.X > ph.X || ring.Y > ph.Y || ring.X + ring.W < ph.X + ph.W || ring.Y + ring.H < ph.Y + ph.H))
                        problems.Add("pop ring does not surround the card");
                    // Every card node is drawn after every other row node (on top).
                    var first = frame.Nodes.FindIndex(n => n.Key.StartsWith(prefix, StringComparison.Ordinal) && !n.Key.EndsWith(":rank", StringComparison.Ordinal));
                    var lastOther = frame.Nodes.FindLastIndex(n => n.Key.StartsWith("row:", StringComparison.Ordinal) && !n.Key.StartsWith(prefix, StringComparison.Ordinal) && !n.Key.EndsWith(":title", StringComparison.Ordinal));
                    if (lastOther > first)
                        problems.Add("row node " + frame.Nodes[lastOther].Key + " drawn over the popped card");
                    var menuAfter = frame.Nodes.FindLastIndex(n => n.Key.StartsWith("menu:", StringComparison.Ordinal) || n.Key.StartsWith("hero:", StringComparison.Ordinal));
                    if (menuAfter > first)
                        problems.Add(frame.Nodes[menuAfter].Key + " drawn over the popped card");
                }
            }

            return problems;
        }

        private static string Describe(HomeViewModel home) =>
            "row " + home.FocusedRow?.Key + " (" + home.FocusedRow?.Style + ") col " + (home.FocusedRow == null ? -1 : home.FocusedColumn(home.FocusedRow))
            + (home.PoppedTile != null ? " [popped]" : "") + (home.CardButton != null ? " [button " + home.CardButton + "]" : "");

        [Fact]
        public void EveryRowKindAtEveryEdgeRestingAndPoppedIsClean() => Walk(RichHome(), null);

        /// Your shows below another leading row is a poster row: its status labels ("Next episode · today") are wider
        /// than a poster and must stay on their card.
        [Fact]
        public void YourShowsAsAPosterRowIsClean()
        {
            var h = RichHome();
            var feed = (RowsFeed)h.Shell.Services.Recommendations;
            feed.Rows = new[] { feed.Rows[1], feed.Rows[0], feed.Rows[2], feed.Rows[3] };
            Walk(h, null);
        }

        [Fact]
        public void PosterFirstHomeIsClean()
        {
            var h = RichHome();
            h.Library.Entries.Clear();
            h.Shell.Services.Recommendations = new RowsFeed();
            Walk(h, null);
        }

        [Fact]
        public void ServicePageIsClean()
        {
            var h = RichHome();
            Walk(h, home =>
            {
                for (var i = 0; i < 20 && home.FocusedRow.Key != "services"; i++) h.Press(RemoteKey.Down);
                Assert.Equal("services", home.FocusedRow.Key);
                h.Press(RemoteKey.Select);
                h.Wait(600);
                return h.Shell.Current as HomeViewModel;
            });
        }

        /// First view, landscape first row: the popped card grows up over the billboard, but the dim starts at the rows
        /// zone (it used to start under the card's title and cut a hard edge across the backdrop art).
        [Fact]
        public void PopDimOnTheFirstViewStartsAtTheRowsZone()
        {
            var h = RichHome();
            var home = new HomeViewModel();
            h.Shell.Start(home);
            h.Shell.Services.LastInteractionMs = 0;
            h.Shell.Services.PreviewInteractionWindowMs = long.MaxValue / 4;
            h.Wait(600);
            Assert.Equal("continue", home.FocusedRow.Key);
            h.Wait(h.Shell.Services.CardPopDelayMs + 400);
            Assert.NotNull(home.PoppedTile);
            var frame = UiLayout.Build(h.Shell);
            var title = frame.Nodes.Last(n => n.Key == "row:continue:title");
            var dim = frame.Nodes.Single(n => n.Key == "home:pop-dim");
            Assert.True(title.Y + title.H < UiLayout.HeroBottom, "the card had to grow over the billboard");
            Assert.Equal(UiLayout.HeroBottom, dim.Y);
            Assert.Equal(UiFrame.Height, dim.Y + dim.H);
        }

        /// The billboard facts drop genres from the end until the line fits, so a card's status label is never cut.
        [Fact]
        public void HeroFactsDropGenresBeforeTheStatusLabel()
        {
            var extras = new MetaExtras { Rating = "8.4", Runtime = "49 min", Genres = new[] { "Crime", "Drama", "Science Fiction" } };
            int Width(string text) => (int)Math.Ceiling(text.Length * UiScale.Facts * UiFormat.GlyphWidth);

            var labelled = UiLayout.HeroFacts(new Tile { Type = MediaType.Series, Badge = "Next episode · today" }, extras, 1100);
            Assert.EndsWith("Next episode · today", labelled);
            Assert.True(Width(labelled) <= 1100, labelled);
            Assert.Contains("Crime", labelled);
            Assert.DoesNotContain("Science Fiction", labelled);

            var plain = UiLayout.HeroFacts(new Tile { Type = MediaType.Movie }, new MetaExtras { Rating = "7.1", Runtime = "2h 9min", Genres = new[] { "Drama", "War" } }, 1100);
            Assert.Equal("Movie  ·  ★ 7.1  ·  2h 9min  ·  Drama, War", plain);
        }

        /// A label wider than its card is cut with "…" and its plate stays on the card.
        [Fact]
        public void FitLabelKeepsShortLabelsAndCutsLongOnes()
        {
            Assert.Equal("New Season", UiLayout.FitLabel("New Season", 288 - 24 - 32, UiScale.Hint));
            var cut = UiLayout.FitLabel("Next episode · today", 288 - 24 - 32, UiScale.Hint);
            Assert.EndsWith("…", cut);
            Assert.StartsWith("Next episode", cut);
            Assert.True(UiScale.TextW(cut, UiScale.Hint) <= 288 - 24 - 32, cut);
        }

        /// The billboard trailer view (the pop-out card's fallback mode) in every row: full and compact.
        [Fact]
        public void TrailerViewInEveryRowIsClean()
        {
            var h = RichHome();
            h.Shell.Services.TrailerCards = false;
            var home = new HomeViewModel();
            h.Shell.Start(home);
            h.Shell.Services.LastInteractionMs = 0;
            h.Shell.Services.PreviewInteractionWindowMs = long.MaxValue / 4;
            h.Wait(600);
            var all = new List<string>();
            var trailers = 0;
            void Audit(string what)
            {
                foreach (var p in Problems(UiLayout.Build(h.Shell), home))
                    all.Add(Describe(home) + " " + what + ": " + p);
            }
            for (var guard = 0; guard < 40; guard++)
            {
                for (var c = 0; c < 2; c++)
                {
                    Audit("resting");
                    h.Wait(HomeViewModel.TrailerDelayMs + 800);
                    if (home.Immersive)
                    {
                        trailers++;
                        Audit("trailer view");
                        h.Wait(UiLayout.TrailerCompactDelayMs + 800);
                        Audit("compact trailer view");
                    }
                    h.Press(RemoteKey.Right);
                }
                var before = home.FocusedRow.Key;
                h.Press(RemoteKey.Down);
                if (home.FocusedRow.Key == before)
                    break;
            }
            Assert.True(trailers > 3, "only " + trailers + " trailer views");
            Assert.True(all.Count == 0, all.Count + " problems:\n" + string.Join("\n", all.Distinct().Take(60)));
        }

        private void Walk(UiHarness h, Func<HomeViewModel, HomeViewModel> open)
        {
            var home = new HomeViewModel();
            h.Shell.Start(home);
            h.Shell.Services.LastInteractionMs = 0;
            h.Shell.Services.PreviewInteractionWindowMs = long.MaxValue / 4;
            h.Wait(600);
            if (open != null)
            {
                home = open(home);
                Assert.NotNull(home);
                output.WriteLine("service: " + home.Service?.Name);
            }
            var all = new List<string>();
            var rowsSeen = new List<string>();
            void Audit(string what)
            {
                var frame = UiLayout.Build(h.Shell);
                foreach (var p in Problems(frame, home))
                    all.Add(Describe(home) + " " + what + ": " + p);
            }
            output.WriteLine("rows: " + string.Join(" | ", home.Rows.Where(r => !r.IsMenu).Select(r => r.Key + "=" + r.Title + " (" + r.Style + ", " + r.Items.Count + ")")));
            // The menu bar (or a service page's chips): every item focused in turn, then back down to the first row.
            h.Press(RemoteKey.Up);
            if (home.FocusedRow.IsMenu)
            {
                var items = home.FocusedRow.Items.Count;
                for (var i = 0; i < items; i++)
                {
                    Audit("menu");
                    h.Press(RemoteKey.Right);
                }
                for (var i = 0; i < items; i++) h.Press(RemoteKey.Left);
                h.Press(RemoteKey.Down);
            }
            Assert.False(home.FocusedRow.IsMenu);
            for (var guard = 0; guard < 40; guard++)
            {
                rowsSeen.Add(home.FocusedRow.Key);
                var count = home.FocusedRow.Items.Count;
                Audit("resting");
                h.Wait(h.Shell.Services.CardPopDelayMs + 400);
                Audit("popped");
                if (home.PoppedTile != null)
                {
                    h.Press(RemoteKey.Down);   // into the card's buttons
                    if (home.CardButton != null)
                    {
                        Audit("buttons");
                        h.Press(RemoteKey.Up);
                    }
                }
                h.Press(RemoteKey.Right);
                h.Wait(h.Shell.Services.CardPopDelayMs + 400);
                Audit("second popped");
                for (var i = 0; i < count; i++) h.Press(RemoteKey.Right);
                Audit("last resting");
                h.Wait(h.Shell.Services.CardPopDelayMs + 400);
                Audit("last popped");
                for (var i = 0; i < count; i++) h.Press(RemoteKey.Left);
                var before = home.FocusedRow.Key;
                h.Press(RemoteKey.Down);
                if (home.FocusedRow.Key == before)
                    break;
            }
            output.WriteLine("visited: " + string.Join(", ", rowsSeen));
            foreach (var p in all.Distinct())
                output.WriteLine(p);
            Assert.True(all.Count == 0, all.Count + " problems:\n" + string.Join("\n", all.Distinct().Take(60)));
        }
    }
}
