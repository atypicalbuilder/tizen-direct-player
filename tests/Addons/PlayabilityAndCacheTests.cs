using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Ru7100.Core;
using Ru7100.Core.Addons;
using Ru7100.Core.Discovery;
using Xunit;

namespace Ru7100.Core.Tests.Addons
{
    public class PlayabilityAndCacheTests
    {
        private const string Torrentio = "https://torrentio.strem.fun/manifest.json";
        private const string Other = "https://other.example/manifest.json";
        private const string Movie = "tt0133093";

        private static AddonDescriptor Stream(string id, string url) =>
            new AddonDescriptor { Id = id, Name = id, TransportUrl = url, Resources = new[] { "stream" }, Types = new[] { "movie", "series" } };

        private static (SourceResolver Resolver, AddonRegistry Registry, FixtureHandler Handler) Create(params AddonDescriptor[] addons)
        {
            var handler = new FixtureHandler();
            var http = Fixtures.Http(handler);
            Func<CancellationToken, Task<IReadOnlyList<AddonDescriptor>>> account = null;
            if (addons.Length > 0) account = token => Task.FromResult<IReadOnlyList<AddonDescriptor>>(addons);
            var registry = new AddonRegistry(new MemoryStore(), http, account, new FakeClock().Func);
            return (new SourceResolver(registry, http, new FakeClock().Func), registry, handler);
        }

        private static string StreamUrl(string manifest, string id) => Uri.UnescapeDataString(AddonUrls.Resource(manifest, "stream", "movie", id));

        private static readonly string Playable = Fixtures.StreamsJson(Fixtures.StreamJson("The.Matrix.1999.1080p.BluRay.x264-GRP", "Torrentio\n1080p"));
        private const string NoStreams = "{\"streams\":[]}";

        private static Task<bool?> Check(SourceResolver resolver) =>
            resolver.CheckPlayableAsync(MediaType.Movie, Movie, new SourceOptions(), CancellationToken.None);

        [Fact]
        public async Task PlayableOnlyWhenEveryStreamAddonAnswered()
        {
            var (resolver, _, handler) = Create();   // nothing installed: the default Torrentio answers
            handler.Json(StreamUrl(Torrentio, Movie), Playable);
            Assert.True(await Check(resolver));

            (resolver, _, handler) = Create();
            handler.Json(StreamUrl(Torrentio, Movie), NoStreams);
            Assert.False(await Check(resolver));   // asked and answered: nothing

            (resolver, _, handler) = Create();
            handler.Status(StreamUrl(Torrentio, Movie), HttpStatusCode.ServiceUnavailable);
            Assert.Null(await Check(resolver));    // outage: cannot tell

            (resolver, _, handler) = Create();
            handler.Status(StreamUrl(Torrentio, Movie), (HttpStatusCode)429);
            Assert.Null(await Check(resolver));    // rate limited: cannot tell

            (resolver, _, handler) = Create(Stream("torrentio", Torrentio), Stream("other", Other));
            handler.Status(StreamUrl(Torrentio, Movie), HttpStatusCode.ServiceUnavailable);
            handler.Json(StreamUrl(Other, Movie), NoStreams);
            Assert.Null(await Check(resolver));    // the main add-on was down; the other one's empty answer does not settle it
            Assert.Null(await Check(resolver));    // also from the cached (empty) discovery
        }

        [Fact]
        public async Task DiscoveryChecksUseTheDefaultStreamAddonWhenNothingIsInstalled()
        {
            // Signed out, nothing installed: the built-in Torrentio still answers playability.
            var (resolver, registry, handler) = Create();
            handler.Json(StreamUrl(Torrentio, Movie), NoStreams);
            var inputs = AppDiscoveryInputs.Create(null, null, null, resolver, registry);
            var facts = new TitleFacts { Id = Movie, Type = TitleTypes.Movie, Name = "The Matrix" };
            Assert.False(await inputs.Playable(facts, Movie, CancellationToken.None));

            (resolver, registry, handler) = Create();
            handler.Status(StreamUrl(Torrentio, Movie), HttpStatusCode.BadGateway);
            inputs = AppDiscoveryInputs.Create(null, null, null, resolver, registry);
            Assert.Null(await inputs.Playable(facts, Movie, CancellationToken.None));   // an outage is never cached as unplayable
        }

        [Fact]
        public async Task ManyLookupsEvictTheOldestNotTheNewest()
        {
            var (resolver, _, handler) = Create();
            const int count = 300;
            for (var i = 0; i < count; i++)
            {
                var id = "tt" + (1000000 + i);
                handler.Json(StreamUrl(Torrentio, id), Playable);
                await resolver.GetRankedAsync(MediaType.Movie, id, new SourceOptions(), CancellationToken.None);
            }
            // Every lookup of the last couple of hundred is still cached: asking again sends nothing.
            for (var i = count - 200; i < count; i++)
            {
                var id = "tt" + (1000000 + i);
                await resolver.GetRankedAsync(MediaType.Movie, id, new SourceOptions(), CancellationToken.None);
                Assert.Equal(1, handler.CountOf(StreamUrl(Torrentio, id)));
            }
        }

        /// A store whose reads wait until released, so a read can be overtaken by a write.
        private sealed class HeldReadStore : IKeyValueStore
        {
            public readonly MemoryStore Inner = new MemoryStore();
            public TaskCompletionSource<bool> Release;
            public int Reads;

            public async Task<string> ReadAsync(string key, CancellationToken token)
            {
                var value = await Inner.ReadAsync(key, token);
                var release = Release;
                if (Interlocked.Increment(ref Reads) == 1 && release != null) await release.Task;
                return value;
            }

            public Task WriteAsync(string key, string value, CancellationToken token) => Inner.WriteAsync(key, value, token);
        }

        [Fact]
        public async Task AnInstallIsNotLostToALoadThatStartedBeforeIt()
        {
            var handler = new FixtureHandler().Fixture("https://torrentio.strem.fun/manifest.json", "torrentio-manifest.json");
            var store = new HeldReadStore { Release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) };
            var registry = new AddonRegistry(store, Fixtures.Http(handler), null, new FakeClock().Func);
            var slowLoad = registry.GetInstalledAsync(CancellationToken.None);   // reads the (empty) list, then waits
            await registry.InstallAsync("https://torrentio.strem.fun", CancellationToken.None);
            store.Release.SetResult(true);
            await slowLoad;
            Assert.Single(await registry.GetInstalledAsync(CancellationToken.None));
        }
    }
}
