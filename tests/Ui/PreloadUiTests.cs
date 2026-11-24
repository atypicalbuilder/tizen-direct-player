using System.Linq;
using Ru7100.Core;
using Ru7100.Core.Ui;
using Xunit;

namespace Ru7100.Tests.Ui
{
    /// What the screens ask the player to prepare: the title the viewer rests on and would play, and nothing while
    /// they move.
    public class PreloadUiTests
    {
        private static (UiHarness H, HomeViewModel Home) OnHome(bool interacted)
        {
            var h = LayoutGridTests.FullHome();
            var home = new HomeViewModel();
            h.Shell.Start(home);
            if (interacted)
            {
                h.Shell.Services.LastInteractionMs = 0;
                h.Shell.Services.PreviewInteractionWindowMs = long.MaxValue / 4;
            }
            h.Player.Preloads.Clear();
            return (h, home);
        }

        private static string[] Asked(UiHarness h) => h.Player.Preloads.Where(p => p != "cancel").ToArray();

        [Fact]
        public void TheFirstContinueWatchingCardIsPreloadedOnceAfterLaunch()
        {
            var (h, home) = OnHome(interacted: false);
            h.Wait(h.Shell.Services.CardPopDelayMs - 300);
            Assert.Empty(Asked(h));
            h.Wait(600);
            Assert.Equal(TileAction.Resume, home.FocusedTile.Action);
            Assert.Single(Asked(h));
            h.Wait(20_000);
            Assert.Single(Asked(h));
        }

        [Fact]
        public void MovingOnGivesItUpAndOnlyARestedCardIsPreloaded()
        {
            var (h, home) = OnHome(interacted: true);
            h.Wait(h.Shell.Services.CardPopDelayMs + 200);
            var first = Assert.Single(Asked(h));
            h.Press(RemoteKey.Right);
            h.Wait(100);
            Assert.Equal("cancel", h.Player.Preloads.Last());
            Assert.Single(Asked(h));
            h.Wait(h.Shell.Services.CardPopDelayMs + 200);
            Assert.Equal(2, Asked(h).Length);
            Assert.NotEqual(first, Asked(h)[1]);
        }

        [Fact]
        public void CardsThatOpenTheTitlePageAreNotPreloaded()
        {
            var (h, home) = OnHome(interacted: true);
            for (var i = 0; i < 8 && home.FocusedTile?.Action == TileAction.Resume; i++)
                h.Press(RemoteKey.Down);
            Assert.NotEqual(TileAction.Resume, home.FocusedTile.Action);
            h.Player.Preloads.Clear();
            h.Wait(5000);
            Assert.Empty(Asked(h));
        }

        private static (UiHarness H, DetailsViewModel Page) OnTitlePage(bool interacted = true)
        {
            var h = new UiHarness();
            h.Library.Entries["tt0903747"] = new LibraryEntry
            {
                Id = "tt0903747", Name = "Breaking Bad", Type = MediaType.Series,
                State = new LibraryState { VideoId = "tt0903747:1:2", TimeOffsetMs = 600_000, DurationMs = 2_820_000 }
            };
            h.Shell.Start(new HomeViewModel());
            if (interacted)
            {
                h.Shell.Services.LastInteractionMs = 0;
                h.Shell.Services.PreviewInteractionWindowMs = long.MaxValue / 4;
            }
            var page = new DetailsViewModel(MediaType.Series, "tt0903747");
            h.Shell.Push(page);
            h.Player.Preloads.Clear();
            return (h, page);
        }

        [Fact]
        public void TheTitlePagePreloadsWhatItsPrimaryButtonPlays()
        {
            var (h, page) = OnTitlePage();
            h.Wait(DetailsViewModel.PreloadDelayMs - 300);
            Assert.Empty(Asked(h));
            h.Wait(600);
            Assert.Equal(new[] { page.PrimaryVideo.Id }, Asked(h));
            Assert.Equal("tt0903747:1:2", page.PrimaryVideo.Id);
            h.Wait(20_000);
            Assert.Single(Asked(h));
        }

        [Fact]
        public void AKeyRestartsTheWaitAndAPageNobodyTouchesPreloadsNothing()
        {
            var (h, _) = OnTitlePage();
            h.Wait(700);
            h.Press(RemoteKey.Right);   // a tap takes half a second
            h.Wait(300);
            Assert.Empty(Asked(h));
            h.Wait(600);
            Assert.Single(Asked(h));

            var (idle, _) = OnTitlePage(interacted: false);
            idle.Wait(10_000);
            Assert.Empty(Asked(idle));
        }

        [Fact]
        public void LeavingThePageGivesItUpAndPlayingDoesNot()
        {
            var (h, _) = OnTitlePage();
            h.Wait(1500);
            Assert.Single(Asked(h));
            h.Press(RemoteKey.PlayPause);
            Assert.DoesNotContain("cancel", h.Player.Preloads);

            var (left, _) = OnTitlePage();
            left.Wait(1500);
            left.Press(RemoteKey.Back);
            Assert.Contains("cancel", left.Player.Preloads);
        }
    }
}
