using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Ru7100.Core;
using Ru7100.Core.Account;
using Ru7100.Core.App;
using Ru7100.Core.Playback;
using Ru7100.Core.Ui;
using Ru7100.Tests.Playback;
using Xunit;
using Fixture = Ru7100.Core.Tests.Account.FixtureHandler;
using ApiFakeAddons = Ru7100.Fakes.FakeAddonRegistry;

namespace Ru7100.Tests.App
{
    public class AppHostStartupTests
    {
        /// Holds every source lookup until released, so a play stays in its "resolving" phase.
        private sealed class HeldResolver : ISourceResolver
        {
            public readonly TaskCompletionSource<bool> Release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            public readonly TaskCompletionSource<bool> Asked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            public async Task<IReadOnlyList<StreamCandidate>> GetRankedAsync(MediaType type, string videoId, SourceOptions options, CancellationToken token)
            {
                Asked.TrySetResult(true);
                await Task.WhenAny(Release.Task, Task.Delay(Timeout.Infinite, token));
                return Array.Empty<StreamCandidate>();
            }

            public Task<IReadOnlyList<SubtitleCandidate>> GetSubtitlesAsync(MediaType type, string videoId, StreamCandidate source, CancellationToken token) =>
                Task.FromResult<IReadOnlyList<SubtitleCandidate>>(Array.Empty<SubtitleCandidate>());
        }

        [Fact]
        public async Task DiscoveryWaitsWhilePlaybackIsStillStarting()
        {
            var catalog = new FakeCatalog();
            var show = FakeCatalog.Series("tt0903747", "Breaking Bad", 1, 3);
            catalog.Metas[show.Summary.Id] = show;
            var resolver = new HeldResolver();
            var clock = new ManualClock();
            using (var app = new AppHost(new AppPlatform
            {
                Store = new MemoryStore(), Player = new FakePlayer(), Opener = new FakeOpener(clock), Clock = clock,
                Catalog = catalog, Sources = resolver, Library = new FakeLibrary(), Account = new Ru7100.Fakes.FakeAccount(), Addons = new ApiFakeAddons(),
                Progress = new FakeProgress(), Subtitles = new FakeSubtitleLoader(), CatalogRows = new StaticCatalogRows(Array.Empty<CatalogRowSpec>()),
                PlaybackOptions = new PlaybackOptions { AutoMonitor = false }, Discovery = true,
            }))
            {
                Assert.False(app.DiscoveryEngine.Busy());
                var play = app.Router.ExecuteAsync("playback.play", JObject.FromObject(new { query = "tt0903747", season = 1, episode = 1 }),
                    new[] { Ru7100.Core.Api.ApiScopes.Admin }, CancellationToken.None);
                Assert.True(await Task.WhenAny(resolver.Asked.Task, Task.Delay(5000)) == resolver.Asked.Task);
                Assert.True(app.DiscoveryEngine.Busy());   // a start in progress: discovery keeps off the network
                resolver.Release.SetResult(true);
                await play;
            }
        }

        [Fact]
        public async Task ATraktStopQueuedOfflineIsSentAtLaunch()
        {
            // The last session ended offline: its Trakt "stop" waits in the outbox. Nothing plays after the next launch.
            var store = new MemoryStore();
            store.Values[AccountKeys.TraktCredentials] = "{\"client_id\":\"cid\",\"client_secret\":\"secret\"}";
            store.Values[AccountKeys.TraktToken] = "{\"access_token\":\"at\",\"refresh_token\":\"rt\",\"created_at\":1795000000,\"expires_in\":7776000}";
            store.Values[AccountKeys.TraktOutbox] = "[{\"action\":\"stop\",\"at\":\"2026-11-17T20:00:00.000Z\",\"progress\":100,\"type\":\"movie\",\"imdb\":\"tt0133093\",\"title\":\"The Matrix\",\"season\":0,\"episode\":0}]";
            var http = new Fixture();
            var stops = 0;
            http.On(HttpMethod.Post, "https://api.trakt.tv/scrobble/stop", r =>
            {
                Interlocked.Increment(ref stops);
                return Fixture.Json(new { id = 1 }, System.Net.HttpStatusCode.Created);
            });
            var clock = new ManualClock();
            using (var app = new AppHost(new AppPlatform
            {
                Store = store, Player = new FakePlayer(), Opener = new FakeOpener(clock), Clock = clock, Http = http,
                Catalog = new FakeCatalog(), Sources = new FakeResolver(), Addons = new ApiFakeAddons(),   // the real Stremio account and library: signed out
                Subtitles = new FakeSubtitleLoader(), CatalogRows = new StaticCatalogRows(Array.Empty<CatalogRowSpec>()),
                PlaybackOptions = new PlaybackOptions { AutoMonitor = false },
            }))
            {
                await app.InitializeAsync(CancellationToken.None);
                for (var i = 0; i < 200 && Volatile.Read(ref stops) == 0; i++) await Task.Delay(10);
                Assert.Equal(1, Volatile.Read(ref stops));
            }
        }
    }
}
