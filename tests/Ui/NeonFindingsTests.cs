using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ru7100.Core;
using Ru7100.Core.Addons;
using Ru7100.Core.Ui;
using Xunit;

namespace Ru7100.Tests.Ui
{
    /// Regression tests for the 2026-11-30 UI review: each test failed before its fix.
    public class NeonFindingsTests
    {
        // ---- #1 title page loads the TV's library signed out (Stremio is optional) ----

        [Fact]
        public void TitlePageShowsTheTvLibrarySignedOut()
        {
            var h = new UiHarness();
            h.Account.IsSignedIn = false;
            h.Library.Entries["tt0903747"] = new LibraryEntry { Id = "tt0903747", Name = "Breaking Bad", Type = MediaType.Series };
            h.Shell.Start(new HomeViewModel());
            var details = new DetailsViewModel(MediaType.Series, "tt0903747");
            h.Shell.Push(details);
            Assert.NotNull(details.Entry);
            Assert.True(details.InLibrary);
            Assert.Contains(details.Actions, a => a.Action == DetailsAction.Library && a.Label == "In my library");
        }

        // ---- #17 a library entry saved without a state ----

        [Fact]
        public void LibraryDialogCopesWithAnEntryWithoutState()
        {
            var h = new UiHarness();
            h.Library.Entries["tt0903747"] = new LibraryEntry { Id = "tt0903747", Name = "Breaking Bad", Type = MediaType.Series, State = null };
            h.Shell.Start(new HomeViewModel());
            var details = new DetailsViewModel(MediaType.Series, "tt0903747");
            h.Shell.Push(details);
            Assert.True(details.InLibrary);
            var at = details.Actions.ToList().FindIndex(a => a.Action == DetailsAction.Library);
            for (var i = details.ActionIndex; i < at; i++)
                h.Press(RemoteKey.Right);
            h.Press(RemoteKey.Select);
            Assert.NotNull(h.Shell.Dialog);
            Assert.Contains(h.Shell.Dialog.Buttons, b => b.Label == "Turn alerts off");
        }

        // ---- #2 Audio & subtitles with no audio tracks ----

        [Fact]
        public void AudioColumnWithoutTracksNeverIndexesOutOfRange()
        {
            var h = new UiHarness();
            var vm = h.StartEpisode();
            h.Player.Snapshot.AudioTracks = Array.Empty<TrackInfo>();
            h.Press(RemoteKey.Select);
            h.FocusRow(vm, OverlayRow.AudioSubtitles);
            h.Press(RemoteKey.Select);
            Assert.Equal(PlayerPanel.Tracks, vm.Panel);
            h.Press(RemoteKey.Left, RemoteKey.Down, RemoteKey.Select);
            Assert.Equal(0, vm.AudioIndex);
            Assert.DoesNotContain(h.Player.Commands, c => c.StartsWith("audio", StringComparison.Ordinal));
        }

        // ---- #8 switching episodes inside the player ----

        private static void PickEpisode(UiHarness h, PlayerViewModel vm, int downs)
        {
            h.FocusRow(vm, OverlayRow.Episodes);
            h.Press(RemoteKey.Select);
            Assert.Equal(PlayerPanel.Episodes, vm.Panel);
            for (var i = 0; i < downs; i++)
                h.Press(RemoteKey.Down);
            h.Press(RemoteKey.Select);
        }

        [Fact]
        public void EpisodeSwitchRestartsTheStartTimer()
        {
            var h = new UiHarness();
            var vm = h.StartEpisode();
            h.Clock.Advance(60_000);
            PickEpisode(h, vm, 1);
            Assert.Equal("tt0903747:1:2", h.Player.LastRequest.Video.Id);
            Assert.True(vm.StartElapsedMs < 5_000, "start timer still counts from the first episode: " + vm.StartElapsedMs);
        }

        [Fact]
        public void FailedEpisodeSwitchShowsTheFailureCardAndRetriesThatEpisode()
        {
            var h = new UiHarness();
            var vm = h.StartEpisode();
            h.Player.PlayGate = new TaskCompletionSource<bool>();
            PickEpisode(h, vm, 1);
            // The old session is gone while the new one is still starting: the player must stay.
            h.Player.Snapshot.SessionActive = false;
            h.Player.Snapshot.Meta = null;
            h.Player.Snapshot.Video = null;
            h.Player.Snapshot.Error = null;
            h.Wait(300);
            Assert.Same(vm, h.Shell.Current);
            h.Player.PlayGate.SetException(new InvalidOperationException("No playable sources."));
            h.Until(() => vm.Card == PlayerCard.Failed);
            h.Wait(200);
            Assert.Same(vm, h.Shell.Current);
            Assert.Equal(PlayerCard.Failed, vm.Card);
            h.Player.PlayGate = null;
            h.Press(RemoteKey.Select);   // Try again
            Assert.Equal("tt0903747:1:2", h.Player.LastRequest.Video.Id);
            Assert.Equal(0, h.Player.LastRequest.ResumeMs);   // not the old episode's position
        }

        [Fact]
        public void PreviousEpisodeGoesThroughTheSameStart()
        {
            var h = new UiHarness();
            var vm = h.StartEpisode(positionMs: 0);
            PickEpisode(h, vm, 1);
            h.Player.Snapshot.PositionMs = 2_000;
            h.Shell.Tick();
            h.Clock.Advance(60_000);
            h.Shell.HandleKey(RemoteKey.Previous);
            Assert.Equal("tt0903747:1:1", h.Player.LastRequest.Video.Id);
            Assert.True(vm.StartElapsedMs < 5_000);
        }

        // ---- #7 progressive search with an empty first batch ----

        private sealed class ScriptedSearch : IProgressiveSearchService
        {
            public readonly List<(string Query, Action<SearchResults> Partial, TaskCompletionSource<SearchResults> Done)> Calls =
                new List<(string, Action<SearchResults>, TaskCompletionSource<SearchResults>)>();

            public Task<SearchResults> SearchAsync(string query, CancellationToken token) => SearchAsync(query, null, token);

            public Task<SearchResults> SearchAsync(string query, Action<SearchResults> partial, CancellationToken token)
            {
                var done = new TaskCompletionSource<SearchResults>();
                token.Register(() => done.TrySetCanceled(token));
                Calls.Add((query, partial, done));
                return done.Task;
            }
        }

        private static SearchResults Results(string query, params string[] ids) => new SearchResults
        {
            Query = query,
            Items = ids.Select(id => new SearchItem { Meta = new MetaSummary { Id = id, Name = id, Type = MediaType.Movie, ReleaseInfo = "2015" } }).ToList()
        };

        [Fact]
        public void EmptyPartialBatchNeverLeavesFocusOnMissingChips()
        {
            var h = new UiHarness();
            var search = new ScriptedSearch();
            h.Shell.Services.Search = search;
            h.Shell.Start(new HomeViewModel());
            var vm = new SearchViewModel();
            h.Shell.Push(vm);
            vm.Keyboard.Text = "dark";
            vm.SearchNow();
            search.Calls.Single(c => c.Query == "dark").Done.SetResult(Results("dark", "tt1", "tt2"));
            for (var i = 0; i < 12 && vm.Focus != SearchFocus.Results; i++)
                h.Press(RemoteKey.Right);
            Assert.Equal(SearchFocus.Results, vm.Focus);
            h.Press(RemoteKey.Up);
            Assert.Equal(SearchFocus.Suggestions, vm.Focus);

            vm.Keyboard.Text = "lost";
            vm.SearchNow();
            search.Calls.Single(c => c.Query == "lost").Partial(Results("lost"));
            Assert.Empty(vm.Items);
            h.Press(RemoteKey.Right);
            h.Press(RemoteKey.Select);   // used to read Chips[0] of an empty list
            Assert.True(vm.SuggestionIndex >= 0);
            Assert.NotEqual(SearchFocus.Suggestions, vm.Focus);
        }

        // ---- #10 an IMDb-only card trailer that ends ----

        [Fact]
        public void CardTrailerWithoutYouTubeIdEndsOnItsTitleIdOrANullReport()
        {
            foreach (var byTitle in new[] { true, false })
            {
                var h = LayoutGridTests.FullHome();
                foreach (var extras in ((FakeExtras)h.Shell.Services.Extras).Items.Values)
                    extras.Trailers = Array.Empty<string>();   // no YouTube fallback: IMDb only
                var home = new HomeViewModel();
                h.Shell.Start(home);
                h.Shell.Services.LastInteractionMs = 0;
                h.Shell.Services.PreviewInteractionWindowMs = long.MaxValue / 4;
                h.Wait(h.Shell.Services.CardPopDelayMs + 1400);
                Assert.True(home.CardTrailerPlaying);
                Assert.Null(home.CardTrailerVideoId);   // IMDb only
                h.Shell.Services.ReportTrailerEnded(byTitle ? home.CardTrailerTitleId : null);
                h.Wait(200);
                Assert.False(home.CardTrailerPlaying);
                Assert.NotNull(home.PoppedTile);
            }
        }

        // ---- #11 / #13 source picker ----

        private sealed class ListCatalog : ISourceCatalog
        {
            public IReadOnlyList<SourceEntry> Entries;
            public Task<IReadOnlyList<SourceEntry>> GetAsync(MetaDetail meta, VideoInfo video, SourceOptions options, CancellationToken token) => Task.FromResult(Entries);
        }

        private static AddonStreamItem Stream(string title, string hash) => new AddonStreamItem
        {
            AddonId = "torrentio", AddonName = "Torrentio", Name = "Torrentio\n1080p", Title = title, InfoHash = hash, FileIdx = 0, Filename = title.Split('\n')[0]
        };

        private static (UiHarness H, SourcePickerViewModel Picker) Picker(params AddonStreamItem[] streams)
        {
            var h = new UiHarness();
            var meta = UiHarness.Movie;
            h.Shell.Services.SourceCatalog = new ListCatalog { Entries = AddonSourceCatalog.FromStreams(streams, meta, null, new SourceOptions(), DeviceCaps.Ru7100) };
            h.Shell.Start(new HomeViewModel());
            var picker = new SourcePickerViewModel(meta, null, 0, PlaybackMode.Single, false);
            h.Shell.Push(picker);
            return (h, picker);
        }

        [Fact]
        public void ToolbarFocusNeverGoesToTheHiddenUnplayableToggle()
        {
            var (h, picker) = Picker(Stream("Sintel.2010.1080p.BluRay.x264.AAC.mkv\n\U0001F464 300 \U0001F4BE 1.9 GB", "1111111111111111111111111111111111111111"));
            Assert.Equal(0, picker.HiddenCount);
            h.Press(RemoteKey.Up);
            for (var i = 0; i < picker.Qualities.Count + 2; i++)
                h.Press(RemoteKey.Right);
            Assert.Equal(picker.Qualities.Count - 1, picker.ToolbarIndex);
            var focused = UiLayout.Build(h.Shell).Nodes.Where(n => n.Key.StartsWith("sources:q:", StringComparison.Ordinal) && n.Key.EndsWith(":bg", StringComparison.Ordinal) && n.Fill == UiTheme.FocusFill);
            Assert.Single(focused);
            h.Press(RemoteKey.Select);
            Assert.False(picker.ShowHidden);
        }

        [Fact]
        public void UnfocusedUnplayableRowKeepsItsReasonOffTheBadges()
        {
            var (h, picker) = Picker(
                Stream("Sintel.2010.1080p.BluRay.x264.AAC.mkv\n\U0001F464 300 \U0001F4BE 1.9 GB", "1111111111111111111111111111111111111111"),
                Stream("Sintel.2010.1080p.CAM.x264.mkv\n\U0001F464 30 \U0001F4BE 1.2 GB", "2222222222222222222222222222222222222222"));
            h.Press(RemoteKey.Up, RemoteKey.Right, RemoteKey.Right, RemoteKey.Select);   // show unplayable
            Assert.Equal(2, picker.Entries.Count);
            h.Press(RemoteKey.Down);   // focus the playable row; the unplayable one stays unfocused
            var frame = UiLayout.Build(h.Shell);
            var reject = frame.Nodes.Single(n => n.Key.EndsWith(":reject", StringComparison.Ordinal));
            Assert.StartsWith("Can't play on this TV", reject.Text);
            var prefix = reject.Key.Substring(0, reject.Key.Length - ":reject".Length);
            var others = frame.Nodes.Where(n => n.Key.StartsWith(prefix + ":", StringComparison.Ordinal) && n != reject && !n.Key.EndsWith(":bg", StringComparison.Ordinal) || n.Key == prefix + ":q:bg" || n.Key.StartsWith(prefix + ":chip:", StringComparison.Ordinal)).ToList();
            Assert.NotEmpty(others);
            foreach (var n in others.Where(n => n.Key != prefix + ":bg"))
                Assert.False(Overlaps(reject, n), reject.Key + " overlaps " + n.Key);
        }

        private static bool Overlaps(UiNode a, UiNode b) => a.X < b.X + b.W && b.X < a.X + a.W && a.Y < b.Y + b.H && b.Y < a.Y + a.H;

        // ---- #12 Home says it is loading until its first rows arrive ----

        private sealed class GatedLibrary : ILibrary
        {
            public readonly TaskCompletionSource<IReadOnlyList<LibraryEntry>> Gate = new TaskCompletionSource<IReadOnlyList<LibraryEntry>>();
            public Task<IReadOnlyList<LibraryEntry>> GetAllAsync(CancellationToken token) => Gate.Task;
            public Task<LibraryEntry> GetAsync(string id, CancellationToken token) => Task.FromResult<LibraryEntry>(null);
            public Task AddAsync(MetaDetail meta, CancellationToken token) => Task.CompletedTask;
            public Task RemoveAsync(string id, CancellationToken token) => Task.CompletedTask;
            public Task SetNotificationsAsync(string id, bool enabled, CancellationToken token) => Task.CompletedTask;
            public Task MarkWatchedAsync(MetaDetail meta, string videoId, bool watched, CancellationToken token) => Task.CompletedTask;
            public bool IsWatched(LibraryEntry entry, MetaDetail meta, string videoId) => false;
            public VideoInfo NextVideo(LibraryEntry entry, MetaDetail meta) => null;
        }

        [Fact]
        public void HomeShowsLoadingUntilRowsArriveAndNotWhenEmpty()
        {
            var h = new UiHarness();
            var library = new GatedLibrary();
            h.Shell.Services.Library = library;
            h.Shell.Services.CatalogRows = null;   // the library is Home's only source here
            var home = new HomeViewModel();
            h.Shell.Start(home);
            Assert.True(home.PendingLoads > 0);
            Assert.DoesNotContain(home.Rows, r => !r.IsMenu);
            Assert.Contains(UiLayout.Build(h.Shell).Nodes, n => n.Key == "home:loading");
            library.Gate.SetResult(Array.Empty<LibraryEntry>());
            h.Wait(200);
            Assert.Equal(0, home.PendingLoads);
            Assert.DoesNotContain(UiLayout.Build(h.Shell).Nodes, n => n.Key == "home:loading");   // nothing to show is not "loading"
        }

        // ---- #15 Home's row list is built once per change ----

        [Fact]
        public void HomeRowsAreCachedUntilARowChanges()
        {
            var h = LayoutGridTests.FullHome();
            var home = new HomeViewModel();
            h.Shell.Start(home);
            var rows = home.Rows;
            Assert.Same(rows, home.Rows);
            var tile = home.FocusedTile;
            Assert.Same(rows, home.Rows);
            Assert.NotNull(tile);
            var before = rows.Count;
            h.Library.Entries["tt5753856"] = new LibraryEntry { Id = "tt5753856", Name = "Dark", Type = MediaType.Series, Modified = DateTimeOffset.UtcNow };
            home.Reload();
            Assert.NotSame(rows, home.Rows);
            Assert.Contains(home.Rows.First(r => r.Key == "library").Items, t => t.Id == "tt5753856");
            Assert.True(home.Rows.Count >= before);
        }

        // ---- #6 z-order merge when many nodes leave at once ----

        private static UiFrame Frame(IEnumerable<string> keys)
        {
            var f = new UiFrame { ScreenKey = "s" };
            foreach (var k in keys)
            {
                var n = f.Box(k, 0, 0, 10, 10, "#FFFFFF");
                n.ExitMs = 200;
                n.Enter = UiEnter.None;   // fully shown at once, so a leaving node has something to fade
            }
            return f;
        }

        private static List<string> Keys(UiFrame f) => f.Nodes.Select(n => n.Key).ToList();

        [Fact]
        public void LeavingNodesKeepTheirPlaceInTheStackingOrder()
        {
            var a = new UiAnimator();
            a.Step(Frame(new[] { "a", "b", "c", "d", "e", "f" }), 0);
            // b, c, d sit just before e (the next survivor), after x which is new; f trails at the end.
            Assert.Equal(new[] { "a", "x", "b", "c", "d", "e", "f" }, Keys(a.Step(Frame(new[] { "a", "x", "e" }), 10)));
            Assert.Equal(new[] { "a", "x", "b", "c", "d", "e", "f" }, Keys(a.Step(Frame(new[] { "a", "x", "e" }), 20)));
            // A second change while they fade: the survivors reorder and the fading ones follow the next survivor.
            Assert.Equal(new[] { "x", "b", "c", "d", "e", "y", "a", "f" }, Keys(a.Step(Frame(new[] { "e", "y", "a" }), 30)));
            // Each leaving node goes just before the next survivor that followed it.
            var z = new UiAnimator();
            z.Step(Frame(new[] { "p", "q1", "r", "q2", "q3", "s", "q4" }), 0);
            Assert.Equal(new[] { "q2", "q3", "s", "q1", "r", "p", "q4" }, Keys(z.Step(Frame(new[] { "s", "r", "p" }), 10)));
        }

        [Fact]
        public void ManyLeavingNodesRetargetInLinearTime()
        {
            var a = new UiAnimator();
            var keys = Enumerable.Range(0, 2500).Select(i => "row:" + i.ToString("D5") + ":bg").ToList();
            a.Step(Frame(keys), 0);
            var clock = Stopwatch.StartNew();
            var after = a.Step(Frame(new[] { "only" }), 10);
            clock.Stop();
            Assert.Equal(new[] { "only" }.Concat(keys), Keys(after));
            Assert.True(clock.ElapsedMilliseconds < 400, "retarget took " + clock.ElapsedMilliseconds + " ms");
        }

        // ---- #4 the launch intro waits for its glow too ----

        [Fact]
        public void IntroAssetsIncludeTheGlow()
        {
            var dir = Path.Combine(Path.GetTempPath(), "ru7100-intro-" + Guid.NewGuid().ToString("N"));
            try
            {
                var assets = new UiAssets(dir);
                foreach (var name in UiGlyphs.Names.Where(UiGlyphs.IsLogo))
                    assets.Glyph(name);
                Assert.False(assets.IntroAssetsReady);
                assets.Shadow(0, LaunchIntro.GlowSpread);
                Assert.True(assets.IntroAssetsReady);
                Assert.True(new UiAssets(dir).IntroAssetsReady);   // from the files on disk
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        // ---- #5 rounded shapes never render a new image after the launch prewarm ----

        [Fact]
        public void PrewarmCoversEveryCornerRadiusTheScreensUseWhileAnimating()
        {
            var dir = Path.Combine(Path.GetTempPath(), "ru7100-radii-" + Guid.NewGuid().ToString("N"));
            try
            {
                var assets = new UiAssets(dir);
                assets.Prewarm();
                var warmed = new HashSet<string>(Directory.GetFiles(dir, "round-*.png").Select(Path.GetFileName));
                var used = new HashSet<string>();
                var animator = new UiAnimator();
                long now = 0;
                void Settle(UiHarness h)
                {
                    var target = UiLayout.Build(h.Shell);
                    for (var t = 0; t <= 400; t += 16)
                    {
                        foreach (var n in UiFrameLowering.Lower(animator.Step(target, now), assets).Nodes)
                            if (n.ImageUrl != null && n.ImageUrl.Contains("/round-"))
                                used.Add(Path.GetFileName(n.ImageUrl));
                        now += 16;
                    }
                }

                var home = LayoutGridTests.FullHome();
                home.Shell.Start(new HomeViewModel());
                Settle(home);
                home.Press(RemoteKey.Up); Settle(home);
                home.Shell.ShowDialog(new ConfirmDialog("Remove from library?", "It stays in your watch history.", new DialogButton("Remove", null), new DialogButton("Cancel", null)));
                Settle(home);
                home.Shell.ShowDialog(new ConfirmDialog("Pick one", null, new DialogButton("A rather long first option label", null), new DialogButton("A rather long second option label", null), new DialogButton("Cancel", null)));
                Settle(home);
                home.Shell.ShowToast("Added to my library");
                Settle(home);

                var player = new UiHarness();
                var vm = player.StartEpisode();
                Settle(player);
                player.Press(RemoteKey.Select); Settle(player);
                player.FocusRow(vm, OverlayRow.Transport); Settle(player);
                player.Shell.HandleKey(RemoteKey.Right); Settle(player);   // seeking: the playhead grows, the time bubble shows

                var details = new UiHarness();
                details.Shell.Start(new HomeViewModel());
                details.Shell.Push(new DetailsViewModel(MediaType.Series, "tt0903747"));
                Settle(details);
                details.Press(RemoteKey.Down); Settle(details);

                var missing = used.Where(f => !warmed.Contains(f)).OrderBy(f => f).ToList();
                Assert.True(missing.Count == 0, "rendered on the UI thread: " + string.Join(", ", missing));
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        // ---- #9 TV poster cache and asset folder in one place for both TV hosts ----

        [Fact]
        public void TvPosterCacheRefusesWebPAndAssetsFolderCarriesTheGeneratorVersion()
        {
            var dir = Path.Combine(Path.GetTempPath(), "ru7100-tvcache-" + Guid.NewGuid().ToString("N"));
            try
            {
                var cache = PosterCache.ForTv(Path.Combine(dir, "posters"));
                Assert.False(cache.AcceptsWebP);
                Assert.Equal(Path.Combine(dir, "ui-assets-v" + UiAssets.Version), UiAssets.DirectoryIn(dir));
            }
            finally
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
        }
    }
}
