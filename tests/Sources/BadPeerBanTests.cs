using System;
using System.Net;
using Ru7100Probe;
using Xunit;

namespace Ru7100.Tests.Sources
{
    public class BadPeerBanTests
    {
        [Fact]
        public void APeerAheadOfEveryOtherIsBannedAtThreeRepeatedFailures()
        {
            // The bad peer is in every failed piece; the honest ones it shared pieces with drop back as theirs pass.
            var (chosen, length) = BadPeerBan.Choose(new[] { 1, 3, 2, 0 });
            Assert.Equal(new[] { 1 }, chosen);
            Assert.Equal(BadPeerBan.BanFor, length);

            Assert.Empty(BadPeerBan.Choose(new[] { 2, 1, 0 }).Indices);
        }

        [Fact]
        public void PeersThatCannotBeToldApartAreBannedOnlyLaterAndBriefly()
        {
            // One piece failing again and again from the same three peers, nothing else completing: all are equal.
            Assert.Empty(BadPeerBan.Choose(new[] { 3, 3, 3, 0 }).Indices);
            Assert.Empty(BadPeerBan.Choose(new[] { 4, 4, 1 }).Indices);

            var (chosen, length) = BadPeerBan.Choose(new[] { 5, 5, 1 });
            Assert.Equal(new[] { 0, 1 }, chosen);
            Assert.Equal(BadPeerBan.TiedBanFor, length);
        }

        [Fact]
        public void ABanEndsAfterItsLengthAndCoversTheMappedAddress()
        {
            long now = 0;
            var bans = new BadPeerBan(() => now);
            var address = IPAddress.Parse("192.0.2.7");
            bans.Ban(address, TimeSpan.FromMinutes(10));

            Assert.True(bans.IsBanned(address));
            Assert.True(bans.IsBanned(address.MapToIPv6()));
            Assert.True(bans.IsBanned(new Uri("ipv4://192.0.2.7:51413")));
            Assert.False(bans.IsBanned(IPAddress.Parse("192.0.2.8")));

            now += (long)TimeSpan.FromMinutes(10).TotalMilliseconds;
            Assert.False(bans.IsBanned(address));
        }

        [Fact]
        public void NoSecondBanFollowsWithinTheGrace()
        {
            // Pieces already under way with the banned peer's blocks still fail, against the peers that shared them.
            long now = 0;
            var bans = new BadPeerBan(() => now);
            Assert.True(bans.MayBan());
            bans.Ban(IPAddress.Parse("192.0.2.7"), BadPeerBan.BanFor);
            now += (long)BadPeerBan.BanGrace.TotalMilliseconds - 1;
            Assert.False(bans.MayBan());
            now += 1;
            Assert.True(bans.MayBan());
        }
    }
}
