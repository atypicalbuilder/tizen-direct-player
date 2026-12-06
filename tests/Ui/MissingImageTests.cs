using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Ru7100.Core.Ui;
using Xunit;

namespace Ru7100.Tests.Ui
{
    /// A picture the host says doesn't exist (a new episode's still) gives way to the next one, and a card names its
    /// title once. UiMissingImages is process-wide, so these tests run on their own.
    [Collection(MissingImageCollection.Name)]
    public class MissingImageTests
    {
        private const string Still = "https://episodes.metahub.space/tt0903747/1/2/w780.jpg";

        [Fact]
        public void SizesOfOnePictureCountAsOne()
        {
            try
            {
                UiMissingImages.Report("https://episodes.metahub.space/tt9000001/2/9/w500.jpg");
                Assert.True(UiMissingImages.IsMissing("https://episodes.metahub.space/tt9000001/2/9/w780.jpg"));
                Assert.False(UiMissingImages.IsMissing("https://episodes.metahub.space/tt9000001/2/8/w780.jpg"));
                UiMissingImages.Report("https://images.metahub.space/background/medium/tt9000001/img?format=jpg");
                Assert.True(UiMissingImages.IsMissing("https://images.metahub.space/background/small/tt9000001/img"));
                Assert.False(UiMissingImages.IsMissing("https://images.metahub.space/logo/medium/tt9000001/img"));
                Assert.Equal("b", UiMissingImages.FirstAvailable("https://episodes.metahub.space/tt9000001/2/9/w780.jpg", "b", "c"));
                Assert.Equal("c", UiMissingImages.FirstAvailable(null, "", "c"));
                Assert.Null(UiMissingImages.FirstAvailable(null, null));
            }
            finally { UiMissingImages.Clear(); }
        }

        [Fact]
        public void ANotFoundDownloadIsReportedAndANetworkErrorIsNot()
        {
            var dir = Path.Combine(Path.GetTempPath(), "ru7100-missing-test-" + Guid.NewGuid().ToString("N"));
            try
            {
                var cache = new PosterCache(dir, new StatusHandler(), webp: false);
                Assert.ThrowsAny<Exception>(() => cache.GetAsync("https://img.test/404/still.jpg", CancellationToken.None).GetAwaiter().GetResult());
                Assert.ThrowsAny<Exception>(() => cache.GetAsync("https://img.test/503/still.jpg", CancellationToken.None).GetAwaiter().GetResult());
                Assert.True(UiMissingImages.IsMissing("https://img.test/404/still.jpg"));
                Assert.False(UiMissingImages.IsMissing("https://img.test/503/still.jpg"));
            }
            finally
            {
                UiMissingImages.Clear();
                try { Directory.Delete(dir, true); } catch (IOException) { }
            }
        }

        [Fact]
        public void AContinueCardWithoutItsStillShowsTheShowsArtWithItsLogoAndNoTextOverIt()
        {
            try
            {
                var h = HomeRowsTests.Harness();
                var vm = new HomeViewModel();
                h.Shell.Start(vm);
                h.Wait(600);
                var cont = vm.Rows.First(r => r.Key == "continue");
                var tile = cont.Items[0];
                Assert.Equal(Still, tile.Image);
                var frame = UiLayout.Build(h.Shell);
                Assert.EndsWith("/w500.jpg", frame.Nodes.First(n => n.Key == "row:continue:0:art").ImageUrl);
                Assert.Contains(frame.Nodes, n => n.Key == "row:continue:0:logo");
                Assert.DoesNotContain(frame.Nodes, n => n.Key == "row:continue:0:alt");   // the logo names the title

                var before = h.Shell.Version;
                UiMissingImages.Report(UiLayout.HomeCardArt(cont.Style, tile));   // the w500 the TV fetched: 404
                h.Wait(200);
                Assert.True(h.Shell.Version > before);   // the shell repaints on its own
                frame = UiLayout.Build(h.Shell);
                Assert.Equal(UiFormat.CardArtFor("tt0903747"), frame.Nodes.First(n => n.Key == "row:continue:0:art").ImageUrl);
                Assert.Contains(frame.Nodes, n => n.Key == "row:continue:0:logo");
                Assert.DoesNotContain(frame.Nodes, n => n.Key == "row:continue:0:alt");

                // No logo either: the title in text, once.
                UiMissingImages.Report(tile.Logo);
                frame = UiLayout.Build(h.Shell);
                Assert.DoesNotContain(frame.Nodes, n => n.Key == "row:continue:0:logo");
                Assert.Contains(frame.Nodes, n => n.Key == "row:continue:0:alt");
            }
            finally { UiMissingImages.Clear(); }
        }

        private sealed class StatusHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var code = request.RequestUri.AbsolutePath.StartsWith("/404", StringComparison.Ordinal) ? HttpStatusCode.NotFound : HttpStatusCode.ServiceUnavailable;
                return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent("no") });
            }
        }
    }

    [CollectionDefinition(Name, DisableParallelization = true)]
    public sealed class MissingImageCollection
    {
        public const string Name = "Missing images (process-wide)";
    }
}
