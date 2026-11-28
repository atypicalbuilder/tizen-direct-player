// GET /hello on the TV's LAN API (docs/phone-api.md, section 3): unsigned, cheap, nothing private.
//   {"app": "direct", "apiVersion": 1, "version": "0.2.0", "platform": "tizen", "name": "Living room TV", "mac": null}
using System;
using System.Globalization;
using Newtonsoft.Json.Linq;
using Ru7100.Core.Api;

namespace Direct.Phone.Client
{
    public sealed class TvHello
    {
        public const string AppName = "direct";
        public const int ApiVersion = 1;

        public string App { get; set; }
        public int Version { get; set; }
        public string AppVersion { get; set; }
        public string Platform { get; set; }
        public string Name { get; set; }
        public string Mac { get; set; }

        /// The answer of a Direct TV app speaking this contract.
        public bool IsDirect => App == AppName && Version == ApiVersion;

        /// The TV's own name, or "TV" (the contract's fallback) when it gave none.
        public string DisplayName => string.IsNullOrWhiteSpace(Name) ? "TV" : Name.Trim();

        /// Tizen gives no name of its own (always "TV"); Samsung's port 8001 answer has the real one then.
        public bool HasOwnName => !string.IsNullOrWhiteSpace(Name) && Name.Trim() != "TV";

        /// Parses the answer; tolerates the {"ok", "result"} envelope around it. Null when it is not a JSON object.
        public static TvHello Parse(string json)
        {
            JObject root;
            try { root = ApiJson.Parse(json ?? "") as JObject; }
            catch (Exception) { return null; }
            if (root == null) return null;
            if (root["result"] is JObject inner && root["ok"] != null) root = inner;
            return new TvHello
            {
                App = Text(root["app"]),
                Version = Int(root["apiVersion"]),
                AppVersion = Text(root["version"]),
                Platform = Text(root["platform"]),
                Name = Text(root["name"]),
                Mac = MacAddress.Normalize(Text(root["mac"])),
            };
        }

        private static string Text(JToken token) =>
            token == null || token.Type == JTokenType.Null ? null : Convert.ToString(((JValue)token).Value, CultureInfo.InvariantCulture);

        private static int Int(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null) return 0;
            int value;
            return int.TryParse(Text(token), NumberStyles.Integer, CultureInfo.InvariantCulture, out value) ? value : 0;
        }
    }

    public static class MacAddress
    {
        /// "d0-d0-03-aa-bb-cc" or "D0:D0:03:AA:BB:CC" -> "D0:D0:03:AA:BB:CC"; null when it is not a MAC address.
        public static string Normalize(string text)
        {
            var bytes = Parse(text);
            if (bytes == null) return null;
            return string.Join(":", Array.ConvertAll(bytes, b => b.ToString("X2", CultureInfo.InvariantCulture)));
        }

        public static byte[] Parse(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var hex = text.Trim().Replace(":", "").Replace("-", "").Replace(".", "");
            if (hex.Length != 12) return null;
            var bytes = new byte[6];
            for (var i = 0; i < 6; i++)
                if (!byte.TryParse(hex.Substring(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out bytes[i]))
                    return null;
            return bytes;
        }
    }

    /// Where the TV's LAN API answers: "host" or "host:port" (the port defaults to 45552).
    public sealed class TvAddress : IEquatable<TvAddress>
    {
        public const int DefaultPort = 45552;
        public const int SamsungPort = 8001;

        public TvAddress(string host, int port = DefaultPort)
        {
            if (string.IsNullOrWhiteSpace(host)) throw new ArgumentException("A host is required", nameof(host));
            Host = host.Trim();
            Port = port;
        }

        public string Host { get; }
        public int Port { get; }

        public Uri Base => new Uri("http://" + (Host.Contains(":") ? "[" + Host + "]" : Host) + ":" + Port.ToString(CultureInfo.InvariantCulture) + "/");

        /// "192.0.2.10", "192.0.2.10:45560" or "tv.local"; null when it does not read as an address.
        public static TvAddress Parse(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var value = text.Trim();
            if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) value = value.Substring(7);
            value = value.TrimEnd('/');
            var host = value;
            var port = DefaultPort;
            var colon = value.LastIndexOf(':');
            if (colon > 0 && value.IndexOf(':') == colon)
            {
                host = value.Substring(0, colon);
                if (!int.TryParse(value.Substring(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out port) || port < 1 || port > 65535)
                    return null;
            }
            if (host.Length == 0 || host.IndexOfAny(new[] { ' ', '/', '?', '#', '@' }) >= 0) return null;
            return new TvAddress(host, port);
        }

        public override string ToString() => Port == DefaultPort ? Host : Host + ":" + Port.ToString(CultureInfo.InvariantCulture);
        public bool Equals(TvAddress other) => other != null && string.Equals(Host, other.Host, StringComparison.OrdinalIgnoreCase) && Port == other.Port;
        public override bool Equals(object obj) => Equals(obj as TvAddress);
        public override int GetHashCode() => StringComparer.OrdinalIgnoreCase.GetHashCode(Host) * 31 + Port;
    }
}
