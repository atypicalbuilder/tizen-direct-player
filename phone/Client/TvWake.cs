// Waking the TV and opening Direct (docs/phone-api.md, section 5): Wake-on-LAN, Samsung's own TV API on port 8001 to
// see that it is on, then Samsung's remote socket on port 8002 to open Direct.
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Ru7100.Core.Api;

namespace Direct.Phone.Client
{
    public static class WakeOnLan
    {
        public static readonly int[] Ports = { 9, 7 };

        /// The magic packet: 6 x FF, then the MAC 16 times (102 bytes). Null for a bad MAC.
        public static byte[] MagicPacket(string mac)
        {
            var address = MacAddress.Parse(mac);
            if (address == null) return null;
            var packet = new byte[6 + 16 * 6];
            for (var i = 0; i < 6; i++) packet[i] = 0xFF;
            for (var i = 0; i < 16; i++) Buffer.BlockCopy(address, 0, packet, 6 + i * 6, 6);
            return packet;
        }

        /// Where the packet goes: the broadcast address and the TV's last address, on ports 9 and 7.
        public static IReadOnlyList<IPEndPoint> Targets(string lastHost)
        {
            var list = new List<IPEndPoint>();
            IPAddress last;
            foreach (var port in Ports)
            {
                list.Add(new IPEndPoint(IPAddress.Broadcast, port));
                if (!string.IsNullOrEmpty(lastHost) && IPAddress.TryParse(lastHost, out last) && last.AddressFamily == AddressFamily.InterNetwork)
                    list.Add(new IPEndPoint(last, port));
            }
            return list;
        }

        /// Sends the packet to every target; returns how many sends went out.
        public static int Send(string mac, string lastHost)
        {
            var packet = MagicPacket(mac);
            if (packet == null) return 0;
            var sent = 0;
            using (var udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true })
                foreach (var target in Targets(lastHost))
                {
                    try { udp.Send(packet, packet.Length, target); sent++; }
                    catch (Exception) { }
                }
            return sent;
        }
    }

    /// What Samsung's `GET http://<tv>:8001/api/v2/` says about the TV.
    public sealed class SamsungInfo
    {
        public string Mac { get; set; }
        public string PowerState { get; set; }    // "on", "standby", or null on models that don't say
        public string Model { get; set; }
        /// The TV's own name ("[TV] Living room" becomes "Living room"); null when it gives none.
        public string Name { get; set; }
        public bool IsOn => PowerState == null || string.Equals(PowerState, "on", StringComparison.OrdinalIgnoreCase);

        public static SamsungInfo Parse(string json)
        {
            JObject root;
            try { root = ApiJson.Parse(json ?? "") as JObject; }
            catch (Exception) { return null; }
            var device = root?["device"] as JObject;
            if (device == null) return null;
            return new SamsungInfo
            {
                Mac = MacAddress.Normalize(TvPlayback.Text(device["wifiMac"])),
                PowerState = TvPlayback.Text(device["PowerState"]),
                Model = TvPlayback.Text(device["modelName"]),
                Name = CleanName(TvPlayback.Text(device["name"]) ?? TvPlayback.Text(root["name"])),
            };
        }

        public static string CleanName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            name = name.Trim();
            if (name.StartsWith("[TV]", StringComparison.OrdinalIgnoreCase)) name = name.Substring(4).Trim();
            return name.Length == 0 ? null : name;
        }
    }

    /// How opening Direct through Samsung's remote socket went.
    public enum LaunchResult
    {
        /// The TV took the launch command.
        Sent,
        /// The remote socket isn't up yet (the TV is still starting, or it's off).
        Unreachable,
        /// The TV never accepted the phone: nobody chose Allow on the TV in time.
        NotAllowed,
        /// The TV refused the phone (it was denied in the TV's device list).
        Denied,
    }

    /// Samsung's remote-control socket (wss://<tv>:8002/api/v2/channels/samsung.remote.control). The REST launch
    /// (`POST :8001/api/v2/applications/<id>`) answers 404 for apps installed outside the store, so Direct is opened
    /// with the socket's `ed.apps.launch`. The first connection makes the TV ask "Allow"; the token it then issues is
    /// kept so later connections go straight through.
    public static class SamsungRemote
    {
        public const int Port = 8002;
        /// The name the TV shows in its prompt and in Device Connection Manager.
        public const string ClientName = "Direct Phone";

        public static Uri Url(string host, string token, int port = Port, string scheme = "wss")
        {
            var name = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(ClientName));
            var url = scheme + "://" + host + ":" + port + "/api/v2/channels/samsung.remote.control?name=" + Uri.EscapeDataString(name);
            if (!string.IsNullOrEmpty(token)) url += "&token=" + Uri.EscapeDataString(token);
            return new Uri(url);
        }

        /// The launch command. DEEP_LINK is the action Samsung uses for app_type 2, which is how the TV lists Direct.
        public static string LaunchMessage(string appId) => new JObject
        {
            ["method"] = "ms.channel.emit",
            ["params"] = new JObject
            {
                ["event"] = "ed.apps.launch",
                ["to"] = "host",
                ["data"] = new JObject { ["appId"] = appId, ["action_type"] = "DEEP_LINK" },
            },
        }.ToString(Newtonsoft.Json.Formatting.None);

        /// A remote key, as the TV's own remote sends it (KEY_VOLUP, KEY_VOLDOWN, KEY_MUTE, ...). cmd is "Click" for a
        /// tap, or "Press" then "Release" for a held key, which the TV repeats at its own pace like a held remote button.
        public static string KeyMessage(string key, string cmd = "Click") => new JObject
        {
            ["method"] = "ms.remote.control",
            ["params"] = new JObject
            {
                ["Cmd"] = cmd,
                ["DataOfCmd"] = key,
                ["Option"] = "false",
                ["TypeOfRemote"] = "SendRemoteKey",
            },
        }.ToString(Newtonsoft.Json.Formatting.None);

        /// The event name and, on ms.channel.connect, the token (null when the TV issues none). Null for junk.
        public static (string Event, string Token)? ParseEvent(string json)
        {
            JObject root;
            try { root = ApiJson.Parse(json ?? "") as JObject; }
            catch (Exception) { return null; }
            var name = TvPlayback.Text(root?["event"]);
            if (name == null) return null;
            return (name, TvPlayback.Text((root["data"] as JObject)?["token"]));
        }
    }

    public sealed class SamsungTv : IDisposable
    {
        /// The Tizen app id of Direct on the TV.
        public const string AppId = "org.dudi.ru7100probe";
        private readonly HttpClient http;

        public SamsungTv(HttpMessageHandler handler = null)
        {
            http = new HttpClient(handler ?? new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(2), UseProxy = false })
            { Timeout = Timeout.InfiniteTimeSpan };
        }

        /// The token the TV issued on the remote socket (null until someone chose Allow). The app keeps it.
        public string Token { get; set; }
        /// Raised when the TV issues a new token.
        public event Action<string> TokenIssued;
        /// Where the remote socket is (tests point it at a plain ws:// server).
        public Func<string, string, Uri> RemoteUrl { get; set; } = (host, token) => SamsungRemote.Url(host, token);

        public void Dispose() => http.Dispose();

        public static Uri ApiBase(string host) => new Uri("http://" + host + ":" + TvAddress.SamsungPort + "/api/v2/");

        /// Null when the TV's own API does not answer (the TV is off or deep asleep).
        public async Task<SamsungInfo> InfoAsync(string host, TimeSpan timeout, CancellationToken token)
        {
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                cts.CancelAfter(timeout);
                try
                {
                    using (var response = await http.GetAsync(ApiBase(host), cts.Token).ConfigureAwait(false))
                        return response.IsSuccessStatusCode ? SamsungInfo.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false)) : null;
                }
                catch (Exception error) when (!(error is OperationCanceledException) || !token.IsCancellationRequested)
                {
                    return null;
                }
            }
        }

        /// Opens Direct through the remote socket. allowWait is how long to wait for the TV to accept the phone: a
        /// few seconds with a token, long enough for someone to choose Allow without one.
        public async Task<LaunchResult> LaunchAsync(string host, TimeSpan allowWait, CancellationToken token)
        {
            var (socket, result) = await OpenRemoteAsync(host, allowWait, token).ConfigureAwait(false);
            if (socket == null) return result;
            using (socket)
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                try
                {
                    var bytes = System.Text.Encoding.UTF8.GetBytes(SamsungRemote.LaunchMessage(AppId));
                    cts.CancelAfter(TimeSpan.FromSeconds(3));
                    await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, cts.Token).ConfigureAwait(false);
                }
                catch (Exception error) when (!(error is OperationCanceledException) || !token.IsCancellationRequested)
                {
                    return LaunchResult.Unreachable;
                }

                // Give the TV a moment to read the command before the socket closes.
                try
                {
                    cts.CancelAfter(TimeSpan.FromSeconds(1));
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", cts.Token).ConfigureAwait(false);
                }
                catch (Exception error) when (!(error is OperationCanceledException) || !token.IsCancellationRequested)
                {
                }
                return LaunchResult.Sent;
            }
        }

        /// Connects to the remote socket and waits until the TV accepts the phone (ms.channel.connect), keeping any
        /// token it issues. Returns the open socket (Result Sent), or null and why not.
        public async Task<(ClientWebSocket Socket, LaunchResult Result)> OpenRemoteAsync(string host, TimeSpan allowWait, CancellationToken token)
        {
            var socket = new ClientWebSocket();
            var keep = false;
            try
            {
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    // The TV's certificate is self-signed; this socket only ever goes to the TV on the home network.
                    socket.Options.RemoteCertificateValidationCallback = (sender, certificate, chain, errors) => true;
                    cts.CancelAfter(TimeSpan.FromSeconds(4));
                    try { await socket.ConnectAsync(RemoteUrl(host, Token), cts.Token).ConfigureAwait(false); }
                    catch (Exception error) when (!(error is OperationCanceledException) || !token.IsCancellationRequested)
                    {
                        return (null, LaunchResult.Unreachable);
                    }

                    cts.CancelAfter(allowWait);
                    try
                    {
                        while (true)
                        {
                            var message = await ReceiveAsync(socket, cts.Token).ConfigureAwait(false);
                            if (message == null) return (null, LaunchResult.Unreachable);
                            var parsed = SamsungRemote.ParseEvent(message);
                            if (parsed == null) continue;
                            if (parsed.Value.Event == "ms.channel.unauthorized") return (null, LaunchResult.Denied);
                            if (parsed.Value.Event == "ms.channel.timeOut") return (null, LaunchResult.NotAllowed);
                            if (parsed.Value.Event != "ms.channel.connect") continue;
                            if (parsed.Value.Token != null && parsed.Value.Token != Token)
                            {
                                Token = parsed.Value.Token;
                                TokenIssued?.Invoke(Token);
                            }
                            keep = true;
                            return (socket, LaunchResult.Sent);
                        }
                    }
                    catch (Exception error) when (!(error is OperationCanceledException) || !token.IsCancellationRequested)
                    {
                        // No ms.channel.connect in time: the TV is still asking (or nobody answered its prompt).
                        return (null, error is OperationCanceledException ? LaunchResult.NotAllowed : LaunchResult.Unreachable);
                    }
                }
            }
            finally
            {
                if (!keep) socket.Dispose();
            }
        }

        /// How long to wait for the TV to accept the phone: short once it has a token, long enough for Allow before.
        public TimeSpan AllowWait => string.IsNullOrEmpty(Token) ? PlayOnTv.AllowWaitFirst : PlayOnTv.AllowWaitPaired;

        internal static async Task<string> ReceiveAsync(ClientWebSocket socket, CancellationToken token)
        {
            var buffer = new byte[8192];
            using (var text = new System.IO.MemoryStream())
            {
                while (true)
                {
                    var part = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), token).ConfigureAwait(false);
                    if (part.MessageType == WebSocketMessageType.Close) return null;
                    text.Write(buffer, 0, part.Count);
                    if (part.EndOfMessage) return System.Text.Encoding.UTF8.GetString(text.ToArray());
                }
            }
        }
    }
}
