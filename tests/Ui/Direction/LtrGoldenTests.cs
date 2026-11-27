using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Ru7100.Core;
using Ru7100.Core.Ui;
using Xunit;

namespace Ru7100.Tests.Ui.Direction
{
    /// English left-to-right frames must stay exactly what they were before the language and mirroring layer: the
    /// fixture holds a hash of every visual field of every node (and the text snapshot) for a walk through each screen,
    /// recorded before the layer existed. Direction-only tags (TextDir, Mirror, MirrorGroup) are not visual in a
    /// left-to-right frame and are left out. Set DIRECT_WRITE_GOLDEN=1 to re-record; DIRECT_GOLDEN_DUMP=<dir> writes
    /// the full dumps so a mismatch can be diffed.
    [Collection(DirectionCollection.Name)]
    public sealed class LtrGoldenTests
    {
        internal static string FixturePath => Path.Combine(RepoPaths.Root, "tests", "Ui", "Fixtures", "ltr-frames.sha256.txt");

        [Fact]
        public void EnglishFramesAreUnchanged()
        {
            var actual = Walk().ToList();
            var lines = actual.Select(s => s.Name + " " + Hash(s.Dump)).ToList();
            var dumpDir = Environment.GetEnvironmentVariable("DIRECT_GOLDEN_DUMP");
            if (!string.IsNullOrEmpty(dumpDir))
            {
                Directory.CreateDirectory(dumpDir);
                foreach (var s in actual)
                    File.WriteAllText(Path.Combine(dumpDir, s.Name + ".txt"), s.Dump);
            }
            if (Environment.GetEnvironmentVariable("DIRECT_WRITE_GOLDEN") == "1")
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FixturePath));
                File.WriteAllText(FixturePath, string.Join("\n", lines) + "\n");
                return;
            }
            var expected = File.ReadAllLines(FixturePath).Where(l => l.Length > 0).ToList();
            Assert.Equal(expected, lines);
        }

        internal sealed class Snapshot
        {
            public string Name;
            public string Dump;
            public UiFrame Frame;
        }

        /// Visits every screen in a fixed order and records each built frame plus the text snapshot. `mirrorArrows`
        /// walks the same logical path in a right-to-left UI (seeking stays physical, as in the app).
        internal static IEnumerable<Snapshot> Walk(bool mirrorArrows = false)
        {
            var h = HomeRowsTests.Harness();
            h.MirrorArrows = mirrorArrows;
            h.Queue.State = new QueueSnapshot
            {
                Status = "playing", CurrentIndex = 1,
                Items = new[]
                {
                    new QueueItemView { MetaId = "tt0903747", Name = "Breaking Bad", VideoId = "tt0903747:1:1", Season = 1, Episode = 1, Title = "Pilot" },
                    new QueueItemView { MetaId = "tt0903747", Name = "Breaking Bad", VideoId = "tt0903747:1:2", Season = 1, Episode = 2, Title = "Cat's in the Bag..." },
                    new QueueItemView { MetaId = "tt0903747", Name = "Breaking Bad", VideoId = "tt0903747:1:3", Season = 1, Episode = 3 }
                }
            };
            Snapshot Take(string name)
            {
                var frame = UiLayout.Build(h.Shell);
                return new Snapshot { Name = name, Frame = frame, Dump = Dump(frame) + "\n--- text ---\n" + h.Text };
            }

            h.Shell.Start(new HomeViewModel());
            h.Wait(300);
            yield return Take("home");
            h.Press(RemoteKey.Down);
            yield return Take("home-row");
            h.Wait(1600);
            yield return Take("home-row-pop");
            h.Press(RemoteKey.Right, RemoteKey.Right);
            h.Wait(1600);
            yield return Take("home-popcard");
            h.Press(RemoteKey.Down);
            yield return Take("home-popcard-buttons");
            h.Press(RemoteKey.Up, RemoteKey.Up, RemoteKey.Up, RemoteKey.Up);
            yield return Take("home-menu");
            h.Press(RemoteKey.Right, RemoteKey.Right);
            yield return Take("home-menu-right");
            h.Press(RemoteKey.Back);
            yield return Take("home-back");

            h.Shell.Push(new DetailsViewModel(MediaType.Series, UiHarness.Series.Summary.Id));
            h.Wait(300);
            yield return Take("details-series");
            h.Press(RemoteKey.Down);
            yield return Take("details-series-down");
            h.Press(RemoteKey.Down, RemoteKey.Right);
            yield return Take("details-series-episodes");
            h.Shell.Pop();
            h.Shell.Push(new DetailsViewModel(MediaType.Movie, UiHarness.Movie.Summary.Id));
            h.Wait(300);
            yield return Take("details-movie");
            h.Press(RemoteKey.Right);
            yield return Take("details-movie-right");
            h.Shell.Pop();

            // The keyboard grid keeps its own direction in any UI: the same physical keys type the same letters.
            h.MirrorArrows = false;
            h.Shell.Push(new SearchViewModel());
            h.Wait(100);
            yield return Take("search");
            h.Press(RemoteKey.Right, RemoteKey.Select);
            h.Wait(600);
            yield return Take("search-typed");
            h.Press(RemoteKey.Right, RemoteKey.Right, RemoteKey.Right, RemoteKey.Right, RemoteKey.Right, RemoteKey.Right, RemoteKey.Right);
            yield return Take("search-results");
            h.Shell.Pop();
            h.MirrorArrows = mirrorArrows;

            h.Shell.Push(new BrowseViewModel());
            h.Wait(300);
            yield return Take("browse");
            h.Press(RemoteKey.Select);
            yield return Take("browse-dropdown");
            h.Press(RemoteKey.Back, RemoteKey.Down, RemoteKey.Right);
            yield return Take("browse-grid");
            h.Shell.Pop();

            h.Shell.Push(new SourcePickerViewModel(UiHarness.Series, UiHarness.Series.Videos[0], 0, PlaybackMode.Single, false));
            h.Wait(300);
            yield return Take("sources");
            h.Press(RemoteKey.Down);
            yield return Take("sources-down");
            h.Shell.Pop();

            h.Shell.Push(new SignInViewModel());
            h.Wait(100);
            yield return Take("signin");
            h.Shell.Pop();
            h.Shell.Push(new AddonsViewModel());
            h.Wait(100);
            yield return Take("addons");
            h.Shell.Pop();
            h.Shell.Push(new QueueViewModel());
            h.Wait(100);
            yield return Take("queue");
            h.Shell.Pop();
            h.Shell.Push(new TextEntryViewModel("Install add-on", "Paste the manifest URL", "Install", (s, t) => Task.FromResult<string>(null), "https://"));
            h.Wait(100);
            yield return Take("textentry");
            h.Shell.Pop();

            h.Shell.ShowDialog(new ConfirmDialog("Remove from My List?", "You can add it again from its page.", new DialogButton("Remove", null), new DialogButton("Cancel", null)));
            yield return Take("dialog");
            h.Press(RemoteKey.Back);
            h.Shell.ShowToast("Added to My List");
            yield return Take("toast");
            h.Wait(5000);

            var vm = h.StartEpisode();
            h.Wait(200);
            yield return Take("player");
            h.Press(RemoteKey.Select);
            yield return Take("player-overlay");
            h.MirrorArrows = false;   // the timeline keeps tape direction: the same physical keys seek the same way
            h.Press(RemoteKey.Right, RemoteKey.Right);
            h.MirrorArrows = mirrorArrows;
            yield return Take("player-seek");
            h.Wait(4000);
            h.FocusRow(vm, OverlayRow.AudioSubtitles);
            yield return Take("player-actions");
            h.Press(RemoteKey.Select);
            yield return Take("player-tracks");
            h.Press(RemoteKey.Left);
            yield return Take("player-tracks-audio");
            h.Press(RemoteKey.Back, RemoteKey.Back);
            h.OpenSubtitleSettings(vm);
            yield return Take("player-style");
            h.Press(RemoteKey.Back, RemoteKey.Back);
            h.Player.Snapshot.SubtitleText = "Say my name.\nYou're Heisenberg.";
            h.Wait(4000);
            yield return Take("player-subtitles");
            h.FocusRow(vm, OverlayRow.More);
            h.Press(RemoteKey.Select);
            yield return Take("player-more");
            h.Press(RemoteKey.Back, RemoteKey.Back);

            h.Player.Snapshot.State = PlayerState.Preparing;
            h.Player.Snapshot.StartStep = 2;
            h.Player.Snapshot.StatusText = "Connecting to the source";
            h.Player.Snapshot.PositionMs = 0;
            h.Wait(200);
            yield return Take("player-loading");
            h.Player.Snapshot.StartStep = 1;
            h.Player.Snapshot.StatusText = "Finding sources…";
            h.Wait(200);
            yield return Take("player-loading-1");
            h.Player.Snapshot.StartStep = 3;
            h.Player.Snapshot.StatusText = "Starting playback";
            h.Wait(200);
            yield return Take("player-loading-3");
            h.Player.Snapshot.StartStep = 2;
            h.Player.Snapshot.StatusText = "Trying other sources · 3 tried of 7";
            h.Wait(200);
            yield return Take("player-loading-retry");
            h.Player.Snapshot.StartStep = 0;
            h.Player.Snapshot.StatusText = null;
            h.Player.Snapshot.State = PlayerState.Playing;
            h.Player.Snapshot.PositionMs = 1_150_000;
            h.Player.Snapshot.DurationMs = 1_200_000;
            h.Player.Snapshot.Binge = true;
            h.Shell.Tick();
            yield return Take("player-credits-countdown");
            h.Player.Snapshot.Binge = false;
            h.Player.Snapshot.PositionMs = 1_190_000;
            h.Shell.Tick();
            yield return Take("player-credits");
            h.Player.Snapshot.SessionActive = false;
            h.Player.Snapshot.State = PlayerState.Completed;
            h.Shell.Tick();
            yield return Take("player-ended");

            h.Shell.Start(new HomeViewModel());
            h.Wait(300);
            h.Press(RemoteKey.Back);
            yield return Take("home-exit-hint");
            h.Wait(5000);
            var browse = new BrowseViewModel();
            h.Shell.Push(browse);
            h.Wait(300);
            typeof(Screen).GetProperty("Error").SetValue(browse, "Couldn't load this catalog.");
            yield return Take("screen-error");
        }

        internal static string Hash(string text)
        {
            using (var sha = SHA256.Create())
                return string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(text)).Select(b => b.ToString("x2")));
        }

        /// Every field a painter reads, one node per line (ScreenKey is a per-process hash and is left out).
        internal static string Dump(UiFrame f)
        {
            var sb = new StringBuilder();
            sb.Append("frame bg=").Append(f.Background).Append(" rtl=").Append(f.Rtl).Append('\n');
            foreach (var n in f.Nodes)
            {
                sb.Append(n.Key).Append('|').Append(n.Kind).Append('|').Append(n.X).Append(',').Append(n.Y).Append(',').Append(n.W).Append(',').Append(n.H)
                  .Append("|o=").Append(n.Opacity.ToString("R", CultureInfo.InvariantCulture))
                  .Append("|f=").Append(n.Fill).Append("|t=").Append(n.Text).Append("|fs=").Append(n.FontSize).Append("|c=").Append(n.Color)
                  .Append("|b=").Append(n.Bold).Append("|a=").Append(n.Align).Append("|w=").Append(n.Wrap).Append("|ol=").Append(n.Outline)
                  .Append("|st=").Append(n.Stroke).Append("|img=").Append(n.ImageUrl).Append("|ct=").Append(n.Contain).Append("|ab=").Append(n.AnchorBottom)
                  .Append("|ar=").Append(n.AnchorRight)
                  .Append("|crop=").Append(n.CropX.ToString("R", CultureInfo.InvariantCulture)).Append(',').Append(n.CropY.ToString("R", CultureInfo.InvariantCulture))
                  .Append("|r=").Append(n.Radius).Append("|cm=").Append(n.CornerMask).Append("|v=").Append(n.Vertical).Append("|np=").Append(n.NinePatch)
                  .Append("|sx=").Append(n.Stretch).Append("|vid=").Append(n.VideoId).Append("|tid=").Append(n.TitleId).Append("|m=").Append(n.Muted)
                  .Append("|en=").Append(n.Enter).Append('/').Append(n.MoveMs).Append('/').Append(n.EnterMs).Append('/').Append(n.ExitMs)
                  .Append("|rtl=").Append(n.Rtl).Append('\n');
            }
            return sb.ToString();
        }
    }

    /// Tests that touch the ambient UI language (Tr.Current) run alone, after the parallel ones.
    [CollectionDefinition(Name, DisableParallelization = true)]
    public sealed class DirectionCollection
    {
        public const string Name = "UI language (not parallel)";
    }

    internal static class RepoPaths
    {
        /// The repository root: the first parent of the test assembly that holds core/Core.props.
        public static string Root
        {
            get
            {
                var dir = new DirectoryInfo(AppContext.BaseDirectory);
                while (dir != null && !File.Exists(Path.Combine(dir.FullName, "core", "Core.props")))
                    dir = dir.Parent;
                if (dir == null)
                    throw new InvalidOperationException("Repository root not found above " + AppContext.BaseDirectory);
                return dir.FullName;
            }
        }
    }
}
