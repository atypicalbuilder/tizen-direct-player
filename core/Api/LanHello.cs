// The LAN listener's unsigned "who are you" answer (docs/phone-api.md, section 3): GET /hello on port 45552.
// Cheap and nothing private: the app, the API version, the app version, the platform, the TV's own name and the MAC the
// phone needs for Wake-on-LAN. Hosts build it once at start-up; the MAC is read with the runtime's own NetworkInterface
// (no native code of ours) and is null where the platform hides it (Android since 6.0).
using System;
using System.Globalization;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace Ru7100.Core.Api
{
    public sealed class LanHello
    {
        public const string AppName = "direct";
        public const int CurrentApiVersion = 1;
        public const string Tizen = "tizen";
        public const string Android = "android";
        public const string DefaultName = "TV";

        public string App { get; set; } = AppName;
        public int ApiVersion { get; set; } = CurrentApiVersion;
        public string Version { get; set; }
        /// tizen | android
        public string Platform { get; set; }
        /// The TV's own name when the platform gives one cheaply, else "TV".
        public string Name { get; set; } = DefaultName;
        /// "AA:BB:CC:00:11:22", or null when it cannot be read.
        public string Mac { get; set; }

        public static LanHello Create(string platform, string version, string name, string mac) => new LanHello
        {
            Platform = platform,
            Version = string.IsNullOrWhiteSpace(version) ? null : version.Trim(),
            Name = string.IsNullOrWhiteSpace(name) ? DefaultName : name.Trim(),
            Mac = mac,
        };

        /// The MAC of the interface that carries the LAN: up, not loopback, with a routable IPv4 address, preferring one
        /// with a gateway. Null when none can be read (or the platform reports a placeholder such as 02:00:00:00:00:00).
        public static string ReadMac()
        {
            try
            {
                var candidates = NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                    .Select(n => new { Interface = n, Mac = FormatMac(SafeBytes(n)), Props = SafeProperties(n) })
                    .Where(c => c.Mac != null && c.Props != null && c.Props.UnicastAddresses.Any(a => IsRoutableIpv4(a.Address)))
                    .ToList();
                var best = candidates.FirstOrDefault(c => HasIpv4Gateway(c.Props)) ?? candidates.FirstOrDefault();
                return best?.Mac;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// Upper-case, colon-separated; null for anything but 6 bytes, all zero, or Android's 02:00:00:00:00:00.
        public static string FormatMac(byte[] bytes)
        {
            if (bytes == null || bytes.Length != 6 || bytes.All(b => b == 0))
                return null;
            if (bytes[0] == 0x02 && bytes.Skip(1).All(b => b == 0))
                return null;
            var text = new StringBuilder(17);
            for (var i = 0; i < bytes.Length; i++)
            {
                if (i > 0) text.Append(':');
                text.Append(bytes[i].ToString("X2", CultureInfo.InvariantCulture));
            }
            return text.ToString();
        }

        private static bool IsRoutableIpv4(System.Net.IPAddress address)
        {
            if (address == null || address.AddressFamily != AddressFamily.InterNetwork || System.Net.IPAddress.IsLoopback(address))
                return false;
            var b = address.GetAddressBytes();
            return !(b[0] == 169 && b[1] == 254) && !(b[0] == 0);
        }

        private static bool HasIpv4Gateway(IPInterfaceProperties props)
        {
            try
            {
                return props.GatewayAddresses.Any(g => g.Address != null && g.Address.AddressFamily == AddressFamily.InterNetwork
                    && !g.Address.Equals(System.Net.IPAddress.Any));
            }
            catch (Exception) { return false; }   // not every platform reports gateways
        }

        private static byte[] SafeBytes(NetworkInterface n)
        {
            try { return n.GetPhysicalAddress()?.GetAddressBytes(); }
            catch (Exception) { return null; }
        }

        private static IPInterfaceProperties SafeProperties(NetworkInterface n)
        {
            try { return n.GetIPProperties(); }
            catch (Exception) { return null; }
        }
    }
}
