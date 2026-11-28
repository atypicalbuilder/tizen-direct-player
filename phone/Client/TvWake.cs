// Waking the TV and opening Direct (docs/phone-api.md, section 5): Wake-on-LAN, then Samsung's own TV API on port 8001.
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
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

        /// POST .../applications/<app id> (empty body); if that fails, PUT the same URL.
        public async Task<bool> LaunchAsync(string host, CancellationToken token)
        {
            var url = new Uri(ApiBase(host), "applications/" + AppId);
            foreach (var method in new[] { HttpMethod.Post, HttpMethod.Put })
            {
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(token))
                using (var request = new HttpRequestMessage(method, url) { Content = new ByteArrayContent(new byte[0]) })
                {
                    cts.CancelAfter(TimeSpan.FromSeconds(5));
                    try
                    {
                        using (var response = await http.SendAsync(request, cts.Token).ConfigureAwait(false))
                            if (response.IsSuccessStatusCode) return true;
                    }
                    catch (Exception error) when (!(error is OperationCanceledException) || !token.IsCancellationRequested)
                    {
                    }
                }
            }
            return false;
        }
    }
}
