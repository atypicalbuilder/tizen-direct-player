using Ru7100.Core.Ui;
using Xunit;

namespace Ru7100.Tests.Ui.Direction
{
    /// Values that arrive from catalogs in English (a runtime, a decade, a region code) reach a language pack's sentence
    /// in that language, and stay exactly as before in English.
    [Collection(DirectionCollection.Name)]
    public class LocalizedArgumentsTests
    {
        [Fact]
        public void EnglishKeepsTheCatalogText()
        {
            Assert.Equal("22 min", UiFormat.RuntimeText("22 min"));
            Assert.Equal("22min", UiFormat.RuntimeText("22min"));
            Assert.Equal("US", UiFormat.RegionName("US"));
            Assert.Equal("2010s", BrowseViewModel.OptionLabel(BrowseFilter.Year, "2010s"));
        }

        [Fact]
        public void APackNamesTheMinutesTheRegionAndTheDecade()
        {
            using (var scope = new PseudoRtlScope())
            {
                scope.Pack.Strings["unit.minutes"] = "{0} m-xr";
                scope.Pack.Strings["region.US"] = "us-xr";
                scope.Pack.Strings["browse.year.2010s"] = "decade-xr";
                Assert.Contains("22 m-xr", UiFormat.RuntimeText("22 min"));
                Assert.Contains("90 m-xr", UiFormat.RuntimeText("1h 30min"));
                Assert.Equal("n/a", UiFormat.RuntimeText("n/a"));        // no minutes to read: shown unchanged
                Assert.Contains("us-xr", UiFormat.RegionName("US"));
                Assert.Equal("GB", UiFormat.RegionName("GB"));          // not in the pack: the code
                Assert.Contains("decade-xr", BrowseViewModel.OptionLabel(BrowseFilter.Year, "2010s"));
            }
        }
    }
}
