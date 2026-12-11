using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ru7100.Core;
using Ru7100.Core.Ui;
using Xunit;

namespace Ru7100.Tests.Ui
{
    public class HomeExperienceTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void HideAndUndoOnlyAffectContinueWatching(bool popup)
        {
            var h = HomeRowsTests.Harness();
            var feedback = new RecordingFeedback();
            h.Shell.Services.Feedback = feedback;
            var home = new HomeViewModel();
            h.Shell.Start(home);
            var id = home.FocusedTile.Id;
            var entry = h.Library.Entries[id];
            var before = entry.State.TimeOffsetMs;
            if (popup)
            {
                h.Press(RemoteKey.Left);
                h.Wait(1500);
                h.Press(RemoteKey.Down, RemoteKey.Right, RemoteKey.Right, RemoteKey.Select);
            }
            else h.Press(RemoteKey.Menu);
            var index = h.Shell.Dialog.Buttons.ToList().FindIndex(b => b.Label == "Hide from Continue watching");
            Assert.True(index >= 0);
            for (var i = 0; i < index; i++) h.Press(RemoteKey.Down);
            h.Press(RemoteKey.Select);
            home.Reload();
            Assert.DoesNotContain(home.Rows, row => row.Key == "continue");
            Assert.Contains(home.Rows.Single(r => r.Key == "library").Items, t => t.Id == id);
            Assert.Equal(before, h.Library.Entries[id].State.TimeOffsetMs);
            Assert.False(entry.State.NoNotif);
            Assert.Empty(feedback.Calls);
            h.Press(RemoteKey.Right, RemoteKey.Select);
            Assert.Equal("continue", home.FocusedRow.Key);
            Assert.Equal(id, home.FocusedTile.Id);
        }

        private sealed class LongRow : IReadOnlyList<Tile>
        {
            public int Reads;
            public int Count => 10000;
            public Tile this[int index]
            {
                get
                {
                    Reads++;
                    return new Tile { Title = "Movie " + index, Id = "tt" + index.ToString("0000000") };
                }
            }
            public IEnumerator<Tile> GetEnumerator()
            {
                for (var i = 0; i < Count; i++) yield return this[i];
            }
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }

        [Fact]
        public void LayoutOnlyReadsTheVisibleWindowAndShowsTheFocusedPosition()
        {
            var h = LayoutGridTests.FullHome();
            var home = new HomeViewModel();
            h.Shell.Start(home);
            var items = new LongRow();
            home.FocusedRow.Items = items;
            for (var i = 0; i < 40; i++) h.Shell.HandleKey(RemoteKey.Right);
            items.Reads = 0;
            var frame = UiLayout.Build(h.Shell);
            Assert.InRange(items.Reads, 1, 35);
            var count = frame.Nodes.Single(n => n.Key == "row:continue:position");
            Assert.Equal("41 / 10000", count.Text);
            Assert.Equal(1, count.Opacity);
            Assert.Contains(frame.Nodes, n => n.Key == "row:continue:40:ph");
        }

        [Fact]
        public void RefreshKeepsTheFirstTitleUnderTheCursorDuringAnOpenPreview()
        {
            var h = HomeRowsTests.Harness();
            var home = new HomeViewModel();
            h.Shell.Start(home);
            h.Press(RemoteKey.Up, RemoteKey.Down);
            h.Wait(1500);
            var id = home.PoppedTile.Id;
            h.Library.Entries["tt1727587"] = new LibraryEntry
            {
                Id = "tt1727587", Name = "Sintel", Type = MediaType.Movie, Modified = h.Clock.UtcNow,
                State = new LibraryState { VideoId = "tt1727587", TimeOffsetMs = 300000, DurationMs = 888000 }
            };
            home.Reload();
            h.Wait(200);
            Assert.Equal(1, home.FocusedColumn(home.FocusedRow));
            Assert.Equal(id, home.FocusedTile.Id);
            Assert.Equal(id, home.PoppedTile.Id);
        }

        [Fact]
        public void PopActionsExplainWhatSelectDoesAndUpRestoresGenres()
        {
            var h = LayoutGridTests.FullHome();
            var home = new HomeViewModel();
            h.Shell.Start(home);
            h.Press(RemoteKey.Left);
            h.Wait(1500);
            string Caption() => UiLayout.Build(h.Shell).Nodes.Single(n => n.Key.EndsWith(":card:tags", StringComparison.Ordinal)).Text;
            var genres = Caption();
            h.Press(RemoteKey.Down);
            Assert.Equal("Resume", Caption());
            h.Press(RemoteKey.Right);
            Assert.Equal("Remove from library", Caption());
            h.Press(RemoteKey.Up);
            Assert.Equal(genres, Caption());
        }

        private sealed class PendingFeed : IRecommendationsFeed
        {
            public readonly TaskCompletionSource<IReadOnlyList<RecommendationItem>> First = new TaskCompletionSource<IReadOnlyList<RecommendationItem>>();
            private int reads;
            public Task<IReadOnlyList<RecommendationItem>> GetAsync(CancellationToken token) =>
                ++reads == 1 ? First.Task : Task.FromResult<IReadOnlyList<RecommendationItem>>(new[] { new RecommendationItem { Meta = UiHarness.Movie.Summary } });
        }

        [Fact]
        public void LateFeedCannotReplaceANewerRecommendation()
        {
            var h = HomeRowsTests.Harness();
            var pending = new PendingFeed();
            h.Shell.Services.Recommendations = pending;
            var home = new HomeViewModel();
            h.Shell.Start(home);
            h.Shell.Services.NotifyRecommendationsChanged();
            pending.First.SetResult(Array.Empty<RecommendationItem>());
            Assert.True(SpinWait.SpinUntil(() => home.PendingLoads == 0, 3000));
            Assert.Equal(UiHarness.Movie.Summary.Id, home.Rows.Single(r => r.Key == "foryou").Items.Single().Id);
        }

        [Fact]
        public void MultiEpisodeLabelMatchesTheFirstUnwatchedEpisode()
        {
            var tile = HomeViewModel.NewEpisodeTiles(new[] { new HomeViewModel.ShowCheck
            {
                Entry = new LibraryEntry { Id = "tt0903747", Name = "Breaking Bad", Type = MediaType.Series },
                Fresh = new HomeViewModel.FreshEpisodes
                {
                    First = new VideoInfo { Id = "tt0903747:1:2", Season = 1, Episode = 2 },
                    Latest = new VideoInfo { Id = "tt0903747:1:4", Season = 1, Episode = 4 }, Count = 3
                }
            } }).Single();
            Assert.Equal("tt0903747:1:2", tile.VideoId);
            Assert.StartsWith("S1:E2", tile.Subtitle);
        }
    }
}
