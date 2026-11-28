using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Ru7100.Core.Api;
using Ru7100.Core.Net;
using Xunit;

namespace Ru7100.Tests.Api
{
    /// The phone's LAN listener (docs/phone-api.md, sections 1-3): lan keys only, an unsigned GET /hello, and the agent
    /// API's loopback listener left as it was. Tests bind 127.0.0.1 on a free port, never 45552 or every interface.
    public sealed class LanListenerTests : IDisposable
    {
        private static readonly byte[] AgentSecret = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        private static readonly byte[] PhoneSecret = Enumerable.Range(100, 32).Select(i => (byte)i).ToArray();
        private readonly ApiKey[] keys =
        {
            new ApiKey("agent", AgentSecret, new[] { ApiScopes.Playback, ApiScopes.Library }),
            new ApiKey("phone-owner", PhoneSecret, new[] { ApiScopes.Playback, ApiScopes.Library }, lan: true),
        };
        private readonly HttpClient client = new HttpClient(new HttpClientHandler { UseProxy = false });
        private readonly ApiHttpServer lan;
        private readonly ApiHttpServer loopback;
        private readonly string lanUrl;
        private readonly string loopbackUrl;

        public LanListenerTests()
        {
            var router = new ApiFixture().Router;
            lanUrl = "http://127.0.0.1:" + FreePort();
            loopbackUrl = "http://127.0.0.1:" + FreePort();
            lan = ApiHttpServer.ForLan(router, keys, () => LanHello.Create(LanHello.Android, "0.2.0", "Living room TV", null), new[] { lanUrl + "/" });
            lan.Start();
            loopback = new ApiHttpServer(router, new ApiAuthenticator(keys), new[] { loopbackUrl + "/" });
            loopback.Start();
        }

        public void Dispose()
        {
            lan.Dispose();
            loopback.Dispose();
            client.Dispose();
        }

        private static int FreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        private async Task<(int Status, JObject Body)> Signed(string baseUrl, string keyId, byte[] secret, HttpMethod method, string path, string body)
        {
            var bytes = body == null ? new byte[0] : Encoding.UTF8.GetBytes(body);
            var time = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
            var nonce = Guid.NewGuid().ToString("N");
            var message = new HttpRequestMessage(method, baseUrl + path);
            if (body != null) message.Content = new ByteArrayContent(bytes);
            message.Headers.Add(ApiHeaders.Key, keyId);
            message.Headers.Add(ApiHeaders.Time, time);
            message.Headers.Add(ApiHeaders.Nonce, nonce);
            message.Headers.Add(ApiHeaders.Signature, ApiAuthenticator.Sign(secret, method.Method, path, time, nonce, bytes));
            using (var response = await client.SendAsync(message))
                return ((int)response.StatusCode, JObject.Parse(await response.Content.ReadAsStringAsync()));
        }

        [Fact]
        public async Task HelloAnswersUnsignedWithTheContractFields()
        {
            using (var response = await client.GetAsync(lanUrl + "/hello"))
            {
                Assert.Equal(200, (int)response.StatusCode);
                Assert.Equal("application/json; charset=utf-8", response.Content.Headers.ContentType.ToString());
                var body = JObject.Parse(await response.Content.ReadAsStringAsync());
                Assert.Equal(new[] { "app", "apiVersion", "version", "platform", "name", "mac" }, body.Properties().Select(p => p.Name).ToArray());
                Assert.Equal("direct", (string)body["app"]);
                Assert.Equal(1, (int)body["apiVersion"]);
                Assert.Equal("0.2.0", (string)body["version"]);
                Assert.Equal("android", (string)body["platform"]);
                Assert.Equal("Living room TV", (string)body["name"]);
                Assert.Equal(JTokenType.Null, body["mac"].Type);   // written out as null, not left out
            }
        }

        [Fact]
        public async Task LanKeyIsAcceptedAndOtherKeysGet401()
        {
            var phone = await Signed(lanUrl, "phone-owner", PhoneSecret, HttpMethod.Get, "/api/status", null);
            Assert.Equal(200, phone.Status);
            Assert.True((bool)phone.Body["ok"]);
            var command = await Signed(lanUrl, "phone-owner", PhoneSecret, HttpMethod.Post, "/api", "{\"command\":\"library.search\",\"args\":{\"query\":\"Sintel\"}}");
            Assert.Equal(200, command.Status);

            var agent = await Signed(lanUrl, "agent", AgentSecret, HttpMethod.Get, "/api/status", null);
            Assert.Equal(401, agent.Status);
            Assert.Equal("unauthorized", (string)agent.Body["error"]["code"]);
            using (var unsigned = await client.PostAsync(lanUrl + "/api", new StringContent("{\"command\":\"status\"}")))
                Assert.Equal(401, (int)unsigned.StatusCode);
        }

        [Fact]
        public async Task LoopbackKeepsAcceptingEveryKeyAndHasNoHello()
        {
            Assert.Equal(200, (await Signed(loopbackUrl, "agent", AgentSecret, HttpMethod.Get, "/api/status", null)).Status);
            Assert.Equal(200, (await Signed(loopbackUrl, "phone-owner", PhoneSecret, HttpMethod.Get, "/api/status", null)).Status);
            using (var response = await client.GetAsync(loopbackUrl + "/hello"))
            {
                Assert.Equal(404, (int)response.StatusCode);
                Assert.Equal("not_found", (string)JObject.Parse(await response.Content.ReadAsStringAsync())["error"]["code"]);
            }
        }

        [Fact]
        public void LanPrefixListensOnEveryInterface()
        {
            var endpoint = MiniHttpServer.FromPrefix(ApiHttpServer.LanPrefix).Single();
            Assert.Equal(new IPEndPoint(IPAddress.Any, 45552), endpoint.Item1);
        }

        [Fact]
        public void KeyFileCarriesTheLanFlag()
        {
            var secret = Convert.ToBase64String(PhoneSecret);
            var parsed = ApiKey.ParseKeyFile("{\"keys\":[{\"id\":\"agent\",\"secret\":\"" + secret + "\",\"scopes\":[\"admin\"]}," +
                "{\"id\":\"phone-owner\",\"secret\":\"" + secret + "\",\"scopes\":[\"playback\",\"library\"],\"lan\":true}," +
                "{\"id\":\"mcp\",\"secret\":\"" + secret + "\",\"scopes\":[\"playback\"],\"lan\":false}]}");
            Assert.Equal(new[] { false, true, false }, parsed.Select(k => k.Lan).ToArray());
        }

        [Fact]
        public void LanKeyWithAdminIsRejectedWhenParsed()
        {
            var secret = Convert.ToBase64String(PhoneSecret);
            Assert.Throws<ArgumentException>(() => ApiKey.ParseKeyFile(
                "{\"keys\":[{\"id\":\"phone\",\"secret\":\"" + secret + "\",\"scopes\":[\"playback\",\"admin\"],\"lan\":true}]}"));
            Assert.Throws<FormatException>(() => ApiKey.ParseKeyFile(
                "{\"keys\":[{\"id\":\"phone\",\"secret\":\"" + secret + "\",\"scopes\":[\"playback\"],\"lan\":\"yes\"}]}"));
            Assert.Throws<ArgumentException>(() => new ApiKey("phone", PhoneSecret, new[] { ApiScopes.Admin }, lan: true));
        }

        [Fact]
        public void MacIsFormattedOrNull()
        {
            Assert.Equal("AA:BB:CC:00:11:22", LanHello.FormatMac(new byte[] { 0xAA, 0xBB, 0xCC, 0x00, 0x11, 0x22 }));
            Assert.Null(LanHello.FormatMac(new byte[6]));
            Assert.Null(LanHello.FormatMac(new byte[] { 0x02, 0, 0, 0, 0, 0 }));   // Android's placeholder
            Assert.Null(LanHello.FormatMac(new byte[] { 1, 2, 3 }));
            Assert.Null(LanHello.FormatMac(null));
            var mac = LanHello.ReadMac();   // whatever this machine has, it never throws
            Assert.True(mac == null || mac.Length == 17);
            Assert.Equal("TV", LanHello.Create(LanHello.Tizen, null, " ", null).Name);
        }
    }
}
