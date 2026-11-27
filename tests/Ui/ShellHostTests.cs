using System.Collections.Generic;
using Ru7100.Core.Ui;
using Xunit;

namespace Ru7100.Tests.Ui
{
    /// What a host relies on from TvShell beyond key handling: releasing a shell and platform key repeats.
    public class ShellHostTests
    {
        [Fact]
        public void CloseAllEndsEveryScreenWithoutStartingANewRoot()
        {
            var h = new UiHarness();
            var home = new HomeViewModel();
            h.Shell.Start(home);
            h.Press(RemoteKey.Up, RemoteKey.Select);
            var search = Assert.IsType<SearchViewModel>(h.Shell.Current);
            h.Shell.ShowToast("hello");

            h.Shell.CloseAll();

            Assert.Empty(h.Shell.Stack);
            Assert.Null(h.Shell.Current);
            Assert.Null(h.Shell.Dialog);
            Assert.Null(h.Shell.Toast);
            // Their lifetimes ended: loads and subscriptions (Home's recommendations refresh) stop with them.
            Assert.False(home.IsAlive);
            Assert.False(search.IsAlive);
        }

        private sealed class RecordingScreen : Screen
        {
            public readonly List<KeyPress> Presses = new List<KeyPress>();
            public override ScreenKind Kind => ScreenKind.Home;
            public override bool HandleKey(KeyPress key) { Presses.Add(key); return true; }
        }

        [Fact]
        public void APlatformRepeatCountsEvenAfterALongFirstRepeatDelay()
        {
            var h = new UiHarness();
            var screen = new RecordingScreen();
            h.Shell.Start(screen);

            h.Shell.HandleKey(RemoteKey.Right, false);
            h.Clock.Advance(500);                          // Android's first auto-repeat, past the 400 ms window
            h.Shell.HandleKey(RemoteKey.Right, true);
            h.Clock.Advance(100);
            h.Shell.HandleKey(RemoteKey.Right, true);
            h.Clock.Advance(500);
            h.Shell.HandleKey(RemoteKey.Right, false);     // released and pressed again: fresh
            h.Shell.HandleKey(RemoteKey.Left, true);       // a different key is never a repeat of the last one
            h.Clock.Advance(100);
            h.Shell.HandleKey(RemoteKey.Left, false);      // quick taps still count by timing, as on the TV

            Assert.Equal(new[] { 0, 1, 2, 0, 0, 1 }, screen.Presses.ConvertAll(p => p.RepeatCount).ToArray());
        }
    }
}
