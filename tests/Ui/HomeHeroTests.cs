using System;
using System.Collections.Generic;
using System.Linq;
using Ru7100.Core;
using Ru7100.Core.Ui;
using Xunit;
using Check = Ru7100.Core.Ui.HomeViewModel.ShowCheck;
using Fresh = Ru7100.Core.Ui.HomeViewModel.FreshEpisodes;

namespace Ru7100.Tests.Ui
{
    /// The phone Home's big card (HomeHero.Pick): the first matching rule wins, and the title playing now never does.
    public class HomeHeroTests
    {
        private static readonly DateTimeOffset Now = new DateTimeOffset(2026, 11, 28, 19, 0, 0, TimeSpan.Zero);

        private static LibraryEntry Show(string id, DateTimeOffset modified, long offsetMs = 1, string videoId = null) => new LibraryEntry
        {
            Id = id, Name = id, Type = MediaType.Series, Modified = modified, Created = modified.AddDays(-200),
            State = new LibraryState { VideoId = videoId ?? id + ":1:1", TimeOffsetMs = offsetMs, DurationMs = 2_400_000 },
        };

        private static VideoInfo Episode(string id, int season, int episode, DateTimeOffset released) =>
            new VideoInfo { Id = id + ":" + season + ":" + episode, Season = season, Episode = episode, Released = released, Title = "Episode " + episode };

        private static Check New(LibraryEntry entry, DateTimeOffset latest, int season = 2, int firstEpisode = 4) => new Check
        {
            Entry = entry,
            Fresh = new Fresh { First = Episode(entry.Id, season, firstEpisode, latest.AddDays(-1)), Latest = Episode(entry.Id, season, firstEpisode + 1, latest), Count = 2 },
        };

        private static Check Coming(LibraryEntry entry, DateTimeOffset released) =>
            new Check { Entry = entry, Upcoming = Episode(entry.Id, 3, 1, released) };

        private static RecommendationItem Rec(string id) =>
            new RecommendationItem { Meta = new MetaSummary { Id = id, Type = MediaType.Movie, Name = id }, Reason = "Because" };

        [Fact]
        public void NewEpisodeOfAFollowedShowComesFirstNewestFirst()
        {
            var a = Show("tt0000001", Now.AddDays(-10));
            var b = Show("tt0000002", Now.AddDays(-5));
            var resume = Show("tt0000003", Now.AddHours(-1), offsetMs: 600_000);
            var checks = new[] { New(b, Now.AddDays(-3)), New(a, Now.AddDays(-1)) };

            var pick = HomeHero.Pick(new[] { a, b, resume }, checks, new[] { Rec("tt0000009") }, null, Now);
            Assert.Equal(HomeHero.NewEpisode, pick.Reason);
            Assert.Equal("tt0000001", pick.Id);
            Assert.Same(checks[1], pick.Show);
            Assert.Equal("New Episode", HomeHero.Badge(pick));
        }

        [Fact]
        public void NewEpisodeSkipsTheTitlePlayingNow()
        {
            var a = Show("tt0000001", Now.AddDays(-10));
            var b = Show("tt0000002", Now.AddDays(-5));
            var pick = HomeHero.Pick(new[] { a, b }, new[] { New(a, Now.AddDays(-1)), New(b, Now.AddDays(-3), season: 3, firstEpisode: 1) }, null, "tt0000001", Now);
            Assert.Equal(HomeHero.NewEpisode, pick.Reason);
            Assert.Equal("tt0000002", pick.Id);
            Assert.Equal("New Season", HomeHero.Badge(pick));
        }

        [Fact]
        public void AShowDroppedLongAgoIsNotFollowed()
        {
            // Last active 100 days before its new episode: outside FollowingWindow, so the most recent title wins instead.
            var dropped = Show("tt0000001", Now.AddDays(-100));
            var recent = Show("tt0000003", Now.AddHours(-1), offsetMs: 600_000);
            var pick = HomeHero.Pick(new[] { dropped, recent }, new[] { New(dropped, Now.AddDays(-1)) }, null, null, Now);
            Assert.Equal(HomeHero.Continue, pick.Reason);
            Assert.Equal("tt0000003", pick.Id);
            Assert.Equal("Continue", HomeHero.Badge(pick));
        }

        [Fact]
        public void ContinueIsTheMostRecentTitleAndSkipsThePlayingOne()
        {
            var older = Show("tt0000004", Now.AddHours(-2), offsetMs: 300_000);
            var newer = Show("tt0000003", Now.AddHours(-1), offsetMs: 600_000);
            var notStarted = Show("tt0000005", Now, offsetMs: 0);   // not in Continue watching
            var library = new[] { older, newer, notStarted };
            Assert.Equal("tt0000003", HomeHero.Pick(library, null, null, null, Now).Id);
            var pick = HomeHero.Pick(library, null, null, "tt0000003", Now);
            Assert.Equal(HomeHero.Continue, pick.Reason);
            Assert.Equal("tt0000004", pick.Id);
        }

        [Fact]
        public void OutTodayIsAnEpisodeOfTheViewersShowsDueToday()
        {
            var late = Show("tt0000006", Now.AddDays(-3), offsetMs: 0);
            var soon = Show("tt0000007", Now.AddDays(-3), offsetMs: 0);
            var tomorrow = Show("tt0000008", Now.AddDays(-3), offsetMs: 0);
            var checks = new[] { Coming(tomorrow, Now.AddDays(1)), Coming(late, Now.AddHours(4)), Coming(soon, Now.AddHours(2)) };
            var pick = HomeHero.Pick(new[] { late, soon, tomorrow }, checks, new[] { Rec("tt0000009") }, null, Now);
            Assert.Equal(HomeHero.OutToday, pick.Reason);
            Assert.Equal("tt0000007", pick.Id);
            Assert.Equal("Next episode · today", HomeHero.Badge(pick));

            var skipping = HomeHero.Pick(new[] { late, soon, tomorrow }, checks, new[] { Rec("tt0000009") }, "tt0000007", Now);
            Assert.Equal(HomeHero.OutToday, skipping.Reason);
            Assert.Equal("tt0000006", skipping.Id);
        }

        [Fact]
        public void TodayIsTheTvsCalendarDay()
        {
            // 22:30 UTC is already tomorrow at UTC+2, so at 23:30 local it is not "out today" there.
            var show = Show("tt0000006", Now.AddDays(-3), offsetMs: 0);
            var checks = new[] { Coming(show, new DateTimeOffset(2026, 11, 28, 22, 30, 0, TimeSpan.Zero)) };
            var localNow = new DateTimeOffset(2026, 11, 28, 23, 30, 0, TimeSpan.FromHours(2));
            var utcNow = new DateTimeOffset(2026, 11, 28, 21, 30, 0, TimeSpan.Zero);
            Assert.Null(HomeHero.Pick(new[] { show }, checks, null, null, localNow));
            Assert.Equal(HomeHero.OutToday, HomeHero.Pick(new[] { show }, checks, null, null, utcNow).Reason);
        }

        [Fact]
        public void ForYouIsTheTopRecommendationAndSkipsThePlayingOne()
        {
            var recs = new[] { Rec("tt0000009"), Rec("tt0000010") };
            var pick = HomeHero.Pick(Array.Empty<LibraryEntry>(), Array.Empty<Check>(), recs, null, Now);
            Assert.Equal(HomeHero.ForYou, pick.Reason);
            Assert.Equal("tt0000009", pick.Id);
            Assert.Same(recs[0], pick.Recommendation);
            Assert.Equal("For you", HomeHero.Badge(pick));
            Assert.Equal("tt0000010", HomeHero.Pick(null, null, recs, "tt0000009", Now).Id);
        }

        [Fact]
        public void TheOnlyCandidatePlayingFallsToTheNextRuleOrNothing()
        {
            var a = Show("tt0000001", Now.AddDays(-10), offsetMs: 600_000);
            var pick = HomeHero.Pick(new[] { a }, new[] { New(a, Now.AddDays(-1)) }, new[] { Rec("tt0000009") }, "tt0000001", Now);
            Assert.Equal(HomeHero.ForYou, pick.Reason);   // not new-episode, not continue: it is playing
            Assert.Null(HomeHero.Pick(new[] { a }, null, new[] { Rec("tt0000001") }, "tt0000001", Now));
            Assert.Null(HomeHero.Pick(null, null, null, null, Now));
        }

        [Fact]
        public void TheHeroFollowsTheSameOrderAsContinueWatching()
        {
            // A followed show with a new episode moves up in Continue watching: as the hero it is a new-episode pick, and
            // with that show playing the next title of Continue watching wins.
            var followed = Show("tt0000001", Now.AddDays(-10), offsetMs: 600_000);
            var recent = Show("tt0000003", Now.AddDays(-2), offsetMs: 600_000);
            var checks = new List<Check> { New(followed, Now.AddDays(-1)) };
            var fresh = new Dictionary<string, Fresh> { [followed.Id] = checks[0].Fresh };
            Assert.Equal(new[] { "tt0000001", "tt0000003" }, HomeViewModel.ContinueOrder(new[] { recent, followed }, fresh).Select(e => e.Id).ToArray());
            Assert.Equal("tt0000003", HomeHero.Pick(new[] { recent, followed }, checks, null, "tt0000001", Now).Id);
        }
    }
}
