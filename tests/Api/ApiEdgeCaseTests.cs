using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Ru7100.Core;
using Ru7100.Core.Account;
using Ru7100.Core.Addons;
using Ru7100.Core.Api;
using Ru7100.Core.Tests.Account;
using Xunit;

namespace Ru7100.Tests.Api
{
    public class ApiEdgeCaseTests
    {
        [Theory]
        [InlineData("Dark season 99999999999 episode 1")]
        [InlineData("Dark season 1 episode 99999999999")]
        [InlineData("Dark season ٣ episode ٤")]   // non-ASCII digits
        public void HugeOrForeignEpisodeNumbersAreNotAnEpisode(string query)
        {
            var parsed = TitleResolver.ParseEpisode(query);
            Assert.Null(parsed.Season);
            Assert.Null(parsed.Episode);
            Assert.Equal(query, parsed.Query);
            var catalog = StremioCatalog.ParseEpisode(query);
            Assert.Null(catalog.Season);
            Assert.Null(catalog.Episode);
        }

        [Fact]
        public async Task AHugeEpisodeNumberIsNotAServerError()
        {
            var fixture = new ApiFixture();
            var response = await fixture.Run("playback.play", "{\"query\":\"Breaking Bad season 99999999999 episode 1\"}", new[] { ApiScopes.Playback });
            Assert.NotEqual(500, response.StatusCode);
        }

        [Fact]
        public async Task LinkCompleteUsesTheLinkTheTvStarted()
        {
            // The sign-in screen (not the API) began the link, or the app restarted since link_begin: the account kept the
            // pending code, so link_complete without a code still finishes it.
            var server = new FakeStremioServer();
            server.Handler
                .On(HttpMethod.Get, FakeStremioServer.Link + "/create?type=Create", r => FixtureHandler.Json(new { result = new { code = "ABCD", link = "https://link.stremio.com/?code=ABCD" } }))
                .On(HttpMethod.Get, FakeStremioServer.Link + "/read?type=Read&code=ABCD", r => FixtureHandler.Json(new { result = new { success = true, result = new { authKey = "key-1" } } }));
            var store = new MemoryStore();
            var account = new StremioAccount(server.Client(), store);
            await account.BeginLinkAsync(CancellationToken.None);
            var router = new ApiRouter(new ApiServices { Account = account, Store = store });
            var response = await router.ExecuteAsync("account.link_complete", new JObject(), ApiFixture.AdminKey, CancellationToken.None);
            Assert.Equal(200, response.StatusCode);
            Assert.True((bool)response.Body["result"]["authenticated"]);
            Assert.True(account.IsSignedIn);

            // Nothing pending anywhere: still a missing-argument answer.
            var none = new ApiRouter(new ApiServices { Account = new StremioAccount(server.Client(), new MemoryStore()) });
            var missing = await none.ExecuteAsync("account.link_complete", new JObject(), ApiFixture.AdminKey, CancellationToken.None);
            Assert.Equal(400, missing.StatusCode);
            Assert.Equal("missing_argument", (string)missing.Body["error"]["code"]);
        }

        [Fact]
        public async Task ANewFeedFromTheApiRefreshesTheTvRows()
        {
            var fixture = new ApiFixture();
            var notified = 0;
            var router = new ApiRouter(new ApiServices
            {
                Recommendations = fixture.Recommendations,
                RecommendationsChanged = () => Interlocked.Increment(ref notified),
            });
            var args = (JObject)ApiJson.Parse("{\"rows\":[{\"id\":\"for-you\",\"title\":\"For You\",\"items\":[{\"id\":\"tt0903747\",\"type\":\"series\",\"name\":\"Breaking Bad\"}]}]}");
            var response = await router.ExecuteAsync("recommendations.set", args, new[] { ApiScopes.Recommendations }, CancellationToken.None);
            Assert.Equal(200, response.StatusCode);
            Assert.Equal(1, notified);
        }
    }
}
