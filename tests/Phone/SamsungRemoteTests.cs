// Opening Direct through Samsung's remote socket (phone/Client/TvWake.cs), against a local plain ws:// server that
// answers the way the RU7100 does (its REST launch answers 404 for apps installed outside the store).
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Direct.Phone.Client;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Ru7100.Tests.Phone
{
    public sealed class SamsungRemoteTests
    {
        [Fact]
        public void The_url_names_the_phone_and_carries_the_token_once_there_is_one()
        {
            var first = SamsungRemote.Url("192.0.2.40", null).ToString();
            Assert.Equal("wss://192.0.2.40:8002/api/v2/channels/samsung.remote.control?name=RGlyZWN0IFBob25l", first);
            Assert.EndsWith("&token=15275973", SamsungRemote.Url("192.0.2.40", "15275973").ToString());
        }

        [Fact]
        public void The_launch_is_a_deep_link_to_Direct()
        {
            var message = JObject.Parse(SamsungRemote.LaunchMessage(SamsungTv.AppId));
            Assert.Equal("ms.channel.emit", (string)message["method"]);
            Assert.Equal("ed.apps.launch", (string)message["params"]["event"]);
            Assert.Equal("host", (string)message["params"]["to"]);
            Assert.Equal("org.dudi.ru7100probe", (string)message["params"]["data"]["appId"]);
            Assert.Equal("DEEP_LINK", (string)message["params"]["data"]["action_type"]);
        }

        [Fact]
        public void Events_and_tokens_are_read_from_the_TV()
        {
            var connect = SamsungRemote.ParseEvent("{\"data\":{\"clients\":[],\"id\":\"x\",\"token\":\"15275973\"},\"event\":\"ms.channel.connect\"}");
            Assert.Equal(("ms.channel.connect", "15275973"), connect.Value);
            Assert.Equal(("ms.channel.unauthorized", (string)null), SamsungRemote.ParseEvent("{\"event\":\"ms.channel.unauthorized\"}").Value);
            Assert.Null(SamsungRemote.ParseEvent("not json"));
        }

        /// One-connection fake of the TV's socket: optionally sends an event, then records what the phone sends.
        private sealed class FakeSocketTv : IDisposable
        {
            private readonly HttpListener listener = new HttpListener();
            public readonly int Port;
            public readonly List<string> Received = new List<string>();
            public readonly List<string> Queries = new List<string>();
            public string Greeting;
            private readonly Task serving;

            public FakeSocketTv(string greeting)
            {
                Greeting = greeting;
                Port = FreePort();
                listener.Prefixes.Add("http://127.0.0.1:" + Port + "/");
                listener.Start();
                serving = Task.Run(ServeAsync);
            }

            private async Task ServeAsync()
            {
                try
                {
                    while (true)
                    {
                        var context = await listener.GetContextAsync();
                        lock (Queries) Queries.Add(context.Request.Url.Query);
                        var socket = (await context.AcceptWebSocketAsync(null)).WebSocket;
                        if (Greeting != null)
                            await socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(Greeting)), WebSocketMessageType.Text, true, CancellationToken.None);
                        var buffer = new byte[8192];
                        try
                        {
                            while (true)
                            {
                                var part = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None);
                                if (part.MessageType == WebSocketMessageType.Close)
                                {
                                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
                                    break;
                                }
                                lock (Received) Received.Add(Encoding.UTF8.GetString(buffer, 0, part.Count));
                            }
                        }
                        catch (WebSocketException) { }
                    }
                }
                catch (Exception) when (!listener.IsListening) { }
                catch (ObjectDisposedException) { }
                catch (HttpListenerException) { }
            }

            public SamsungTv Client() => new SamsungTv { RemoteUrl = (host, token) => SamsungRemote.Url("127.0.0.1", token, Port, "ws") };

            public void Dispose()
            {
                listener.Stop();
                listener.Close();
            }
        }

        private static int FreePort()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            return port;
        }

        [Fact]
        public async Task Once_the_TV_accepts_the_phone_it_sends_the_launch_and_keeps_the_token()
        {
            using (var tv = new FakeSocketTv("{\"data\":{\"clients\":[],\"id\":\"x\",\"token\":\"15275973\"},\"event\":\"ms.channel.connect\"}"))
            using (var samsung = tv.Client())
            {
                string issued = null;
                samsung.TokenIssued += t => issued = t;
                Assert.Equal(LaunchResult.Sent, await samsung.LaunchAsync("tv", TimeSpan.FromSeconds(5), CancellationToken.None));
                Assert.Equal("15275973", issued);
                Assert.Equal("15275973", samsung.Token);
                for (var i = 0; i < 50 && tv.Received.Count == 0; i++) await Task.Delay(20);
                lock (tv.Received) Assert.Contains("ed.apps.launch", Assert.Single(tv.Received));

                // The next connection presents the token, so the TV doesn't ask again.
                Assert.Equal(LaunchResult.Sent, await samsung.LaunchAsync("tv", TimeSpan.FromSeconds(5), CancellationToken.None));
                lock (tv.Queries) Assert.Contains("token=15275973", tv.Queries[1]);
            }
        }

        [Fact]
        public async Task A_phone_the_TV_refused_is_reported_as_denied()
        {
            using (var tv = new FakeSocketTv("{\"event\":\"ms.channel.unauthorized\"}"))
            using (var samsung = tv.Client())
            {
                Assert.Equal(LaunchResult.Denied, await samsung.LaunchAsync("tv", TimeSpan.FromSeconds(5), CancellationToken.None));
                lock (tv.Received) Assert.Empty(tv.Received);
            }
        }

        [Fact]
        public async Task No_answer_while_the_TV_asks_for_Allow_is_not_allowed()
        {
            using (var tv = new FakeSocketTv(null))
            using (var samsung = tv.Client())
            {
                Assert.Equal(LaunchResult.NotAllowed, await samsung.LaunchAsync("tv", TimeSpan.FromMilliseconds(300), CancellationToken.None));
                lock (tv.Received) Assert.Empty(tv.Received);
            }
        }

        [Fact]
        public async Task Nothing_listening_is_unreachable()
        {
            var port = FreePort();
            using (var samsung = new SamsungTv { RemoteUrl = (host, token) => SamsungRemote.Url("127.0.0.1", token, port, "ws") })
                Assert.Equal(LaunchResult.Unreachable, await samsung.LaunchAsync("tv", TimeSpan.FromSeconds(1), CancellationToken.None));
        }
    }
}
