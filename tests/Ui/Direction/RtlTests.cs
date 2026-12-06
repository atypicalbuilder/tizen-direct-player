using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Ru7100.Core;
using Ru7100.Core.Playback;
using Ru7100.Core.Ui;
using Xunit;

namespace Ru7100.Tests.Ui.Direction
{
    /// Right-to-left UI with the test-only pseudo pack ("xr": English between RLM marks). Runs alone (the UI language
    /// is process-wide); every test restores English.
    [Collection(DirectionCollection.Name)]
    public sealed class RtlTests
    {
        // Screens whose keys walk a grid that keeps its own direction (the keyboard), so the mirrored walk differs.
        private static readonly HashSet<string> GridWalks = new HashSet<string> { "search", "search-typed", "search-results" };

        [Fact]
        public void EveryScreenIsTheMirrorOfItsLeftToRightFrame()
        {
            var ltr = LtrGoldenTests.Walk().ToList();
            List<LtrGoldenTests.Snapshot> rtl;
            using (new PseudoRtlScope(keyboard: false))
                rtl = LtrGoldenTests.Walk(mirrorArrows: true).ToList();
            Assert.Equal(ltr.Select(s => s.Name), rtl.Select(s => s.Name));
            var problems = new List<string>();
            for (var i = 0; i < ltr.Count; i++)
            {
                if (GridWalks.Contains(ltr[i].Name))
                    continue;
                CompareMirrored(ltr[i].Name, ltr[i].Frame, rtl[i].Frame, problems);
            }
            Assert.True(problems.Count == 0, string.Join("\n", problems.Take(40)));
        }

        private static void CompareMirrored(string name, UiFrame a, UiFrame b, List<string> problems)
        {
            if (a.Rtl || !b.Rtl)
                problems.Add(name + ": frame direction " + a.Rtl + "/" + b.Rtl);
            var keysA = a.Nodes.Select(n => n.Key).ToList();
            var keysB = b.Nodes.Select(n => n.Key).ToList();
            if (!keysA.SequenceEqual(keysB))
            {
                problems.Add(name + ": node keys differ: " + string.Join(",", keysA.Except(keysB).Take(5)) + " / " + string.Join(",", keysB.Except(keysA).Take(5)));
                return;
            }
            var groupShift = new Dictionary<string, int>();
            for (var i = 0; i < a.Nodes.Count; i++)
            {
                var l = a.Nodes[i];
                var r = b.Nodes[i];
                var where = name + " " + l.Key;
                if (l.Y != r.Y || l.W != r.W || l.H != r.H)
                    problems.Add(where + ": size or row changed " + l.Y + "," + l.W + "x" + l.H + " -> " + r.Y + "," + r.W + "x" + r.H);
                switch (l.Mirror)
                {
                    case UiMirror.None:
                        if (r.X != l.X) problems.Add(where + ": None moved");
                        break;
                    case UiMirror.Rigid:
                        var shift = r.X - l.X;
                        var group = l.MirrorGroup ?? l.Key;
                        if (groupShift.TryGetValue(group, out var seen) && seen != shift)
                            problems.Add(where + ": rigid group " + group + " did not move as one block");
                        groupShift[group] = shift;
                        if (r.Align != l.Align) problems.Add(where + ": rigid text changed alignment");
                        break;
                    default:
                        if (r.X != UiFrame.Width - l.X - l.W)
                            problems.Add(where + ": x " + l.X + " (w " + l.W + ") mirrored to " + r.X);
                        if (l.Kind == UiNodeKind.Text)
                        {
                            var expected = l.Align == UiAlign.Start ? UiAlign.End : l.Align == UiAlign.End ? UiAlign.Start : UiAlign.Center;
                            if (r.Align != expected) problems.Add(where + ": align " + l.Align + " -> " + r.Align);
                        }
                        if (l.Kind == UiNodeKind.Gradient && !l.Vertical && (r.Fill != l.Color || r.Color != l.Fill))
                            problems.Add(where + ": horizontal gradient not reversed");
                        if (l.Enter == UiEnter.SlideLeft && r.Enter != UiEnter.SlideRight)
                            problems.Add(where + ": slide not mirrored");
                        break;
                }
                if (l.Kind == UiNodeKind.Image && l.Contain && l.Mirror == UiMirror.Flip && r.AnchorRight == l.AnchorRight)
                    problems.Add(where + ": contain image does not hug the mirrored edge");
                if (l.CropX != r.CropX)
                    problems.Add(where + ": picture crop changed");
            }
        }

        [Fact]
        public void TimelineAndProgressKeepTapeDirection()
        {
            using (new PseudoRtlScope(keyboard: false))
            {
                var h = new UiHarness { MirrorArrows = true };
                h.StartEpisode(600_000);
                h.Press(RemoteKey.Select);
                var f = UiLayout.Build(h.Shell);
                var back = f.Nodes.Single(n => n.Key == "transport:back");
                var forward = f.Nodes.Single(n => n.Key == "transport:forward");
                var track = f.Nodes.Single(n => n.Key == "transport:bar:track");
                var fill = f.Nodes.Single(n => n.Key == "transport:bar:fill");
                Assert.True(back.X < forward.X);                       // −10 stays left of +10
                Assert.Equal(track.X, fill.X);                         // the played range starts at the left end
                Assert.Equal(UiFrame.Width - track.X - track.W, track.X);   // the full-width row stays in place
                Assert.False(f.Nodes.Single(n => n.Key == "transport:position").Rtl);   // clocks read left to right
                Assert.True(f.Nodes.Single(n => n.Key == "overlay:title").Rtl == false);   // a Latin title keeps its own direction

                // With a sheet open the row moves to the other side of it as one block.
                h.FocusRow((PlayerViewModel)h.Shell.Current, OverlayRow.More);
                h.Press(RemoteKey.Select);
                f = UiLayout.Build(h.Shell);
                var sheet = f.Nodes.Single(n => n.Key == "sheet:bg");
                track = f.Nodes.Single(n => n.Key == "transport:bar:track");
                Assert.True(sheet.X + sheet.W <= track.X, "the sheet sits at the left edge, the timeline right of it");
                Assert.True(f.Nodes.Single(n => n.Key == "transport:back").X < f.Nodes.Single(n => n.Key == "transport:forward").X);
            }
        }

        [Fact]
        public void SeekBubbleAtEitherEndKeepsTheTimelineInPlace()
        {
            using (new PseudoRtlScope(keyboard: false))
            {
                foreach (var start in new[] { 0L, 2_790_000L })
                {
                    var h = new UiHarness();
                    h.StartEpisode(start);
                    h.Shell.HandleKey(RemoteKey.Left);   // overlay hidden: physical scrub preview
                    var f = UiLayout.Build(h.Shell);
                    var track = f.Nodes.Single(n => n.Key == "scrub:bar:track");
                    Assert.Equal(UiScale.SafeX, track.X);
                    Assert.Contains(f.Nodes, n => n.Key == "scrub:time");

                    h.Shell.HandleKey(RemoteKey.Back);
                    h.Shell.HandleKey(RemoteKey.Rewind); // dedicated media key: seek bubble
                    f = UiLayout.Build(h.Shell);
                    track = f.Nodes.Single(n => n.Key == "transport:bar:track");
                    Assert.Equal(UiScale.SafeX, track.X);
                    Assert.Contains(f.Nodes, n => n.Key == "transport:seek");
                }
            }
        }

        [Fact]
        public void ArrowsSwapLogicallyButSeekingStaysPhysical()
        {
            using (new PseudoRtlScope(keyboard: false))
            {
                var h = HomeRowsTests.Harness();
                h.Shell.Start(new HomeViewModel());
                h.Wait(300);
                var home = (HomeViewModel)h.Shell.Current;
                h.Press(RemoteKey.Down);   // For you: two titles
                var row = home.FocusedRow;
                Assert.Equal(0, home.FocusedColumn(row));
                h.Shell.HandleKey(RemoteKey.Left);          // physical left = forward along a mirrored row
                h.Clock.Advance(500);
                Assert.Equal(1, home.FocusedColumn(row));
                var f = UiLayout.Build(h.Shell);
                var first = f.Nodes.First(n => n.Key == "row:" + row.Key + ":0:ph" || n.Key.StartsWith("row:" + row.Key + ":0:", StringComparison.Ordinal));
                var second = f.Nodes.First(n => n.Key.StartsWith("row:" + row.Key + ":1:", StringComparison.Ordinal));
                Assert.True(first.X > second.X, "the row starts at the right");

                var p = new UiHarness();
                p.StartEpisode(600_000);
                p.Shell.HandleKey(RemoteKey.Right);         // physical right seeks forward in any UI
                p.Shell.HandleKey(RemoteKey.Select);        // OK commits scrub
                Assert.Contains(p.Player.Commands, c => c.StartsWith("seek-to ", StringComparison.Ordinal) && long.Parse(c.Substring(8)) > 600_000);
            }
        }

        [Fact]
        public void AnimatorSlidesScreensInFromTheLeftAndJumpsOnALanguageChange()
        {
            var animator = new UiAnimator();
            UiFrame Frame(string screen, bool rtl, int language, int x)
            {
                var f = new UiFrame { ScreenKey = screen, Rtl = rtl, LanguageVersion = language };
                f.Nodes.Add(new UiNode { Key = "n", X = x, W = 10, H = 10 });
                return f;
            }
            animator.Step(Frame("a", true, 1, 100), 0);
            var entering = animator.Step(Frame("b", true, 1, 100), 1000);
            Assert.Equal(100 - UiAnimator.ScreenSlidePx, entering.Nodes.Single().X);
            Assert.True(entering.Rtl);
            animator.Step(Frame("b", true, 1, 100), 5000);
            var jumped = animator.Step(Frame("b", false, 2, 1810), 5001);   // language changed: no glide
            Assert.Equal(1810, jumped.Nodes.Single().X);
            Assert.Equal(1, jumped.Nodes.Single().Opacity);
            Assert.False(animator.IsAnimating);

            var slide = new UiAnimator();
            var f1 = new UiFrame { ScreenKey = "s", Rtl = true };
            f1.Nodes.Add(new UiNode { Key = "x", X = 100, W = 10, H = 10, Enter = UiEnter.SlideRight, EnterMs = 200 });
            slide.Step(new UiFrame { ScreenKey = "s", Rtl = true }, 0);
            Assert.Equal(100 - UiAnimator.ScreenSlidePx, slide.Step(f1, 10).Nodes.Single().X);
        }

        [Fact]
        public void KeyboardGridKeepsItsScriptDirectionAndLeavesAtTheVisualEdge()
        {
            using (new PseudoRtlScope(keyboard: true))
            {
                var h = new UiHarness();
                h.Shell.Start(new HomeViewModel());
                var search = new SearchViewModel();
                h.Shell.Push(search);
                var kb = search.Keyboard;
                Assert.Equal("xr", kb.Script.Id);                    // the UI language's own letters first
                Assert.True(kb.RowRtl(0));
                var f = UiLayout.Build(h.Shell);
                var k0 = f.Nodes.Single(n => n.Key == "kb:0:0:bg");
                var k1 = f.Nodes.Single(n => n.Key == "kb:0:1:bg");
                Assert.True(k0.X > k1.X, "a right-to-left script starts at the right");
                // The script key names the other script; only shown because there are two.
                Assert.Contains(kb.Rows.Last(), k => k.Action == KeyAction.NextLayout && k.Label == "English");

                // Physical Left = logical Right: along a right-to-left row that is the next key.
                h.Shell.HandleKey(RemoteKey.Left);
                Assert.Equal(1, kb.Column);
                h.Shell.HandleKey(RemoteKey.Right);
                Assert.Equal(0, kb.Column);
                // Physical Right from the first (rightmost) key leaves the grid toward the right; in a right-to-left UI
                // the results are on the left, so the grid keeps focus.
                Assert.False(kb.Move(-1, 0));

                // Switch to the English grid: left to right inside the mirrored panel.
                kb.FocusLabel("English");
                kb.Press();
                Assert.Equal("en", kb.Script.Id);
                Assert.False(kb.RowRtl(0));
                kb.FocusLabel("a");
                Assert.False(kb.Move(1, 0));                          // logical Right at the visual left edge: leave the grid
                Assert.True(kb.Move(-1, 0));                          // logical Left: visually right, to "b"
                Assert.Equal("b", kb.Focused.Label);
            }
            // English only: no script key at all.
            var plain = new OnScreenKeyboard(false, "Search");
            Assert.DoesNotContain(plain.Rows.Last(), k => k.Action == KeyAction.NextLayout);
        }

        [Fact]
        public void SettingsSwitchesTheLanguageAndRebuildsTheScreens()
        {
            using (new PseudoRtlScope(use: false, keyboard: false))
            {
                var h = new UiHarness();
                var player = h.StartEpisode();
                h.Shell.Push(new HomeViewModel());
                h.Wait(300);
                var oldHome = h.Shell.Stack[0];
                h.Shell.Push(new SettingsViewModel());
                var settings = (SettingsViewModel)h.Shell.Current;
                Assert.Equal(SettingsRow.Language, settings.Focused);
                Assert.Contains("> Language: English", h.Text);

                h.Press(RemoteKey.Right);
                Assert.Equal("xr", Tr.Code);
                Assert.True(Tr.Rtl);
                var stack = h.Shell.Stack;
                Assert.IsType<HomeViewModel>(stack[0]);
                Assert.NotSame(oldHome, stack[0]);
                Assert.False(oldHome.IsAlive);
                Assert.Same(player, stack[1]);                 // the running player is kept
                Assert.True(player.IsAlive);
                var reopened = Assert.IsType<SettingsViewModel>(h.Shell.Current);
                Assert.Equal(SettingsRow.Language, reopened.Focused);
                Assert.Equal(3, stack.Count);
                Assert.Equal("xr", h.Player.Settings.UiLanguage);
                var frame = UiLayout.Build(h.Shell);
                Assert.True(frame.Rtl);
                Assert.True(frame.Nodes.Single(n => n.Key == "header:title").Rtl);

                // Saved: a new start applies it again.
                h.Player.Settings.FlushAsync().Wait();
                UiLanguages.Choose(UiLanguages.English);
                var store = new MemoryStore();
                store.Values[PlayerSettings.UiLanguageKey] = "xr";
                new PlayerSettings(store).LoadAsync(default).Wait();
                Assert.Equal("xr", Tr.Code);

                // Back to English from the same row.
                h.Shell.Rebuild(new HomeViewModel(), new SettingsViewModel());
                h.Press(RemoteKey.Right);
                Assert.Equal(UiLanguages.EnglishCode, Tr.Code);
                Assert.False(UiLayout.Build(h.Shell).Rtl);
            }
            Assert.Null(Tr.Current);
        }

        [Fact]
        public void AHeldKeyOnTheLanguageRowChangesItOnceWithPlatformRepeats()
        {
            using (new PseudoRtlScope(use: false, keyboard: false))
            {
                var h = new UiHarness();
                h.Shell.Start(new HomeViewModel());
                h.Shell.Push(new SettingsViewModel());
                Assert.Equal(SettingsRow.Language, ((SettingsViewModel)h.Shell.Current).Focused);
                h.Shell.HandleKey(RemoteKey.Right, false);
                Assert.Equal("xr", Tr.Code);
                h.Clock.Advance(500);                     // Android's first auto-repeat, past the 400 ms window
                h.Shell.HandleKey(RemoteKey.Right, true);
                h.Clock.Advance(100);
                h.Shell.HandleKey(RemoteKey.Right, true);
                Assert.Equal("xr", Tr.Code);              // not switched back
                UiLanguages.Choose(UiLanguages.English);
            }
            Assert.Null(Tr.Current);
        }

        [Fact]
        public void TheUiIsEnglishUntilTheViewerChooses()
        {
            using (new PseudoRtlScope(use: false, keyboard: false))
            {
                UiLanguages.EnsureLoaded();
                Assert.Null(Tr.Current);                       // another pack exists, but English is the default
                UiLanguages.ApplySaved("xr");                  // only a saved choice switches it
                Assert.Equal("xr", Tr.Code);
            }
            Assert.Null(Tr.Current);
            // The language row only shows when a pack besides English exists.
            var h = new UiHarness();
            h.Shell.Start(new HomeViewModel());
            h.Shell.Push(new SettingsViewModel());
            Assert.DoesNotContain(SettingsRow.Language, ((SettingsViewModel)h.Shell.Current).Rows);
        }

        [Fact]
        public void AudioAndSubtitleLanguagesPersistAndFeedTrackChoice()
        {
            var audio = Languages.Audio;
            var subtitles = Languages.Subtitles;
            try
            {
                var store = new MemoryStore();
                var settings = new PlayerSettings(store);
                settings.SetAudioLanguage("fre");
                settings.SetSubtitleLanguage("ger");
                settings.FlushAsync().Wait();
                Assert.Equal("fre", store.Values[PlayerSettings.AudioLanguageKey]);
                Assert.Equal("ger", store.Values[PlayerSettings.SubtitleLanguageKey]);
                Assert.Equal("fre", PlayerSettings.DefaultFor(false).AudioLanguage);
                Languages.Audio = "eng";
                Languages.Subtitles = "eng";
                new PlayerSettings(store).LoadAsync(default).Wait();
                Assert.Equal("fre", Languages.Audio);
                Assert.Equal("ger", Languages.Subtitles);

                // Nothing saved: the build's defaults stay.
                Languages.Subtitles = "spa";
                new PlayerSettings(new MemoryStore()).LoadAsync(default).Wait();
                Assert.Equal("spa", Languages.Subtitles);

                var h = new UiHarness();
                h.Shell.Start(new HomeViewModel());
                h.Shell.Push(new SettingsViewModel());
                h.Press(RemoteKey.Down, RemoteKey.Right);      // Subtitle language: next in the table
                Assert.NotEqual("spa", Languages.Subtitles);
                Assert.Equal(Languages.Subtitles, h.Player.Settings.FlushAsync().ContinueWith(_ => Languages.Subtitles).Result);
            }
            finally
            {
                Languages.Audio = audio;
                Languages.Subtitles = subtitles;
            }
        }

        [Fact]
        public void APackStringThatDoesNotFitItsArgumentsFallsBackToEnglish()
        {
            var pack = new UiLanguagePack
            {
                Code = "xb", Rtl = false, NativeName = "Broken",
                Strings = new Dictionary<string, string>
                {
                    ["player.status.starting-next"] = "next {0} {2}", ["facts.seasons"] = "{1} {0", ["discovery.row.because"] = "bad {3}"
                },
                Keyboards = new List<KeyboardScript>()
            };
            using (UiLanguages.Register(pack))
            {
                UiLanguages.Choose(pack);
                Assert.Equal("Starting next: Dark", Tr.F("player.status.starting-next", "Starting next: {0}", "Dark"));
                Assert.Equal("3 Seasons", Tr.P("facts.seasons", 3, one: "{0} Season", other: "{0} Seasons"));
                Assert.Equal("Because you watched Dark", Tr.Data("discovery.row.because", "Because you watched Dark", new[] { "Dark" }));
                Assert.Equal("fallback", Tr.Keyed("discovery.row.because", "fallback", "x"));
            }
        }

        [Fact]
        public void ASavedLanguageAppliedDuringStartUpReachesHomesMenu()
        {
            using (var scope = new PseudoRtlScope(use: false, keyboard: false))
            {
                var h = new UiHarness();
                var reads = new System.Threading.Tasks.TaskCompletionSource<bool>();
                var home = new HomeViewModel().WithLaunchIntro(null, reads.Task);
                h.Shell.Start(home);                         // the TV builds Home before the start-up reads finish
                h.Wait(200);
                UiLanguages.ApplySaved("xr");                // settings load (a worker) applies the saved language
                reads.SetResult(true);
                h.Wait(400);
                var menu = home.Rows.Single(r => r.IsMenu);
                Assert.All(menu.Items, t => Assert.StartsWith(UiBidi.Rlm.ToString(), t.Title));
                Assert.True(UiLayout.Build(h.Shell).Rtl);
            }
        }

        [Fact]
        public void FormattedArgumentsAreWrappedOnlyInARightToLeftUi()
        {
            Assert.Equal("Starting next: Dark", Tr.F("player.status.starting-next", "Starting next: {0}", "Dark"));
            Assert.Equal("2008–2013", UiFormat.Facts("2008–2013"));
            using (new PseudoRtlScope(keyboard: false))
            {
                var text = Tr.F("player.status.starting-next", "Starting next: {0}", "Dark");
                Assert.Equal(UiBidi.Rlm + "Starting next: " + UiBidi.Lre + "Dark" + UiBidi.Pdf + UiBidi.Rlm + UiBidi.Rlm, text);
                Assert.True(UiBidi.Resolve(text, UiTextDir.Auto, true));
                Assert.Equal(UiBidi.Lre + "2008–2013" + UiBidi.Pdf + UiBidi.Rlm, UiFormat.Facts("2008–2013"));
                Assert.Equal("D4", Tr.Day(DayOfWeek.Thursday));
                Assert.Equal("{0} Seasons", "{0} Seasons");
                Assert.Equal(UiBidi.Rlm + "2 Seasons" + UiBidi.Rlm, Tr.P("facts.seasons", 2, one: "{0} Season", other: "{0} Seasons"));
                Assert.Equal(UiBidi.Rlm + "1 Season" + UiBidi.Rlm, Tr.P("facts.seasons", 1, one: "{0} Season", other: "{0} Seasons"));
            }
        }
    }

    /// Direction helpers on their own (no ambient language).
    public sealed class UiBidiTests
    {
        // Test characters picked at runtime from the right-to-left blocks (U+0590-U+08FF) by their category, so the
        // source names no script: a letter of the first block, a letter of the second, and a combining mark.
        private static readonly string RtlLetter = FirstOf(UnicodeCategory.OtherLetter, 0x0590);
        private static readonly string OtherRtlLetter = FirstOf(UnicodeCategory.OtherLetter, 0x0600);
        private static readonly string RtlMark = FirstOf(UnicodeCategory.NonSpacingMark, 0x0590);
        // A supplementary-plane right-to-left letter (a historic script).
        private static readonly string SupplementaryRtlLetter = char.ConvertFromUtf32(0x10800);

        private static string FirstOf(UnicodeCategory category, int from)
        {
            for (var c = from; c <= 0x08FF; c++)
                if (CharUnicodeInfo.GetUnicodeCategory((char)c) == category)
                    return ((char)c).ToString();
            throw new InvalidOperationException("no " + category + " after " + from.ToString("X4"));
        }

        [Fact]
        public void FirstStrongSkipsNeutralsAndEmbeddings()
        {
            Assert.Equal(0, UiBidi.FirstStrong("12:30 – 4"));
            Assert.Equal(1, UiBidi.FirstStrong("  (Dark)"));
            Assert.Equal(-1, UiBidi.FirstStrong(RtlLetter + "bc"));              // a right-to-left letter first
            Assert.Equal(-1, UiBidi.FirstStrong(OtherRtlLetter));
            Assert.Equal(-1, UiBidi.FirstStrong(SupplementaryRtlLetter + "a"));
            Assert.Equal(-1, UiBidi.FirstStrong(UiBidi.Lre + "Dark" + UiBidi.Pdf + UiBidi.Rlm + " x"));   // a wrapped value is skipped
            Assert.Equal(-1, UiBidi.FirstStrong(RtlMark + RtlLetter));    // a combining mark is not strong
            Assert.Equal(1, UiBidi.FirstStrong(RtlMark + "a"));
        }

        [Fact]
        public void ResolveFollowsTheTextDirectionSetting()
        {
            Assert.False(UiBidi.Resolve("abc", UiTextDir.Auto, true));
            Assert.True(UiBidi.Resolve("123", UiTextDir.Auto, true));      // no strong character: the UI direction
            Assert.False(UiBidi.Resolve(RtlLetter, UiTextDir.Ltr, true));
            Assert.True(UiBidi.Resolve("abc", UiTextDir.Ui, true));
            Assert.True(UiBidi.Resolve("abc", UiTextDir.Rtl, false));
        }

        [Fact]
        public void WrapReturnsTheSameInstanceInTheUiDirection()
        {
            const string latin = "Breaking Bad";
            Assert.Same(latin, UiBidi.Wrap(latin, false));
            Assert.Equal(UiBidi.Lre + latin + UiBidi.Pdf + UiBidi.Rlm, UiBidi.Wrap(latin, true));
            Assert.Equal(UiBidi.Rle + RtlLetter + UiBidi.Pdf + UiBidi.Lrm, UiBidi.Wrap(RtlLetter, false));
            Assert.Equal("7", UiBidi.Wrap("7", true));                     // a lone number needs nothing
            Assert.Equal(UiBidi.Lre + "−10" + UiBidi.Pdf + UiBidi.Rlm, UiBidi.Wrap("−10", true));
        }

        [Fact]
        public void MeasuringIgnoresDirectionMarks()
        {
            var marked = UiBidi.Rlm + "Search" + UiBidi.Rlm;
            Assert.Equal(6, UiBidi.VisibleLength(marked));
            Assert.Equal(UiScale.TextW("Search", 30), UiScale.TextW(marked, 30));
            var wrapped = "ab " + UiBidi.Lre + "cdefgh" + UiBidi.Pdf;
            Assert.Equal("ab " + UiBidi.Lre + "cd" + UiBidi.Pdf, UiBidi.CutVisible(wrapped, 5));
            Assert.Equal(UiFormat.ClampLines(new string('x', 200), 300, 30, 1).Length,
                UiBidi.VisibleLength(UiFormat.ClampLines(UiBidi.Rlm + new string('x', 200) + UiBidi.Rlm, 300, 30, 1)));
            Assert.Equal("Show…GRP.mkv".Length, UiBidi.VisibleLength(UiFormat.MiddleEllipsis(UiBidi.Rlm + "Show.Name.S01E01.GRP.mkv", 12)));
        }

        [Fact]
        public void ContainImagesCanHugTheRightEdge()
        {
            var left = ImageTrim.Fit(100, 0, 400, 100, 200, 100, null, true);
            var right = ImageTrim.Fit(100, 0, 400, 100, 200, 100, null, true, anchorRight: true);
            Assert.Equal(100, left.X);
            Assert.Equal(500 - right.W, right.X);
            var trimmed = ImageTrim.Fit(100, 0, 400, 100, 300, 100, new PixelRect(50, 0, 200, 100), false, anchorRight: true);
            Assert.Equal(500, trimmed.X + (int)Math.Round((50 + 200) * (100 / 100.0)));   // the opaque part ends at the box edge
        }

        [Fact]
        public void LoweringKeepsAReversedHorizontalGradient()
        {
            var f = new UiFrame();
            var g = f.HorizontalGradient("g", 0, 0, 100, 10, "#0B0E14", 220, 0);
            var mirrored = g.Clone();
            mirrored.Fill = g.Color;
            mirrored.Color = g.Fill;
            var assets = new UiAssets(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ru7100-assets-" + Guid.NewGuid().ToString("N")));
            var down = UiFrameLowering.Lower(new UiFrame { Nodes = { g } }, assets).Nodes.Single();
            var up = UiFrameLowering.Lower(new UiFrame { Nodes = { mirrored } }, assets).Nodes.Single();
            Assert.EndsWith("ramp-h-down.png", down.ImageUrl);
            Assert.EndsWith("ramp-h-up.png", up.ImageUrl);
            Assert.Equal(down.Fill, up.Fill);
        }

        [Fact]
        public void PackParsesAndMissingIdsFallBackToEnglish()
        {
            var pack = UiLanguagePack.Parse("{\"code\":\"zz\",\"nativeName\":\"Zz\",\"rtl\":true,\"strings\":{\"a.b\":\"x\",\"c.d.one\":\"one {0}\"},\"keyboards\":[{\"id\":\"zz\",\"rows\":[\"abc\"]}]}");
            Assert.Equal("x", pack.Get("a.b"));
            Assert.Null(pack.Get("missing.id"));
            Assert.True(pack.Rtl);
            Assert.Single(pack.Keyboards);
            Assert.Throws<FormatException>(() => UiLanguagePack.Parse("{\"strings\":{}}"));
        }
    }
}
