// The phone's episode list (phone/Client/EpisodeList.cs) against what the TV really sends (core/App/TitleEpisodes.cs).
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Direct.Phone.Client;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Ru7100.Core;
using Ru7100.Core.Api;
using Ru7100.Core.App;
using Ru7100.Tests.Playback;
using Xunit;

namespace Ru7100.Tests.Phone
{
    public sealed class EpisodeListTests
    {
        private const string Show = "tt0903747";
        private static readonly DateTimeOffset Now = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

        private static async Task<EpisodeList> FromTv(int? season = null)
        {
            var catalog = new FakeCatalog();
            catalog.Metas[Show] = new MetaDetail
            {
                Summary = new MetaSummary { Id = Show, Type = MediaType.Series, Name = "Breaking Bad" },
                Videos = new[]
                {
                    Video(1, 1, "Pilot", -900), Video(2, 1, "Seven Thirty-Seven", -500), Video(2, 2, "Episode 2", -493),
                    Video(2, 3, "Down", -486), Video(2, 4, "Breakage", -2), Video(2, 5, "Peekaboo", 5),
                },
            };
            var library = new FakeLibrary();
            library.Entries[Show] = new LibraryEntry
            {
                Id = Show, Name = "Breaking Bad", Type = MediaType.Series, Modified = Now.AddDays(-1),
                State = new LibraryState { VideoId = Show + ":2:3", TimeOffsetMs = 1_500_000, DurationMs = 2_820_000 },
            };
            library.Watched.Add(Show + ":2:1");
            var result = await TitleEpisodes.BuildAsync(Show, season, library, catalog, null, Now, CancellationToken.None);
            // Exactly as the TV's API writes it.
            var json = JToken.Parse(JsonConvert.SerializeObject(result, ApiJson.Settings));
            return EpisodeList.Parse(json);
        }

        private static VideoInfo Video(int season, int episode, string title, int days) =>
            new VideoInfo { Id = Show + ":" + season + ":" + episode, Season = season, Episode = episode, Title = title, Released = Now.AddDays(days) };

        [Fact]
        public async Task The_TVs_answer_reads_into_the_list()
        {
            var list = await FromTv();
            Assert.Equal("Breaking Bad", list.Name);
            Assert.Equal(new[] { 1, 2 }, list.Seasons.ToArray());
            Assert.Equal(2, list.Season);
            Assert.Equal(Show + ":2:3", list.Primary.VideoId);
            Assert.Equal(1_500_000, list.Primary.ResumeMs);
            Assert.Equal(5, list.Episodes.Count);
            var down = list.Episodes[2];
            Assert.True(down.IsPrimary);
            Assert.Equal(1_320_000, down.RemainingMs);
        }

        [Fact]
        public async Task Each_episode_says_where_the_viewer_is()
        {
            var list = await FromTv();
            var today = Now.UtcDateTime;
            Assert.Equal(new[] { "Watched", "24 Jul 2025", "Resume · 22m left", "New · Friday", "Coming Fri" },
                list.Episodes.Select(e => e.StatusText(today)).ToArray());
            Assert.Equal(new[] { "1. Seven Thirty-Seven", "Episode 2", "3. Down" }, list.Episodes.Take(3).Select(e => e.Heading).ToArray());
        }

        [Fact]
        public async Task Playing_the_resume_episode_lets_the_TV_resume_and_any_other_starts_over()
        {
            var list = await FromTv();
            var resume = list.Episodes[2].ToPlay(list);
            Assert.Equal(Show, resume.Query);
            Assert.Equal(2, resume.Season);
            Assert.Equal(3, resume.Episode);
            Assert.Null(resume.PositionSeconds);
            var other = list.Episodes[0].ToPlay(list);
            Assert.Equal(0, other.PositionSeconds);
        }

        [Fact]
        public async Task Another_season_is_listed_on_request()
        {
            var list = await FromTv(season: 1);
            Assert.Equal(1, list.Season);
            Assert.Equal("1. Pilot", list.Episodes.Single().Heading);
            Assert.Equal("Season 1", EpisodeList.SeasonName(1));
            Assert.Equal("Specials", EpisodeList.SeasonName(0));
        }
    }
}
