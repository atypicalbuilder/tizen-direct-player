using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ru7100.Core;
using Ru7100.Core.Playback;
using Xunit;

namespace Ru7100.Tests.Playback
{
    /// F11 on a start: an ambiguous animation found to be anime by its streams is ranked, and its tracks picked, by the
    /// anime rules (Japanese audio), the same way the source list and the preload see it.
    public class AnimeStartTests
    {
        private static readonly CancellationToken None = CancellationToken.None;

        /// Ranks like SourceResolver would for a title: anime when the title says so or a stream has Japanese audio.
        private sealed class TitleResolver : ISourceResolver, ITitleSourceResolver
        {
            public bool FindsJapaneseAudio = true;
            public readonly List<MetaDetail> Titles = new List<MetaDetail>();
            public int PlainCalls;

            public Task<IReadOnlyList<StreamCandidate>> GetRankedAsync(MediaType type, string videoId, SourceOptions options, CancellationToken token)
            {
                Interlocked.Increment(ref PlainCalls);
                return Task.FromResult<IReadOnlyList<StreamCandidate>>(new[] { Harness.Torrent("A-" + videoId, tier: 5) });
            }

            public Task<RankedSources> GetRankedForTitleAsync(MetaDetail meta, string videoId, SourceOptions options, CancellationToken token)
            {
                lock (Titles)
                    Titles.Add(meta);
                return Task.FromResult(new RankedSources
                {
                    Candidates = new[] { Harness.Torrent("A-" + videoId, tier: 5) },
                    Anime = options.IsAnime || FindsJapaneseAudio,
                });
            }

            public Task<IReadOnlyList<SubtitleCandidate>> GetSubtitlesAsync(MediaType type, string videoId, StreamCandidate source, CancellationToken token) =>
                Task.FromResult<IReadOnlyList<SubtitleCandidate>>(Array.Empty<SubtitleCandidate>());
        }

        private static async Task<(PlaybackSession Session, TitleResolver Resolver, FakePlayer Player)> StartAsync(Harness h, TitleResolver resolver)
        {
            // Animation with no country: ambiguous (F11).
            h.Catalog.Metas["tt300"] = FakeCatalog.Series("tt300", "Ambiguous", 1, 3, genre: "Animation", country: "");
            h.Player.AudioFor = _ => new[] { new TrackInfo { Index = 0, Language = "eng" }, new TrackInfo { Index = 1, Language = "jpn" } };
            var session = new PlaybackSession(new PlaybackServices
            {
                Catalog = h.Catalog, Library = h.Library, Resolver = resolver, Opener = h.Opener, Player = h.Player, Progress = h.Progress,
                Store = h.Store, Clock = h.Clock, Subtitles = h.Subtitles,
            }, h.Options);
            h.Session = session;
            await session.InitializeAsync(None);
            return (session, resolver, h.Player);
        }

        [Fact]
        public async Task AnAmbiguousAnimationFoundToBeAnimePlaysItsJapaneseAudio()
        {
            using (var h = new Harness())
            {
                var (session, resolver, player) = await StartAsync(h, new TitleResolver());
                var result = await session.PlayAsync(new PlayRequest { MetaId = "tt300", Season = 1, Episode = 1 }, None);
                Assert.Equal(PlayStatus.Playing, result.Status);
                Assert.Equal("tt300", resolver.Titles.Single().Summary.Id);   // ranked with its metadata
                Assert.Equal(0, resolver.PlainCalls);
                Assert.Equal(1, player.SelectedAudio);   // jpn, by the anime track rules
            }
        }

        [Fact]
        public async Task SwitchingSourcesKeepsTheAnimeAudioRulesDiscoveredAtStartup()
        {
            using var h = new Harness();
            var (session, _, player) = await StartAsync(h, new TitleResolver());
            await session.PlayAsync(new PlayRequest { MetaId = "tt300", Season = 1, Episode = 1 }, None);
            Assert.Equal(1, player.SelectedAudio);
            var result = await session.SwitchSourceAsync(Harness.Torrent("other", tier: 5), None);
            Assert.Equal(PlayStatus.Playing, result.Status);
            Assert.Equal(1, player.SelectedAudio);
        }

        [Fact]
        public async Task AnAmbiguousAnimationWithoutJapaneseAudioKeepsTheGeneralRules()
        {
            using (var h = new Harness())
            {
                var (session, _, player) = await StartAsync(h, new TitleResolver { FindsJapaneseAudio = false });
                var result = await session.PlayAsync(new PlayRequest { MetaId = "tt300", Season = 1, Episode = 1 }, None);
                Assert.Equal(PlayStatus.Playing, result.Status);
                Assert.NotEqual(1, player.SelectedAudio);   // English audio stays
            }
        }

        [Fact]
        public async Task ThePreloadRanksWithTheTitleToo()
        {
            using (var h = new Harness())
            {
                var (session, resolver, _) = await StartAsync(h, new TitleResolver());
                session.Preload(MediaType.Series, "tt300", "tt300:1:2");
                await session.PendingPreload;
                Assert.Equal("tt300", resolver.Titles.Single().Summary.Id);
                Assert.Equal(0, resolver.PlainCalls);
            }
        }
    }
}
