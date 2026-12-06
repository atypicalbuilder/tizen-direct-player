using System;
using System.Collections;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Ru7100.Core.Trailers;
using Xunit;

namespace Ru7100.Tests.Trailers
{
    /// Regressions from the 2026-11-30 review.
    public class TrailerFixTests
    {
        private sealed class Handler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> answer;
            public int Calls;
            public Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> answer) { this.answer = answer; }
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                Interlocked.Increment(ref Calls);
                return answer(request);
            }
        }

        /// Every focused title added an IMDb cache entry and none was ever dropped.
        [Fact]
        public async Task TheImdbCacheStaysBounded()
        {
            var now = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
            var handler = new Handler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"data\":{\"title\":{\"primaryVideos\":{\"edges\":[]}}}}"),
            }));
            var resolver = new ImdbTrailerResolver(handler, () => now);
            for (var i = 0; i < 300; i++)
            {
                now = now.AddSeconds(1);
                await resolver.ResolveAsync("tt" + i.ToString("0000000"), CancellationToken.None);
            }
            var cache = (ICollection)typeof(ImdbTrailerResolver).GetField("cache", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(resolver);
            Assert.InRange(cache.Count, 1, 64);
            // The newest entries are the ones kept: no new request for the last title.
            var calls = handler.Calls;
            await resolver.ResolveAsync("tt0000299", CancellationToken.None);
            Assert.Equal(calls, handler.Calls);
        }
    }
}
