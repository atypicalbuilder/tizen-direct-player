using System;
using System.Collections;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Ru7100.Core.Trailers;
using Ru7100.Core.Ui;
using Ru7100.Tests.Ui;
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

        private static HttpResponseMessage Trailer() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(@"{""data"":{""title"":{""primaryVideos"":{""edges"":[{""node"":{""id"":""vi1"",""playbackURLs"":[{""url"":""https://example.invalid/clip"",""videoMimeType"":""MP4"",""videoDefinition"":""DEF_1080p""}]}}]}}}}")
        };

        [Fact]
        public async Task CancelledViewerLeavesSharedLookupForOtherViewers()
        {
            var response = new TaskCompletionSource<HttpResponseMessage>();
            var handler = new Handler(_ => response.Task);
            var resolver = new ImdbTrailerResolver(handler);
            resolver.Warm("tt1234567");
            resolver.Warm("tt7654321");
            using var cancel = new CancellationTokenSource();
            var first = resolver.ResolveAsync("tt1234567", cancel.Token);
            var second = resolver.ResolveAsync("tt1234567", CancellationToken.None);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
            response.SetResult(Trailer());
            Assert.Equal(1080, (await second).Height);
            Assert.Equal(1, handler.Calls);
        }

        [Fact]
        public void HomeLooksUpOnlyAfterDwellAndStartsAReadyTrailerWithoutWaitingForExtras()
        {
            var h = LayoutGridTests.FullHome();
            var handler = new Handler(_ => Task.FromResult(Trailer()));
            var resolver = new ImdbTrailerResolver(handler);
            h.Shell.Services.HomeTrailers = resolver;
            h.Shell.Services.Extras = null;
            var home = new HomeViewModel();
            h.Shell.Start(home);
            h.Wait(2000);
            h.Shell.HandleKey(RemoteKey.Left);
            h.Wait(400);
            Assert.Equal(0, handler.Calls);
            h.Wait(100);
            Assert.True(SpinWait.SpinUntil(() => resolver.HasTrailer(home.FocusedTile.Id), 3000));
            Assert.Null(home.PoppedTile);
            h.Wait(700);
            Assert.NotNull(home.PoppedTile);
            Assert.DoesNotContain(UiLayout.Build(h.Shell).Nodes, n => n.Kind == UiNodeKind.Trailer);
            h.Wait(200);
            Assert.Contains(UiLayout.Build(h.Shell).Nodes, n => n.Kind == UiNodeKind.Trailer);
            h.Press(RemoteKey.Right);
            Assert.DoesNotContain(UiLayout.Build(h.Shell).Nodes, n => n.Kind == UiNodeKind.Trailer);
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
