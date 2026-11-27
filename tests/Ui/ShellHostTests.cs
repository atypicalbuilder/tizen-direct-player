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
    }
}
