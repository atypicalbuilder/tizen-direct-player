using System;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Ru7100.Core;
using Ru7100.Core.Api;
using Ru7100.Core.Playback;
using Ru7100.Core.Ui;
using Xunit;

namespace Ru7100.Tests.Ui.Direction
{
    /// Right-to-left placement and start-up details: where the logo lands, when the intro starts, held keys on the
    /// language row, translated labels and stage names. Runs alone with the other UI language tests.
    [Collection(DirectionCollection.Name)]
    public sealed class RtlReviewTests
    {
        private static UiNode Node(UiFrame f, string key) => f.Nodes.First(n => n.Key == key);

        private static UiFrame IntroFrameAt(int ms, bool rtl)
        {
            var h = LayoutGridTests.FullHome();
            h.Shell.Start(new HomeViewModel().WithLaunchIntro());
            h.Wait(ms);
            if (!rtl)
                return UiLayout.Build(h.Shell);
            using (new PseudoRtlScope(keyboard: false))
                return UiLayout.Build(h.Shell);
        }

        [Theory]
        [InlineData(200)]    // the front chevron alone
        [InlineData(500)]    // beat one: the back chevron out
        [InlineData(2000)]   // the whole lockup
        public void TheIntroLogoStaysCentredInARightToLeftUi(int ms)
        {
            var ltr = IntroFrameAt(ms, rtl: false);
            var rtl = IntroFrameAt(ms, rtl: true);
            Assert.True(rtl.Rtl);
            // The lockup is symmetric about the centre, so mirroring it as a block leaves every part where it was.
            foreach (var key in new[] { UiWordmark.BackKey, UiWordmark.FrontKey }.Concat(Enumerable.Range(0, UiWordmark.LetterCount).Select(UiWordmark.LetterKey)))
                Assert.Equal(Node(ltr, key).X, Node(rtl, key).X);
        }

        [Fact]
        public void TheMenuLogoEndsAtTheMirroredSafeEdge()
        {
            var h = LayoutGridTests.FullHome();
            h.Shell.Start(new HomeViewModel());
            h.Wait(300);
            var ltr = UiLayout.Build(h.Shell);
            UiFrame rtl;
            using (new PseudoRtlScope(keyboard: false))
                rtl = UiLayout.Build(h.Shell);
            var width = (int)Math.Round(UiWordmark.Width(1));
            var shift = Node(rtl, UiWordmark.BackKey).X - Node(ltr, UiWordmark.BackKey).X;
            // Block [MenuX, MenuX + width] -> [W - MenuX - width, W - MenuX]: the end of the "t" sits at the safe edge.
            Assert.Equal(UiFrame.Width - 2 * UiWordmark.MenuX - width, shift);
            for (var i = 0; i < UiWordmark.LetterCount; i++)
                Assert.Equal(shift, Node(rtl, UiWordmark.LetterKey(i)).X - Node(ltr, UiWordmark.LetterKey(i)).X);
        }

        [Fact]
        public void TheIntroWaitsBrieflyForTheSavedLanguage()
        {
            using (new PseudoRtlScope(use: false, keyboard: false))
            {
                var h = LayoutGridTests.FullHome();
                var reads = new TaskCompletionSource<bool>();
                var home = new HomeViewModel().WithLaunchIntro(null, reads.Task);
                h.Shell.Start(home);
                h.Wait(300);
                Assert.False(home.Intro.Started);              // the saved language is not known yet
                UiLanguages.ApplySaved("xr");                  // settings read it on a worker
                h.Wait(100);
                Assert.True(home.Intro.Started);
                Assert.True(UiLayout.Build(h.Shell).Rtl);      // the intro plays in its final direction from its first beat
                reads.SetResult(true);
            }
        }

        [Fact]
        public void TheIntroStartsAnywayWhenTheLanguageReadIsSlow()
        {
            using (new PseudoRtlScope(use: false, keyboard: false))
            {
                var h = LayoutGridTests.FullHome();
                var reads = new TaskCompletionSource<bool>();
                var home = new HomeViewModel().WithLaunchIntro(null, reads.Task);
                h.Shell.Start(home);
                h.Wait((int)LaunchIntro.LanguageWaitMs - 200);
                Assert.False(home.Intro.Started);
                h.Wait(400);
                Assert.True(home.Intro.Started);
                reads.SetResult(true);
            }
        }

        [Fact]
        public void SettingsMarkTheStartUpLanguageSettled()
        {
            using (new PseudoRtlScope(use: false, keyboard: false))
            {
                Assert.False(UiLanguages.StartupSettled);
                new PlayerSettings(new MemoryStore()).LoadAsync(default).Wait();   // nothing saved
                Assert.True(UiLanguages.StartupSettled);
                Assert.NotEqual("xr", Tr.Code);
            }
        }

        [Fact]
        public void HoldingAKeyOnTheLanguageRowChangesItOnce()
        {
            using (new PseudoRtlScope(use: false, keyboard: false))
            {
                var h = new UiHarness();
                h.Shell.Push(new HomeViewModel());
                h.Wait(300);
                h.Shell.Push(new SettingsViewModel());
                var version = Tr.Version;
                h.Hold(RemoteKey.Right, 6);
                h.Shell.Tick();
                Assert.Equal("xr", Tr.Code);
                Assert.Equal(version + 1, Tr.Version);         // changed (and rebuilt) once, not on every repeat
                var settings = Assert.IsType<SettingsViewModel>(h.Shell.Current);
                Assert.Equal(SettingsRow.Language, settings.Focused);
            }
        }

        [Fact]
        public void TheOverlayNamesTheSubtitleInTheUiLanguage()
        {
            var option = new SubtitleOption { Id = "s", Language = "spa", Label = "Spanish · Forced" };
            Assert.Equal("Spanish · Forced", UiFormat.SubtitleLabel(option));
            using (new PseudoRtlScope(keyboard: false))
                Assert.Equal(UiFormat.LanguageName("spa") + " · Forced", UiFormat.SubtitleLabel(option));
        }

        [Fact]
        public void TheStartCardKnowsAStageLineByItsStageNotItsText()
        {
            var status = new PlaybackStatus { Phase = "starting", Step = "sources" };
            Ru7100.Core.App.SessionPlayerControls.StatusText(status, true, out var stage);
            Assert.Equal(StartStage.FindingSources, stage);
            Ru7100.Core.App.SessionPlayerControls.StatusText(new PlaybackStatus { Phase = "starting", Step = "connecting", StepSources = 7 }, true, out stage);
            Assert.Equal(StartStage.None, stage);

            // A line in any wording (here neither English nor the pack's) is hidden when the producer says it only names
            // the stage, and shown when it does not.
            using (new PseudoRtlScope(keyboard: false))
            {
                Assert.False(StatusShown(StartStage.FindingSources));
                Assert.True(StatusShown(StartStage.None));
            }
        }

        private static bool StatusShown(StartStage stage)
        {
            var h = new UiHarness();
            h.StartEpisode();
            var s = h.Player.Snapshot;
            s.State = PlayerState.Preparing;
            s.PositionMs = 0;
            s.StartStep = 1;
            s.StatusText = "zzz stage line";
            s.StatusStage = stage;
            h.Wait(100);
            var f = UiLayout.Build(h.Shell);
            Assert.Contains(f.Nodes, n => n.Key == "player:loading:step:0");
            return f.Nodes.Any(n => n.Key == "player:status" && n.Text != null && n.Text.Contains("zzz stage line"));
        }

        [Fact]
        public void TheIntroHandsTheLogoToTheMirroredMenuSpot()
        {
            var h = LayoutGridTests.FullHome();
            h.Shell.Start(new HomeViewModel());
            h.Wait(300);
            UiFrame menu;
            using (new PseudoRtlScope(keyboard: false))
                menu = UiLayout.Build(h.Shell);
            var handoff = IntroFrameAt(2800, rtl: true);   // handing over: the parts' targets are the menu logo's
            Assert.True(handoff.Nodes.Any(n => n.Key == "intro:cover"));
            foreach (var key in new[] { UiWordmark.BackKey, UiWordmark.FrontKey }.Concat(Enumerable.Range(0, UiWordmark.LetterCount).Select(UiWordmark.LetterKey)))
                Assert.Equal(Node(menu, key).X, Node(handoff, key).X);
        }
    }

    /// Validation of the translation fields agents may send with recommendation rows.
    public sealed class RecommendationTranslationFieldTests
    {
        private static JArray Rows(JObject row) => new JArray(row);

        private static JObject Row(Action<JObject> change)
        {
            var row = JObject.Parse("{\"id\":\"r\",\"title\":\"T\",\"items\":[{\"id\":\"tt0903747\",\"type\":\"series\",\"name\":\"N\"}]}");
            change(row);
            return row;
        }

        [Fact]
        public void TranslationArgumentsMustBeShortStrings()
        {
            Assert.Single(RecommendationValidator.ParseRows(Rows(Row(r => { r["titleKey"] = "rows.x"; r["titleArgs"] = new JArray("a", "b"); }))));
            var bad = new Action<JObject>[]
            {
                r => r["titleArgs"] = new JArray(new JObject()),
                r => r["titleArgs"] = new JArray { new JArray() },
                r => r["titleArgs"] = new JArray(Enumerable.Range(0, RecommendationLimits.MaxArgs + 1).Select(i => "a")),
                r => r["titleArgs"] = new JArray(new string('a', RecommendationLimits.MaxArg + 1)),
                r => r["titleKey"] = new string('k', RecommendationLimits.MaxKey + 1),
                r => ((JObject)r["items"][0])["reasonArgs"] = new JArray(1),
                r => ((JObject)r["items"][0])["reasonKey"] = new string('k', RecommendationLimits.MaxKey + 1),
            };
            foreach (var change in bad)
            {
                var error = Assert.Throws<ApiException>(() => RecommendationValidator.ParseRows(Rows(Row(change))));
                Assert.Equal(400, error.StatusCode);
            }
        }
    }

    /// Cutting text that holds direction controls.
    public sealed class BidiCutTests
    {
        [Fact]
        public void ATailReopensWhatItsCutPartOpened()
        {
            var text = "ab " + UiBidi.Lre + "cdefgh" + UiBidi.Pdf + " ij";
            var tail = UiBidi.TailVisible(text, 5);
            Assert.Equal(UiBidi.Lre + "gh" + UiBidi.Pdf + " ij", tail);
            Assert.Same("plain", UiBidi.TailVisible("plain", 9));
            Assert.Equal("ain", UiBidi.TailVisible("plain", 3));
        }

        [Fact]
        public void AWordBoundaryCutClosesItsEmbeddings()
        {
            var text = UiBidi.Rlm + "word " + UiBidi.Lre + string.Join(" ", Enumerable.Repeat("value", 40)) + UiBidi.Pdf;
            var cut = UiFormat.ClampLines(text, 300, 30, 1);
            Assert.EndsWith(UiBidi.Pdf + "…", cut);
            Assert.Equal(cut.Count(c => c == UiBidi.Lre), cut.Count(c => c == UiBidi.Pdf));
            Assert.Same("short", UiBidi.CloseOpen("short"));
        }
    }
}
