using System.Linq;
using Ru7100.Core;
using Ru7100.Core.Ui;
using Ru7100.TvUi;
using Xunit;

namespace Ru7100.Tests.Ui
{
    /// Artwork is requested at the size it is drawn: the TV decodes every picture on its main loop.
    public class ArtworkSizeTests
    {
        private const string Still = "https://episodes.metahub.space/tt0903747/1/2/w780.jpg";

        [Fact]
        public void ContinueReorderReplacesTheNativePictureButAnEpisodeChangeKeepsTheLogo()
        {
            var h = HomeRowsTests.Harness();
            var home = new HomeViewModel();
            h.Shell.Start(home);
            string Url(string layer) => UiLayout.Build(h.Shell).Nodes.Single(n => n.Key == "row:continue:0:" + layer).ImageUrl;
            var art = Url("art");
            var logo = Url("logo");
            var other = new LibraryEntry
            {
                Id = "tt5753856", Name = "Dark", Type = MediaType.Series, Modified = h.Clock.UtcNow.AddMinutes(1),
                State = new LibraryState { VideoId = "tt5753856:1:1", TimeOffsetMs = 10000, DurationMs = 2800000 }
            };
            h.Library.Entries[other.Id] = other;
            home.OnResumed();
            Assert.True(NuiPicture.Replace(art, Url("art")));
            Assert.True(NuiPicture.Replace(logo, Url("logo")));
            Assert.Equal(art, UiLayout.Build(h.Shell).Nodes.Single(n => n.Key == "row:continue:1:art").ImageUrl);
            var secondArt = Url("art");
            var secondLogo = Url("logo");
            other.State.VideoId = "tt5753856:1:2";
            home.OnResumed();
            Assert.True(NuiPicture.Replace(secondArt, Url("art")));
            Assert.False(NuiPicture.Replace(secondLogo, Url("logo")));
            Assert.False(NuiPicture.Replace(Url("art"), Url("art")));
        }

        [Fact]
        public void StillsAreRequestedAtTheSmallestWidthThatCoversTheirSlot()
        {
            Assert.Equal("https://episodes.metahub.space/tt0903747/1/2/w185.jpg", UiFormat.ArtAtWidth(Still, 128));
            Assert.Equal("https://episodes.metahub.space/tt0903747/1/2/w300.jpg", UiFormat.ArtAtWidth(Still, 224));
            Assert.Equal("https://episodes.metahub.space/tt0903747/1/2/w500.jpg", UiFormat.ArtAtWidth(Still, 488));
            Assert.Equal(Still, UiFormat.ArtAtWidth(Still, 600));                       // the next-episode card keeps 780
            Assert.Equal("https://image.tmdb.org/t/p/w342/abc.jpg", UiFormat.ArtAtWidth("https://image.tmdb.org/t/p/w780/abc.jpg", 305));
            // Never upsized, and anything else is left alone.
            Assert.Equal("https://image.tmdb.org/t/p/w185/abc.jpg", UiFormat.ArtAtWidth("https://image.tmdb.org/t/p/w185/abc.jpg", 488));
            Assert.Equal("https://image.tmdb.org/t/p/original/abc.jpg", UiFormat.ArtAtWidth("https://image.tmdb.org/t/p/original/abc.jpg", 128));
            Assert.Equal("https://example.org/w780.jpg", UiFormat.ArtAtWidth("https://example.org/w780.jpg", 128));
            Assert.Equal("https://episodes.metahub.space/tt1/1/2/img", UiFormat.ArtAtWidth("https://episodes.metahub.space/tt1/1/2/img", 128));
            Assert.Null(UiFormat.ArtAtWidth(null, 128));
            Assert.Equal("https://image.tmdb.org/t/p/w342/p.jpg", UiFormat.CardPoster("https://image.tmdb.org/t/p/w500/p.jpg"));
        }

        [Fact]
        public void HomeCardsAndTheirPrefetchUseCardSizedStillsAndAPoppedCardSharpensThem()
        {
            var h = HomeRowsTests.Harness();
            var vm = new HomeViewModel();
            h.Shell.Start(vm);
            h.Wait(600);
            var cont = vm.Rows.First(r => r.Key == "continue");
            Assert.Equal("https://episodes.metahub.space/tt0903747/1/2/w780.jpg", cont.Items[0].Image);   // the data keeps the full-size still
            Assert.EndsWith("/w500.jpg", UiLayout.HomeCardArt(cont.Style, cont.Items[0]));
            var frame = UiLayout.Build(h.Shell);
            var art = frame.Nodes.First(n => n.Key == "row:continue:0:art");
            Assert.Equal(UiLayout.HomeCardArt(cont.Style, cont.Items[0]), art.ImageUrl);

            // Rest on the card until it pops: the grown card keeps the same file (no reload) and the full-size still
            // fades in over it.
            while (vm.FocusedRow?.Key != "continue")
                h.Press(RemoteKey.Down);
            h.Shell.Services.LastInteractionMs = h.Shell.NowMs;
            h.Wait(2500);
            Assert.NotNull(vm.PoppedTile);
            frame = UiLayout.Build(h.Shell);
            Assert.Equal(art.ImageUrl, frame.Nodes.First(n => n.Key == "row:continue:0:art").ImageUrl);
            Assert.EndsWith("/w780.jpg", frame.Nodes.First(n => n.Key == "row:continue:0:card-art").ImageUrl);
        }

        [Fact]
        public void LetterboxBarsOverlapVideoEdgesSoNoTransparentSeamShowsThrough()
        {
            // 1920x800 (2.40:1) on 1920x1080 leaves 140 px top and bottom; bars extend 1 px into the picture
            // so rounding and 1080p->4K alpha upscaling never expose a bright line of the TV launcher.
            Assert.True(NuiPicture.Letterbox(1920, 800, 1920, 1080,
                out var ax, out var ay, out var aw, out var ah,
                out var bx, out var by, out var bw, out var bh));
            Assert.Equal((0, 0, 1920, 141), (ax, ay, aw, ah));
            Assert.Equal((0, 939, 1920, 141), (bx, by, bw, bh));

            // Odd scaled heights (3840x1606 -> 803 px, margin 138.5) round up before adding the 1 px seal.
            Assert.True(NuiPicture.Letterbox(3840, 1606, 1920, 1080,
                out ax, out ay, out aw, out ah,
                out bx, out by, out bw, out bh));
            Assert.Equal((0, 0, 1920, 140), (ax, ay, aw, ah));
            Assert.Equal((0, 940, 1920, 140), (bx, by, bw, bh));

            // Small crops (e.g. 1920x1076 -> 2 px margins) still get bars instead of exposing thin seams.
            Assert.True(NuiPicture.Letterbox(1920, 1076, 1920, 1080,
                out ax, out ay, out aw, out ah,
                out bx, out by, out bw, out bh));
            Assert.Equal((0, 0, 1920, 3), (ax, ay, aw, ah));
            Assert.Equal((0, 1077, 1920, 3), (bx, by, bw, bh));

            // 4:3 pillarbox (1440x1080 -> 240 px sides) seals left and right edges too.
            Assert.True(NuiPicture.Letterbox(1440, 1080, 1920, 1080,
                out ax, out ay, out aw, out ah,
                out bx, out by, out bw, out bh));
            Assert.Equal((0, 0, 241, 1080), (ax, ay, aw, ah));
            Assert.Equal((1679, 0, 241, 1080), (bx, by, bw, bh));

            // 16:9 fills the screen edge-to-edge without bars.
            Assert.False(NuiPicture.Letterbox(1920, 1080, 1920, 1080,
                out _, out _, out _, out _, out _, out _, out _, out _));
            Assert.False(NuiPicture.Letterbox(3840, 2160, 1920, 1080,
                out _, out _, out _, out _, out _, out _, out _, out _));
            Assert.False(NuiPicture.Letterbox(854, 480, 1920, 1080,
                out _, out _, out _, out _, out _, out _, out _, out _));
        }
    }
}
