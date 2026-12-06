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
    /// Layout audit of every screen except Home (HomeLayoutAuditTests): the title page, Search with each keyboard,
    /// Browse with every filter and its dropdown, the source picker, every player state (start, failure and end
    /// cards, buffering beside each sheet, overlay rows, the four right-edge sheets, credits, seek and pause with a
    /// subtitle cue), Queue, Add-ons, Sign-in, text entry, the dialogs and toasts. Stress data on purpose: long titles,
    /// many seasons, long file names and reasons, many tracks, Hebrew text, empty and loading states. (Search walks the
    /// Hebrew keyboard layout, which only the owner's private build has.)
    public class AllScreensLayoutAuditTests
    {
        private readonly ITestOutputHelper output;
        public AllScreensLayoutAuditTests(ITestOutputHelper output) => this.output = output;

        private const string Long = "A chemistry teacher diagnosed with inoperable lung cancer turns to manufacturing and selling methamphetamine "
            + "with a former student to secure his family's future, and nobody around him is ready for what he becomes.";

        /// Scrolling lists and strips may be cut by the bottom or right edge on purpose.
        private static readonly string[] Scrolling = { "row:", "result:", "browse:", "source:", "episode:", "chip:", "filter:", "subtitle" };

        private static bool Scrolls(UiNode n) => Scrolling.Any(p => n.Key.StartsWith(p, StringComparison.Ordinal)) && !n.Key.EndsWith(":count", StringComparison.Ordinal);

        /// One-line texts that carry information the viewer needs whole: the painter must never cut them to "…".
        /// (Titles, synopses and file names may be cut; the layout cuts those itself where it matters.)
        private static bool MustFit(UiNode n)
        {
            var k = n.Key;
            // Track labels are data (a Matroska track title can be long) and may end in "…"; the rest are the app's own words.
            return k.EndsWith(":label", StringComparison.Ordinal) && !k.StartsWith("tracks:", StringComparison.Ordinal) || k == "search:status" || k == "details:facts" || k == "player:status"
                || k == "sources:count" || k == "browse:count" || k == "episodes:count" || k == "sheet:count"
                || k.StartsWith("dialog:button:", StringComparison.Ordinal) || k.StartsWith("kb:", StringComparison.Ordinal)
                || k.EndsWith(":best", StringComparison.Ordinal) || k.EndsWith(":q", StringComparison.Ordinal) || k.EndsWith(":badge", StringComparison.Ordinal)
                || k.StartsWith("source:", StringComparison.Ordinal) && (k.EndsWith(":file", StringComparison.Ordinal) || k.Contains(":chip:"))
                || k.StartsWith("season:", StringComparison.Ordinal) || k.StartsWith("sources:q:", StringComparison.Ordinal)
                || k.StartsWith("filter:", StringComparison.Ordinal) || k.StartsWith("dropdown:", StringComparison.Ordinal)
                || k.StartsWith("transport:", StringComparison.Ordinal) || k == "credits:play" || k == "credits:hint" || k == "style:hint" || k == "tracks:hint"
                || k == "browse:hint" || k == "player:loading:hint" || k == "browse:empty";
        }

        private static int Need(UiNode n) => (int)Math.Ceiling(n.Text.Length * n.FontSize * UiFormat.GlyphWidth);

        private static bool Translucent(UiNode n) =>
            n.Fill != null && n.Fill.Length == 9 && Convert.ToInt32(n.Fill.Substring(7, 2), 16) < 0xE0;

        /// Problems a viewer would see in one settled frame.
        internal static List<string> Problems(UiFrame frame)
        {
            var problems = new List<string>();
            void Check(Action a)
            {
                try { a(); }
                catch (Exception e) { problems.Add(e.Message.Split('\n')[0]); }
            }
            // Layers that float over the screen on purpose (a dialog, a toast, an open filter dropdown, the cue).
            bool Floating(UiNode n) => n.Key == "subtitle" || n.Key.StartsWith("dialog:", StringComparison.Ordinal) || n.Key.StartsWith("toast:", StringComparison.Ordinal)
                || n.Key.StartsWith("dropdown:", StringComparison.Ordinal);
            Check(() => FrameChecks.NoTextOverlap(frame, "overlap", (a, b) => Floating(a) != Floating(b) || a.Key == "subtitle" || b.Key == "subtitle"));
            Check(() => FrameChecks.TextIsReadable(frame, "readable"));
            Check(() => FrameChecks.WrappedTextShowsWholeLines(frame, "wrapped"));
            Check(() => FrameChecks.LinesFitTheirBoxes(frame, "lines"));
            Check(() => FrameChecks.TextOnStage(frame, "stage", Scrolls));
            Check(() => FrameChecks.TextInSafeArea(frame, "safe", Scrolls));

            // The NUI painter keys views by node key and drops a second node with the same key.
            foreach (var dup in frame.Nodes.Where(n => n.Key != null).GroupBy(n => n.Key).Where(g => g.Count() > 1))
                problems.Add("duplicate key " + dup.Key + " x" + dup.Count());
            foreach (var n in frame.Nodes.Where(n => n.W < 0 || n.H < 0))
                problems.Add("negative size " + n.Key + " " + n.W + "x" + n.H);

            foreach (var n in FrameChecks.VisibleText(frame).Where(n => !n.Wrap && MustFit(n) && !Scrolls(n) || !n.Wrap && MustFit(n) && n.X >= 0 && n.X + n.W <= UiFrame.Width && n.Y >= 0 && n.Y + n.H <= UiFrame.Height))
                if (Need(n) > n.W)
                    problems.Add("cut: " + n.Key + " \"" + n.Text + "\" needs " + Need(n) + " px in " + n.W);

            // Visible text partly under a later, nearly opaque box from another element (a card over a status line).
            var visible = FrameChecks.VisibleText(frame);
            foreach (var t in visible.Where(t => !Scrolls(t) && !Floating(t)))
            {
                var at = frame.Nodes.IndexOf(t);
                var w = Math.Min(t.W, Need(t) + 4);
                var x = t.Align == UiAlign.Center ? t.X + (t.W - w) / 2 : t.Align == UiAlign.End ? t.X + t.W - w : t.X;
                for (var j = at + 1; j < frame.Nodes.Count; j++)
                {
                    var c = frame.Nodes[j];
                    if (c.Kind != UiNodeKind.Box || c.Fill == null || Translucent(c) || c.Opacity < 0.9 || Floating(c) || c.Key.EndsWith(":band", StringComparison.Ordinal))
                        continue;
                    if (c.X < x + w && x < c.X + c.W && c.Y < t.Y + t.H - 8 && t.Y + 8 < c.Y + c.H)
                    {
                        problems.Add("under: " + t.Key + " \"" + t.Text + "\" runs under " + c.Key);
                        break;
                    }
                }
            }

            // Player panels are right-edge sheets: full height, flush right, and nothing of the overlay's text under them.
            var sheet = frame.Nodes.FirstOrDefault(n => n.Key == "sheet:bg");
            if (sheet != null)
            {
                if (!(sheet.Y == 0 && sheet.H == UiFrame.Height && sheet.X + sheet.W == UiFrame.Width))
                    problems.Add("the sheet is not an edge sheet");
                foreach (var n in frame.Nodes.Where(n => n.Kind == UiNodeKind.Text && !string.IsNullOrEmpty(n.Text) && (n.Key.StartsWith("overlay:", StringComparison.Ordinal) || n.Key.StartsWith("transport:", StringComparison.Ordinal) || n.Key.StartsWith("player:", StringComparison.Ordinal))))
                    if (n.X + n.W > sheet.X)
                        problems.Add(n.Key + " runs under the sheet");
                // The subtitle cue sits in the free area left of the sheet.
                var cue = frame.Nodes.FirstOrDefault(n => n.Key == "subtitle");
                if (cue != null && cue.X + cue.W > sheet.X)
                    problems.Add("subtitle runs under the sheet");
            }
            return problems;
        }

        /// Chrome the subtitle cue's glyphs (estimated ink, not its 1280 px box) are drawn over. Reported, not asserted:
        /// where the cue goes while the credits card, the next-episode preview or the seek bar shows is an open design call.
        internal static List<string> CueCollisions(UiFrame frame)
        {
            var found = new List<string>();
            var sub = frame.Nodes.FirstOrDefault(n => n.Key == "subtitle");
            if (sub == null)
                return found;
            var lines = (sub.Text ?? "").Split('\n');
            var perLine = Math.Max(10, (int)(sub.W / (sub.FontSize * 0.52)));
            var widest = Math.Min(sub.W, (int)Math.Ceiling(lines.Max(l => Math.Min(l.Length, perLine)) * sub.FontSize * 0.52) + 28);
            var inkX = sub.X + (sub.W - widest) / 2;
            var inkY = sub.Y + 8;
            var inkB = sub.Y + sub.H - 8;
            foreach (var block in frame.Nodes.Where(n => n.Key == "credits:bg" || n.Key == "credits:play:bg" || n.Key == "overlay:next:bg" || n.Key == "transport:position"
                || n.Key == "transport:duration" || n.Key == "transport:state:bg" || n.Key == "transport:bar:head" || n.Key == "pause:title"))
                if (inkX < block.X + block.W && block.X < inkX + widest && inkY < block.Y + block.H && block.Y < inkB)
                    found.Add("subtitle ink (" + inkX + ".." + (inkX + widest) + ", " + inkY + ".." + inkB + ") covers " + block.Key);
            return found;
        }

        private readonly List<string> all = new List<string>();

        private void Audit(UiHarness h, string context)
        {
            var frame = UiLayout.Build(h.Shell);
            foreach (var p in Problems(frame))
                all.Add(context + ": " + p);
        }

        /// Every key of the keyboard's current layout focused in turn.
        private void AuditKeys(UiHarness h, OnScreenKeyboard kb, string context)
        {
            var labels = kb.Rows.SelectMany(r => r.Select(k => k.Label)).Distinct().ToList();
            Assert.True(labels.Count > 10, context + ": only " + labels.Count + " keys");
            foreach (var label in labels)
            {
                Assert.True(kb.FocusLabel(label), context + ": " + label);
                Audit(h, context + " key " + label);
            }
        }

        private void AssertClean()
        {
            foreach (var p in all.Distinct())
                output.WriteLine(p);
            Assert.True(all.Count == 0, all.Distinct().Count() + " problems:\n" + string.Join("\n", all.Distinct().Take(80)));
        }

        // ---- data ----

        private sealed class ListCatalog : ISourceCatalog
        {
            public IReadOnlyList<SourceEntry> Entries;
            public Task<IReadOnlyList<SourceEntry>> GetAsync(MetaDetail meta, VideoInfo video, SourceOptions options, CancellationToken token) => Task.FromResult(Entries);
        }

        private static AddonStreamItem Stream(string title, string hash) => new AddonStreamItem
        {
            AddonId = "torrentio", AddonName = "Torrentio", Name = "Torrentio\n1080p", Title = title, InfoHash = hash, FileIdx = 0, Filename = title.Split('\n')[0]
        };

        /// A long-running show: 24 seasons, long episode titles, an upcoming episode, watched and part-watched ones.
        private static MetaDetail LongShow(DateTimeOffset now)
        {
            var videos = new List<VideoInfo>();
            for (var s = 1; s <= 24; s++)
                for (var e = 1; e <= (s == 1 ? 12 : 3); e++)
                    videos.Add(new VideoInfo
                    {
                        Id = "tt0096697:" + s + ":" + e, Season = s, Episode = e,
                        Title = e % 3 == 0 ? null : "An Episode Whose Title Goes On For Quite A While, Season " + s + " Part " + e,
                        Released = s == 24 && e == 3 ? now.AddDays(5) : now.AddDays(-9000 + s * 300 + e)
                    });
            videos.Add(new VideoInfo { Id = "tt0096697:0:1", Season = 0, Episode = 1, Title = "Special", Released = now.AddDays(-4000) });
            return new MetaDetail
            {
                Summary = new MetaSummary { Id = "tt0096697", Type = MediaType.Series, Name = "The Extraordinarily Long Named Animated Family Comedy Show", ReleaseInfo = "1989–2026" },
                Genres = new[] { "Animation", "Comedy", "Science Fiction & Fantasy", "Family" },
                Description = Long,
                Videos = videos
            };
        }

        private static UiHarness Harness()
        {
            var h = new UiHarness();
            var extras = new FakeExtras();
            var episodes = UiHarness.Series.Videos.ToDictionary(v => v.Id, v => new EpisodeExtras { Overview = Long, Thumbnail = "https://img/" + v.Id + ".jpg" });
            extras.Items["tt0903747"] = new MetaExtras
            {
                Rating = "9.5", Runtime = "49 min", Description = Long, Genres = new[] { "Crime", "Drama", "Thriller" }, Cast = new[] { "Bryan Cranston", "Aaron Paul", "Anna Gunn", "Dean Norris" },
                Episodes = episodes, Trailers = new[] { "VFkjBy2b50Q" }
            };
            extras.Items["tt1727587"] = new MetaExtras { Rating = "7.4", Runtime = "1h 15min", Description = Long, Genres = new[] { "Animation", "Adventure", "Fantasy" }, Cast = new[] { "Halina Reijn", "Thom Hoffman", "Someone Else", "A Fourth Actor" } };
            var show = LongShow(h.Clock.UtcNow);
            h.Catalog.Metas[show.Summary.Id] = show;
            extras.Items[show.Summary.Id] = new MetaExtras
            {
                Rating = "8.7", Runtime = "22 min", Description = Long, Genres = show.Genres,
                Episodes = show.Videos.Where(v => v.Episode % 2 == 0).ToDictionary(v => v.Id, v => new EpisodeExtras { Overview = Long, Thumbnail = "https://img/" + v.Id + ".jpg" })
            };
            h.Shell.Services.Extras = extras;
            h.Shell.Services.Feedback = new RecordingFeedback();
            for (var i = 0; i < 9; i++)
            {
                var id = "tt80000" + i;
                var summary = new MetaSummary { Id = id, Type = i % 2 == 0 ? MediaType.Movie : MediaType.Series, Name = "A Considerably Longer Search Result Title " + i, ReleaseInfo = "2021", Poster = "https://img/" + id + ".jpg" };
                h.Catalog.Metas[id] = new MetaDetail { Summary = summary, Videos = Array.Empty<VideoInfo>() };
                h.Catalog.SearchResults.Add(summary);
            }
            h.Library.Entries["tt0903747"] = new LibraryEntry
            {
                Id = "tt0903747", Name = "Breaking Bad", Type = MediaType.Series, Modified = h.Clock.UtcNow,
                State = new LibraryState { VideoId = "tt0903747:1:2", TimeOffsetMs = 600_000, DurationMs = 2_800_000 }
            };
            h.Library.Entries[show.Summary.Id] = new LibraryEntry
            {
                Id = show.Summary.Id, Name = show.Summary.Name, Type = MediaType.Series, Modified = h.Clock.UtcNow.AddDays(-1),
                State = new LibraryState { VideoId = "tt0096697:1:2", TimeOffsetMs = 300_000, DurationMs = 1_300_000 }
            };
            h.Library.WatchedIds.Add("tt0096697:1:1");
            return h;
        }

        // ---- title page ----

        [Fact]
        public void TitlePageIsClean()
        {
            var h = Harness();
            h.Shell.Start(new HomeViewModel());

            var movie = new DetailsViewModel(MediaType.Movie, "tt1727587");
            h.Shell.Push(movie);
            Audit(h, "movie loading");
            h.Wait(300);
            for (var i = 0; i < movie.Actions.Count; i++)
            {
                Audit(h, "movie action " + i);
                h.Press(RemoteKey.Right);
            }
            h.Shell.Pop();

            var series = new DetailsViewModel(MediaType.Series, "tt0903747");
            h.Shell.Push(series);
            h.Wait(300);
            Audit(h, "series");
            h.Wait(4000);   // the header preview starts behind the page
            Audit(h, "series preview " + (series.TrailerId != null));
            h.Press(RemoteKey.Down);
            Audit(h, "series seasons");
            h.Press(RemoteKey.Down);
            Assert.Equal(DetailsFocus.Episodes, series.Focus);
            for (var i = 0; i < 4; i++)
            {
                Audit(h, "series episode " + series.EpisodeIndex);
                h.Press(RemoteKey.Right);
                Audit(h, "series episode actions " + series.EpisodeIndex);
                h.Press(RemoteKey.Right);
                Audit(h, "series episode queue " + series.EpisodeIndex);
                h.Press(RemoteKey.Left, RemoteKey.Left, RemoteKey.Down);
            }
            h.Shell.Pop();

            // 24 seasons, long titles, no logo, in the library: every season tab, then episodes of the last season.
            var show = new DetailsViewModel(MediaType.Series, "tt0096697");
            h.Shell.Push(show);
            h.Wait(300);
            Audit(h, "long show");
            for (var i = 0; i < 6 && show.Focus != DetailsFocus.Seasons; i++)
                h.Press(RemoteKey.Down);
            Assert.Equal(DetailsFocus.Seasons, show.Focus);
            for (var i = 0; i < show.Seasons.Count; i++)
            {
                Audit(h, "long show season tab " + i);
                // The focused tab is always whole and inside the safe area (the tabs glide like any other strip).
                var tab = UiLayout.Build(h.Shell).Nodes.FirstOrDefault(n => n.Key == "season:" + show.SeasonIndex + ":bg");
                if (tab == null || tab.X < UiScale.SafeX - 8 || tab.X + tab.W > UiScale.Right + 8)
                    all.Add("long show season tab " + i + ": focused tab " + (tab == null ? "missing" : tab.X + ".." + (tab.X + tab.W)) + " is off the safe area");
                h.Press(RemoteKey.Right);
            }
            h.Press(RemoteKey.Down);
            for (var i = 0; i < 4; i++)
            {
                Audit(h, "long show last season episode " + show.EpisodeIndex);
                h.Press(RemoteKey.Down);
            }
            h.Press(RemoteKey.Up, RemoteKey.Up, RemoteKey.Up, RemoteKey.Up);
            for (var i = 0; i < show.Seasons.Count; i++)
                h.Press(RemoteKey.Left);
            Audit(h, "long show back at season 1");
            AssertClean();
        }

        [Fact]
        public void TitlePageTrailerViewIsClean()
        {
            var h = Harness();
            h.Shell.Start(new HomeViewModel());
            var details = new DetailsViewModel(MediaType.Series, "tt0903747");
            h.Shell.Push(details);
            h.Wait(300);
            while (details.Actions[details.ActionIndex].Action != DetailsAction.Trailer) h.Press(RemoteKey.Right);
            h.Press(RemoteKey.Select);
            Assert.True(details.Immersive);
            Audit(h, "trailer view");
            h.Shell.Services.ReportTrailerStarted(details.TrailerId);
            h.Wait(UiLayout.TrailerCompactDelayMs + 200);
            Audit(h, "compact trailer view");
            AssertClean();
        }

        // ---- search ----

        [Fact]
        public void SearchIsClean()
        {
            var h = Harness();
            h.Shell.Start(new HomeViewModel());
            var vm = new SearchViewModel();
            h.Shell.Push(vm);
            h.Wait(300);
            Audit(h, "search empty");
            foreach (var c in "breaking")
            {
                vm.Keyboard.FocusLabel(c.ToString());
                h.Press(RemoteKey.Select);
            }
            Audit(h, "search typing");
            h.Wait(600);
            Audit(h, "search typed");
            // Every key of the English search layout.
            AuditKeys(h, vm.Keyboard, "search English");
            for (var i = 0; i < 8 && vm.Focus == SearchFocus.Keyboard; i++)
                h.Press(RemoteKey.Right);
            for (var i = 0; i < vm.Items.Count; i++)
            {
                Audit(h, "search result " + i);
                h.Press(i % SearchViewModel.Columns == SearchViewModel.Columns - 1 ? RemoteKey.Down : RemoteKey.Right);
            }
            h.Wait(1500);
            Audit(h, "search result settled");
            AssertClean();
        }

        [Fact]
        public void SearchWhileSearchingIsClean()
        {
            var h = Harness();
            var gated = new GatedSearch();
            h.Shell.Services.Search = gated;
            h.Shell.Start(new HomeViewModel());
            var vm = new SearchViewModel();
            h.Shell.Push(vm);
            foreach (var c in "a very long query that keeps going on")
            {
                vm.Keyboard.FocusLabel(c == ' ' ? "Space" : c.ToString());
                h.Press(RemoteKey.Select);
            }
            h.Wait(600);
            Assert.True(vm.Searching);
            Audit(h, "search searching");
            AssertClean();
        }

        // ---- browse ----

        private sealed class BrowseSource : IBrowseSource
        {
            public int Count = 60;
            public bool Fail;
            public TaskCompletionSource<bool> Gate;

            public async Task<IReadOnlyList<BrowseItem>> GetAsync(MediaType type, string genre, int skip, CancellationToken token)
            {
                if (Gate != null)
                    await Gate.Task.ConfigureAwait(false);
                if (Fail)
                    throw new InvalidOperationException("The catalog add-on answered 503 Service Unavailable for every page it was asked for");
                return Enumerable.Range(skip, Math.Max(0, Math.Min(20, Count - skip))).Select(i => new BrowseItem
                {
                    Meta = new MetaSummary { Id = "tt70" + i.ToString("0000"), Type = type, Name = "A Considerably Longer Catalog Title Number " + i, ReleaseInfo = "2019", Poster = "https://img/b" + i + ".jpg" },
                    Extras = new MetaExtras { Rating = "7." + i % 10, Runtime = "1h 52min", Genres = new[] { "Drama", "Science Fiction & Fantasy", "Mystery" }, Description = Long }
                }).ToList();
            }
        }

        [Fact]
        public void BrowseEmptyErrorAndReloadStatesAreClean()
        {
            var h = Harness();
            var source = new BrowseSource { Count = 0 };
            h.Shell.Services.Browse = source;
            h.Shell.Start(new HomeViewModel());
            var browse = new BrowseViewModel();
            h.Shell.Push(browse);
            h.Wait(300);
            Assert.Empty(browse.Results);
            Assert.False(browse.Loading);
            var frame = UiLayout.Build(h.Shell);
            // An empty catalog says so instead of showing a blank page.
            Assert.Contains(FrameChecks.VisibleText(frame), n => n.Key == "browse:empty");
            Audit(h, "browse empty");
            h.Shell.Pop();

            source.Count = 60;
            source.Fail = true;
            browse = new BrowseViewModel();
            h.Shell.Push(browse);
            h.Wait(300);
            Assert.NotNull(browse.Error);
            Audit(h, "browse error");
            Assert.DoesNotContain(UiLayout.Build(h.Shell).Nodes, n => n.Key == "browse:empty");   // the error line says it
            h.Shell.Pop();

            // A filter change reloads while the old titles are still on screen: no "Loading" line across their art.
            source.Fail = false;
            browse = new BrowseViewModel();
            h.Shell.Push(browse);
            h.Wait(300);
            Assert.NotEmpty(browse.Results);
            source.Gate = new TaskCompletionSource<bool>();
            h.Press(RemoteKey.Select);   // Type dropdown
            h.Press(RemoteKey.Down, RemoteKey.Select);
            Assert.True(browse.Loading);
            Audit(h, "browse reloading");
            Assert.DoesNotContain(UiLayout.Build(h.Shell).Nodes, n => n.Key == "browse:loading" && browse.Results.Count > 0);
            source.Gate.SetResult(true);
            h.Until(() => !browse.Loading);
            h.Wait(300);
            Audit(h, "browse reloaded");
            AssertClean();
        }

        [Fact]
        public void BrowseIsClean()
        {
            var h = Harness();
            h.Shell.Services.Browse = new BrowseSource();
            h.Shell.Start(new HomeViewModel());
            var browse = new BrowseViewModel();
            h.Shell.Push(browse);
            Audit(h, "browse loading");
            h.Wait(300);
            Audit(h, "browse filters");
            for (var i = 0; i < BrowseViewModel.Filters.Count; i++)
            {
                h.Press(RemoteKey.Select);
                Assert.True(browse.DropdownOpen);
                var options = BrowseViewModel.Options[BrowseViewModel.Filters[i]].Length;
                for (var o = 0; o < options; o++)
                {
                    Audit(h, "browse dropdown " + BrowseViewModel.Filters[i] + " option " + o);
                    h.Press(RemoteKey.Down);
                }
                h.Press(RemoteKey.Back);
                h.Press(RemoteKey.Right);
            }
            Audit(h, "browse last filter");
            h.Press(RemoteKey.Down);
            Assert.True(browse.Results.Count > 12, browse.Results.Count + " results");
            for (var i = 0; i < Math.Min(12, browse.Results.Count); i++)
            {
                Audit(h, "browse grid " + i);
                h.Press(RemoteKey.Right);
            }
            AssertClean();
        }

        // ---- source picker ----

        [Fact]
        public void SourcePickerIsClean()
        {
            var h = Harness();
            var meta = UiHarness.Movie;
            var streams = new[]
            {
                Stream("Sintel.2010.1080p.WEB-DL.DDP5.1.H.264.Multi.English.Hebrew.Spanish.French.German.Italian.Subs-NTb.mkv\n\U0001F464 412 \U0001F4BE 2.3 GB\n\U0001F1EC\U0001F1E7 / \U0001F1EE\U0001F1F1", "1111111111111111111111111111111111111111"),
                Stream("Sintel.2010.2160p.WEB-DL.DV.HDR10Plus.DDP5.1.Atmos.HEVC-SomeVeryLongReleaseGroupName.mkv\n\U0001F464 60 \U0001F4BE 15.8 GB", "3333333333333333333333333333333333333333"),
                Stream("Sintel.2010.720p.BluRay.x264.AAC.mkv\n\U0001F464 300 \U0001F4BE 900 MB", "4444444444444444444444444444444444444444"),
                Stream("Sintel.2010.1080p.WEB.AV1.Opus.mkv\n\U0001F464 90 \U0001F4BE 900 MB", "2222222222222222222222222222222222222222"),
                Stream("Sintel.2010.1080p.BluRay.x265.10bit.EAC3.5.1.mkv\n\U0001F464 1200 \U0001F4BE 4.4 GB", "5555555555555555555555555555555555555555"),
                Stream("Sintel.2010.480p.DVDRip.XviD.mkv\n\U0001F464 3 \U0001F4BE 700 MB", "6666666666666666666666666666666666666666"),
                Stream("Sintel.2010.576p.WEB.mkv\n\U0001F464 12 \U0001F4BE 800 MB", "7777777777777777777777777777777777777777"),
                Stream("Sintel.2010.CAM.mkv\n\U0001F464 5 \U0001F4BE 1.1 GB", "8888888888888888888888888888888888888888"),
            };
            h.Shell.Services.SourceCatalog = new ListCatalog { Entries = AddonSourceCatalog.FromStreams(streams, meta, null, new SourceOptions(), DeviceCaps.Ru7100) };
            h.Shell.Start(new HomeViewModel());
            var picker = new SourcePickerViewModel(meta, null, 0, PlaybackMode.Single, false);
            h.Shell.Push(picker);
            Audit(h, "sources");
            for (var i = 0; i < picker.Entries.Count + 1; i++)
            {
                Audit(h, "sources row " + picker.Index);
                h.Press(RemoteKey.Down);
            }
            h.Press(RemoteKey.Up, RemoteKey.Up, RemoteKey.Up, RemoteKey.Up, RemoteKey.Up, RemoteKey.Up, RemoteKey.Up, RemoteKey.Up, RemoteKey.Up, RemoteKey.Up);
            h.Press(RemoteKey.Up);
            for (var i = 0; i < picker.Qualities.Count + 1; i++)
            {
                Audit(h, "sources toolbar " + picker.ToolbarIndex);
                h.Press(RemoteKey.Right);
            }
            if (picker.HiddenCount > 0)
            {
                h.Press(RemoteKey.Select);   // show unplayable
                Assert.True(picker.ShowHidden);
                h.Press(RemoteKey.Down);
                for (var i = 0; i < picker.Entries.Count + 1; i++)
                {
                    Audit(h, "sources with unplayable row " + picker.Index);
                    h.Press(RemoteKey.Down);
                }
            }
            output.WriteLine("entries " + picker.Entries.Count + ", hidden " + picker.HiddenCount);
            AssertClean();
        }

        private sealed class GatedCatalog : ISourceCatalog
        {
            public TaskCompletionSource<IReadOnlyList<SourceEntry>> Gate = new TaskCompletionSource<IReadOnlyList<SourceEntry>>();
            public Task<IReadOnlyList<SourceEntry>> GetAsync(MetaDetail meta, VideoInfo video, SourceOptions options, CancellationToken token) => Gate.Task;
        }

        [Fact]
        public void SourcePickerLoadingAndEmptyAreClean()
        {
            var h = Harness();
            var catalog = new GatedCatalog();
            h.Shell.Services.SourceCatalog = catalog;
            h.Shell.Start(new HomeViewModel());
            var picker = new SourcePickerViewModel(h.Catalog.Metas["tt0096697"], h.Catalog.Metas["tt0096697"].Videos[0], 0, PlaybackMode.Single, true);
            h.Shell.Push(picker);
            Assert.True(picker.Loading);
            Audit(h, "sources loading (switching)");
            catalog.Gate.SetResult(Array.Empty<SourceEntry>());
            h.Until(() => !picker.Loading);
            h.Shell.Tick();
            Assert.Empty(picker.Entries);
            Assert.Contains(UiLayout.Build(h.Shell).Nodes, n => n.Key == "sources:empty");
            Audit(h, "sources empty");
            AssertClean();
        }

        // ---- player ----

        private static void Cue(UiHarness h, string text)
        {
            h.Player.Snapshot.SubtitleText = text;
            h.Shell.Tick();
        }

        [Fact]
        public void PlayerStartFailureAndEndCardsAreClean()
        {
            var h = Harness();
            h.Shell.Start(new HomeViewModel());
            var meta = h.Catalog.Metas["tt0096697"];
            var vm = h.Shell.StartPlayback(new PlayRequest { Meta = meta, Video = meta.Videos[1], ResumeMs = 0 });
            h.Player.Snapshot.SessionActive = false;
            // The engine's own status lines (SessionPlayerControls.StatusText), the longest of each stage.
            var statuses = new[] { "Finding the title", "Trying other sources · 12 tried of 40", "Starting next: The Extraordinarily Long Named Animated Family Comedy Show S12:E3" };
            for (var step = 1; step <= 3; step++)
            {
                h.Player.Snapshot.StartStep = step;
                h.Player.Snapshot.StatusText = statuses[step - 1];
                h.Wait(4000);
                Assert.True(vm.Loading);
                Audit(h, "start step " + step);
            }
            // Failure card: the session went away with an error.
            h.Player.Snapshot.StartStep = 0;
            h.Player.Snapshot.SessionActive = true;
            h.Player.Snapshot.State = PlayerState.Playing;
            h.Player.Snapshot.PositionMs = 10_000;
            h.Shell.Tick();
            h.Player.Snapshot.SessionActive = false;
            h.Player.Snapshot.State = PlayerState.Error;
            h.Player.Snapshot.Error = "The source stopped sending data after the connection to every peer in the swarm timed out (code 0x80070057)";
            h.Shell.Tick();
            Assert.Equal(PlayerCard.Failed, vm.Card);
            for (var i = 0; i < vm.CardButtons.Count; i++)
            {
                Audit(h, "failure card button " + i);
                h.Press(RemoteKey.Right);
            }

            // End card: a series episode completed.
            var ended = h.Shell.StartPlayback(new PlayRequest { Meta = meta, Video = meta.Videos[1], ResumeMs = 0 });
            h.Player.Snapshot.Error = null;
            h.Player.Snapshot.SessionActive = true;
            h.Player.Snapshot.State = PlayerState.Playing;
            h.Player.Snapshot.Meta = meta;
            h.Player.Snapshot.Video = meta.Videos[1];
            h.Shell.Tick();
            h.Player.Snapshot.SessionActive = false;
            h.Player.Snapshot.State = PlayerState.Completed;
            h.Shell.Tick();
            Assert.Equal(PlayerCard.Ended, ended.Card);
            for (var i = 0; i < ended.CardButtons.Count; i++)
            {
                Audit(h, "end card button " + i);
                h.Press(RemoteKey.Right);
            }
            AssertClean();
        }

        [Fact]
        public void PlayerBufferingBesideEverySheetIsClean()
        {
            var h = Harness();
            var vm = h.StartEpisode();
            h.Player.Snapshot.Title = "Breaking Bad";
            h.Player.Snapshot.EpisodeLabel = "S1:E1 · Pilot";
            h.Player.Snapshot.SourceLabel = "1080p · 2.3 GB · Torrentio";
            h.Player.Snapshot.State = PlayerState.Buffering;
            h.Player.Snapshot.BufferingPercent = 42;
            h.Shell.Tick();
            Audit(h, "buffering");
            // The engine's real lines (SessionPlayerControls.StatusText) and a player error.
            foreach (var status in new[] { "Trying other sources · 12 tried of 40", "Switching to another source", "Buffering · 37 peers", null })
            {
                h.Player.Snapshot.StatusText = status;
                h.Player.Snapshot.Error = status == null ? "The TV's player stopped: the stream format changed mid-way" : null;
                h.Player.Snapshot.State = status == null ? PlayerState.Error : PlayerState.Buffering;
                if (vm.OverlayVisible)
                    h.Press(RemoteKey.Back);
                h.Shell.Tick();
                var what = status ?? "error";
                Audit(h, "status " + what);
                h.Press(RemoteKey.Select);
                Audit(h, "status overlay " + what);
                foreach (var row in vm.Actions)
                {
                    h.FocusRow(vm, row);
                    Audit(h, "status overlay row " + row + " " + what);
                }
                h.FocusRow(vm, OverlayRow.AudioSubtitles);
                h.Press(RemoteKey.Select);
                Assert.Equal(PlayerPanel.Tracks, vm.Panel);
                Audit(h, "status beside tracks " + what);
                h.Press(RemoteKey.Back);
                h.FocusRow(vm, OverlayRow.Episodes);
                h.Press(RemoteKey.Select);
                Assert.Equal(PlayerPanel.Episodes, vm.Panel);
                Audit(h, "status beside episodes " + what);
                h.Press(RemoteKey.Back);
                h.FocusRow(vm, OverlayRow.More);
                h.Press(RemoteKey.Select);
                Assert.Equal(PlayerPanel.More, vm.Panel);
                Audit(h, "status beside more " + what);
                h.Press(RemoteKey.Back);
            }
            AssertClean();
        }

        [Fact]
        public void PlayerOverlayAndSheetsWithACueAreClean()
        {
            var h = Harness();
            var vm = h.StartEpisode();
            h.Player.Snapshot.Title = "Breaking Bad";
            h.Player.Snapshot.EpisodeLabel = "S1:E1 · Pilot";
            h.Player.Snapshot.SourceLabel = "2160p · DV · 15.8 GB · Torrentio";
            h.Player.Snapshot.AudioTracks = Enumerable.Range(0, 9).Select(i => new TrackInfo { Index = i, Language = i % 2 == 0 ? "eng" : "jpn", Label = "Commentary track with the director and the cast " + i }).ToArray();
            h.Player.Snapshot.Subtitles = Enumerable.Range(0, 18).Select(i => new SubtitleOption { Id = "external:" + i, Language = new[] { "eng", "heb", "spa", "fre", "ger", "ita" }[i % 6], External = true, Label = "OpenSubtitles · Breaking.Bad.S01E01.1080p.BluRay release " + i }).ToArray();
            h.Player.Snapshot.SelectedSubtitleId = "external:1";
            const string cue = "I am not in danger, Skyler. I am the danger. A guy opens his door and gets shot, and you think that of me?";
            Cue(h, cue);
            Audit(h, "cue");
            Cue(h, "אני לא בסכנה, סקיילר. אני הסכנה.\nבחור פותח את הדלת ונורה, ואת חושבת שזה אני?");
            Audit(h, "hebrew cue");
            Cue(h, cue);
            h.Press(RemoteKey.Select);
            Audit(h, "overlay");
            foreach (var row in vm.Actions)
            {
                h.FocusRow(vm, row);
                Audit(h, "overlay row " + row);
            }
            h.FocusRow(vm, OverlayRow.More);
            h.Press(RemoteKey.Select);
            for (var i = 0; i < vm.MoreRows.Count; i++)
            {
                Audit(h, "more " + vm.FocusedMoreRow);
                h.Press(RemoteKey.Down);
            }
            h.Press(RemoteKey.Back);
            h.FocusRow(vm, OverlayRow.AudioSubtitles);
            h.Press(RemoteKey.Select);
            for (var i = 0; i < h.Player.Snapshot.AudioTracks.Count; i++)
            {
                Audit(h, "tracks audio " + vm.AudioIndex);
                h.Press(RemoteKey.Down);
            }
            h.Press(RemoteKey.Right);
            for (var i = 0; i < vm.SubtitleChoices.Count; i++)
            {
                Audit(h, "tracks subs " + vm.SubtitleIndex);
                h.Press(RemoteKey.Down);
            }
            h.Press(RemoteKey.Back);
            h.OpenSubtitleSettings(vm);
            for (var i = 0; i < PlayerViewModel.StyleRows.Count; i++)
            {
                Audit(h, "style " + vm.FocusedStyleRow);
                h.Press(RemoteKey.Down);
            }
            h.Press(RemoteKey.Back, RemoteKey.Back);
            h.FocusRow(vm, OverlayRow.Episodes);
            h.Press(RemoteKey.Select);
            for (var i = 0; i < 4; i++)
            {
                Audit(h, "episodes panel " + vm.EpisodesIndex);
                h.Press(RemoteKey.Down);
            }
            AssertClean();
        }

        [Fact]
        public void PlayerSeekPauseAndCreditsWithACueAreClean()
        {
            var h = Harness();
            var vm = h.StartEpisode(1_150_000);
            h.Player.Snapshot.Title = "Breaking Bad";
            h.Player.Snapshot.EpisodeLabel = "S1:E1 · Pilot";
            h.Player.Snapshot.DurationMs = 1_200_000;
            h.Player.Snapshot.Binge = true;
            h.Shell.Tick();
            Cue(h, "Say my name.");
            Assert.True(vm.CreditsCardVisible);
            Audit(h, "credits with a cue");
            Cue(h, "You're goddamn right. And a much longer second sentence here so the cue wraps onto two lines.");
            Audit(h, "credits with a long cue");
            h.Press(RemoteKey.Back);
            h.Press(RemoteKey.Left);
            Assert.True(vm.ScrubActive);
            Audit(h, "scrub preview");
            h.Press(RemoteKey.Back);
            h.Press(RemoteKey.Rewind);
            Assert.True(vm.SeekIndicatorVisible);
            Audit(h, "seek indicator with a cue");
            h.Wait(5000);
            h.Press(RemoteKey.Play);
            h.Player.Pause();
            h.Shell.Tick();
            output.WriteLine("pause strip " + vm.PauseStripVisible);
            Audit(h, "pause strip with a cue");
            AssertClean();
        }

        /// Open design call (reported, not fixed): the cue keeps its place while the credits card, the overlay's
        /// next-episode preview or the seek bar shows, so a long cue is drawn over them. Sheets already move the cue
        /// into the free area; whether these should too (or the cue rise above them) needs the user's call.
        [Fact(Skip = "Open design call: subtitle placement over the credits card, next-episode preview and seek bar")]
        public void TheCueNeverCoversPlayerChrome()
        {
            var h = Harness();
            var vm = h.StartEpisode(1_150_000);
            h.Player.Snapshot.DurationMs = 1_200_000;
            h.Player.Snapshot.Binge = true;
            Cue(h, "You're goddamn right. And a much longer second sentence here so the cue wraps onto two lines.");
            Assert.True(vm.CreditsCardVisible);
            all.AddRange(CueCollisions(UiLayout.Build(h.Shell)).Select(p => "credits: " + p));
            h.Press(RemoteKey.Back, RemoteKey.Left);
            all.AddRange(CueCollisions(UiLayout.Build(h.Shell)).Select(p => "seek: " + p));
            h.Wait(5000);
            h.Press(RemoteKey.Select);
            h.FocusRow(vm, OverlayRow.NextEpisode);
            all.AddRange(CueCollisions(UiLayout.Build(h.Shell)).Select(p => "next preview: " + p));
            AssertClean();
        }

        // ---- account screens, dialogs, toasts ----

        [Fact]
        public void AccountScreensDialogsAndToastsAreClean()
        {
            var h = Harness();
            for (var i = 0; i < 14; i++)
                h.Addons.Installed.Add(new AddonDescriptor
                {
                    Id = "addon" + i, Name = "A Community Add-on With A Long Name Number " + i,
                    TransportUrl = "https://some-addon.example-host.strem.fun/providers=yts,eztv,rarbg|language=english|sort=quality/" + i + "/manifest.json",
                    Resources = new[] { "catalog", "meta", "stream", "subtitles" }
                });
            h.Shell.Start(new HomeViewModel());
            h.Shell.Push(new AddonsViewModel());
            h.Wait(200);
            for (var i = 0; i < 16; i++)
            {
                Audit(h, "add-ons " + i);
                h.Press(RemoteKey.Down);
            }
            h.Press(RemoteKey.Select);   // remove dialog with a long URL message
            Audit(h, "add-on remove dialog");
            h.Press(RemoteKey.Back);
            h.Shell.Pop();

            h.Shell.Push(new QueueViewModel());
            h.Wait(200);
            Audit(h, "queue empty");
            h.Shell.Pop();
            h.Queue.State = new QueueSnapshot
            {
                Status = "playing", CurrentIndex = 2,
                Items = Enumerable.Range(1, 14).Select(i => new QueueItemView { MetaId = "tt0903747", Name = "The Extraordinarily Long Named Animated Family Comedy Show", VideoId = "tt0903747:1:" + i, Season = 12, Episode = i, Title = "An Episode With A Rather Long Title That Keeps Going " + i }).ToList()
            };
            h.Shell.Push(new QueueViewModel());
            h.Wait(200);
            Audit(h, "queue");
            for (var i = 0; i < 15; i++)
            {
                h.Press(RemoteKey.Down);
                Audit(h, "queue item " + i);
            }
            h.Shell.Pop();

            h.Shell.Push(new SignInViewModel());
            h.Wait(200);
            Audit(h, "sign-in");
            h.Shell.Pop();

            var details = new DetailsViewModel(MediaType.Series, "tt0096697");
            h.Shell.Push(details);
            h.Wait(300);
            foreach (var action in new[] { DetailsAction.More, DetailsAction.Library, DetailsAction.Rate })
            {
                var index = details.Actions.ToList().FindIndex(a => a.Action == action);
                if (index < 0)
                {
                    output.WriteLine("no action " + action);
                    continue;
                }
                while (details.ActionIndex < index) h.Press(RemoteKey.Right);
                while (details.ActionIndex > index) h.Press(RemoteKey.Left);
                h.Press(RemoteKey.Select);
                Assert.NotNull(h.Shell.Dialog);
                for (var i = 0; i < h.Shell.Dialog.Buttons.Count; i++)
                {
                    Audit(h, "dialog " + action + " button " + i);
                    h.Press(RemoteKey.Down);
                }
                h.Press(RemoteKey.Back);
            }
            h.Shell.Pop();

            // Settings screen from the Home menu.
            var home = (HomeViewModel)h.Shell.Current;
            h.Press(RemoteKey.Up);
            while (home.FocusedTile.Action != TileAction.Motion)
                h.Press(RemoteKey.Right);
            h.Press(RemoteKey.Select);
            var settings = Assert.IsType<SettingsViewModel>(h.Shell.Current);
            for (var i = 0; i < settings.Rows.Count; i++)
            {
                Audit(h, "settings row " + i);
                h.Press(RemoteKey.Down);
            }
            // Settings → Stremio account opens its own dialog.
            var account = settings.Rows.ToList().FindIndex(r => r == SettingsRow.Account);
            Assert.True(account >= 0);
            for (var i = settings.Rows.Count; i > 0; i--) h.Press(RemoteKey.Up);
            for (var i = 0; i < account; i++) h.Press(RemoteKey.Down);
            h.Press(RemoteKey.Select);
            Assert.Equal("Stremio account", h.Shell.Dialog?.Title);
            for (var i = 0; i < h.Shell.Dialog.Buttons.Count; i++)
            {
                Audit(h, "account dialog button " + i);
                h.Press(RemoteKey.Down);
            }
            h.Press(RemoteKey.Back);
            h.Press(RemoteKey.Back);

            h.Shell.ShowToast("Added to my library");
            Audit(h, "short toast");
            h.Shell.ShowToast("Thanks. More like The Extraordinarily Long Named Animated Family Comedy Show coming up.");
            Audit(h, "long toast");
            h.Wait(8000);   // the toast times out before the next screens
            Assert.Null(h.Shell.Toast);

            h.Shell.Push(new AddonsViewModel());
            h.Wait(200);
            h.Press(RemoteKey.Select);
            Assert.IsType<TextEntryViewModel>(h.Shell.Current);
            var entry = (TextEntryViewModel)h.Shell.Current;
            Audit(h, "text entry");
            entry.Keyboard.Text = "https://torrentio.strem.fun/providers=yts,eztv,rarbg,1337x,thepiratebay,kickasstorrents|language=hebrew|qualityfilter=480p,scr,cam/manifest.json";
            Audit(h, "text entry long url");
            AuditKeys(h, entry.Keyboard, "url letters");
            Assert.True(entry.Keyboard.FocusLabel("abc"));
            h.Press(RemoteKey.Select);   // shift
            AuditKeys(h, entry.Keyboard, "url capitals");
            Assert.True(entry.Keyboard.FocusLabel("?#&"));
            h.Press(RemoteKey.Select);
            Assert.Equal(KeyboardLayout.Symbols, entry.Keyboard.Layout);
            AuditKeys(h, entry.Keyboard, "url symbols");
            AssertClean();
        }

        // ---- pinned regressions ----

        private static int Width(string text, int size) => (int)Math.Ceiling(text.Length * size * UiFormat.GlyphWidth);

        /// The title page's facts drop genres from the end until the line fits, so "In your library" and the rating stay.
        [Fact]
        public void DetailsFactsDropGenresBeforeTheLibraryMark()
        {
            var facts = UiLayout.DetailsFacts("Series", new[] { "Animation", "Comedy", "Science Fiction & Fantasy" }, "1989–2026", "24 seasons", "★ 8.7", "In your library", 1400);
            Assert.EndsWith("★ 8.7  ·  In your library", facts);
            Assert.True(Width(facts, UiScale.Facts) <= 1400, facts);
            Assert.Contains("Animation", facts);
            Assert.DoesNotContain("Science Fiction", facts);
            Assert.Equal("Movie  ·  Drama, War  ·  2019  ·  1h 59min  ·  ★ 7.1",
                UiLayout.DetailsFacts("Movie", new[] { "Drama", "War" }, "2019", "1h 59min", "★ 7.1", null, 1400));
        }

        /// The focused source's file line gives the file name what the "Why: …" prefix leaves, cut in the middle so the
        /// release group at its end shows, and the whole line fits.
        [Fact]
        public void SourceFileLineKeepsTheReleaseGroupAfterALongWhy()
        {
            const string file = "Sintel.2010.1080p.WEB-DL.DDP5.1.H.264.Multi.English.Hebrew.Spanish.French.German.Italian.Subs-NTb.mkv";
            var line = UiLayout.FileLine("Why: English audio confirmed · Hebrew subtitles · healthy swarm · best quality among them · WEB-DL", " · ", file, 1680);
            Assert.True(Width(line, UiScale.Hint) <= 1680, line);
            Assert.StartsWith("Why: English audio confirmed", line);
            Assert.EndsWith("Subs-NTb.mkv", line);
            Assert.Equal("Short.mkv", UiLayout.FileLine("", " · ", "Short.mkv", 1680));
            Assert.Equal("WEB-DL · Short.mkv", UiLayout.FileLine("WEB-DL", " · ", "Short.mkv", 1680));
        }

        /// Beside the wide tracks sheet the buffering card is ~500 px wide: its line wraps onto Prose lines, whole.
        [Fact]
        public void BufferingStatusWrapsBesideTheTracksSheet()
        {
            var h = Harness();
            var vm = h.StartEpisode();
            h.Player.Snapshot.State = PlayerState.Buffering;
            h.Player.Snapshot.StatusText = "Trying other sources · 12 tried of 40";
            h.Shell.Tick();
            h.Press(RemoteKey.Select);
            h.FocusRow(vm, OverlayRow.AudioSubtitles);
            h.Press(RemoteKey.Select);
            Assert.Equal(PlayerPanel.Tracks, vm.Panel);
            var status = UiLayout.Build(h.Shell).Nodes.Single(n => n.Key == "player:status");
            Assert.True(status.Wrap);
            Assert.Equal(UiScale.Prose, status.FontSize);
            Assert.Equal("Trying other sources · 12 tried of 40", status.Text);
            Assert.True(status.X + status.W <= UiLayout.SidePanelX(vm) - 48);
        }
    }
}
