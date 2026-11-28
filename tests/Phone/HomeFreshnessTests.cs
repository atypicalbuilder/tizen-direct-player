// When the phone refetches Home so Continue watching shows what was watched on the TV (phone/Client/HomeFreshness.cs).
using System;
using Direct.Phone.Client;
using Xunit;

namespace Ru7100.Tests.Phone
{
    public sealed class HomeFreshnessTests
    {
        private static TvSession Episode(int e) => new TvSession { Id = "tt14688458", Season = 2, Episode = e };

        [Fact]
        public void Stopping_or_moving_to_the_next_episode_refetches()
        {
            var playing = HomeFreshness.SessionKey(Episode(3));
            Assert.True(HomeFreshness.SessionMovedOn(playing, null));
            Assert.True(HomeFreshness.SessionMovedOn(playing, HomeFreshness.SessionKey(Episode(4))));
        }

        [Fact]
        public void The_same_session_or_none_before_does_not()
        {
            var playing = HomeFreshness.SessionKey(Episode(3));
            Assert.False(HomeFreshness.SessionMovedOn(playing, HomeFreshness.SessionKey(Episode(3))));
            Assert.False(HomeFreshness.SessionMovedOn(null, playing));
            Assert.False(HomeFreshness.SessionMovedOn(null, null));
        }

        [Fact]
        public void A_snapshot_goes_stale_after_a_minute()
        {
            var at = new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);
            Assert.False(HomeFreshness.IsStale(at, at.AddSeconds(59)));
            Assert.True(HomeFreshness.IsStale(at, at.AddSeconds(61)));
        }
    }
}
