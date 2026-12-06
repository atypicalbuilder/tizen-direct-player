using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using MonoTorrent.Client;

namespace Ru7100Probe
{
    /// Bans peers that keep sending bad data. MonoTorrent 3.0.2 disconnects a peer whose pieces fail their hash check only
    /// at the moment its failure count is exactly 5 (Mode.WritePieceAsync: TotalHashFails == 5), so a peer that sends
    /// bad data and reconnects is past 5 and is never dropped again. On an anime episode's swarm one such peer was in
    /// every one of 147 failed pieces within a minute (Mac soak, 2026-11-29); a piece at the playhead that keeps failing
    /// cannot complete. After each failed piece the connected peers' repeated failures are compared (MonoTorrent's
    /// RepeatedHashFails: up for a failed piece the peer sent blocks of, down for a good one, so an honest peer caught
    /// in a bad piece drops back as its own pieces pass). A peer strictly ahead of every other once at BanAfter is banned
    /// for BanFor. When several share the top (one piece failing again and again from the same few peers, nothing else
    /// completing), none can be told apart, so all of them are banned at TiedBanAfter, for the shorter TiedBanFor. A
    /// banned peer is disconnected, and its address may not connect again until the ban ends, outgoing
    /// (ConnectionManager.BanPeer) or incoming (the listener refuses it). No second ban follows within BanGrace.
    internal sealed class BadPeerBan
    {
        public const int BanAfter = 3;
        public const int TiedBanAfter = 5;
        public static readonly TimeSpan BanFor = TimeSpan.FromMinutes(30);
        public static readonly TimeSpan TiedBanFor = TimeSpan.FromMinutes(10);
        /// After a ban, pieces already under way with the banned peer's blocks still fail, counting against the honest
        /// peers that shared them (a Mac soak banned one 3 s after the bad peer): no further ban for this long.
        public static readonly TimeSpan BanGrace = TimeSpan.FromSeconds(15);

        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly PropertyInfo PeerOfId = typeof(PeerId).GetProperty("Peer", Any);
        private static readonly PropertyInfo ConnectionOfId = typeof(PeerId).GetProperty("Connection", Any);
        private static readonly FieldInfo MainLoop = typeof(ClientEngine).GetField("MainLoop", Any);
        private static readonly MethodInfo CleanupSocket = typeof(ConnectionManager).GetMethod("CleanupSocket", Any);

        private readonly object gate = new object();
        private readonly Dictionary<string, long> bannedUntil = new Dictionary<string, long>();
        private readonly Func<long> clockMs;
        private long lastBanMs = long.MinValue / 2;

        public BadPeerBan(Func<long> clockMs = null)
        {
            this.clockMs = clockMs ?? (() => System.Diagnostics.Stopwatch.GetTimestamp() * 1000 / System.Diagnostics.Stopwatch.Frequency);
        }

        public bool IsBanned(IPAddress address)
        {
            if (address == null)
                return false;
            var key = Key(address);
            lock (gate)
            {
                if (!bannedUntil.TryGetValue(key, out var until))
                    return false;
                if (clockMs() < until)
                    return true;
                bannedUntil.Remove(key);
                return false;
            }
        }

        /// The peers to ban, given every connected peer's repeated failures, and for how long (see the class summary).
        internal static (List<int> Indices, TimeSpan For) Choose(IReadOnlyList<int> repeated)
        {
            var top = repeated.Count == 0 ? 0 : repeated.Max();
            var atTop = Enumerable.Range(0, repeated.Count).Where(i => repeated[i] == top).ToList();
            if (atTop.Count == 1 && top >= BanAfter)
                return (atTop, BanFor);
            if (atTop.Count > 1 && top >= TiedBanAfter)
                return (atTop, TiedBanFor);
            return (new List<int>(), TimeSpan.Zero);
        }

        public bool IsBanned(Uri uri) => TryAddress(uri, out var address) && IsBanned(address);

        public void Attach(ClientEngine engine)
        {
            engine.ConnectionManager.BanPeer += (_, e) =>
            {
                if (IsBanned(e.Peer?.ConnectionUri))
                    e.BanPeer = true;
            };
        }

        /// Bans the connected peers of <paramref name="manager"/> chosen by Choose, and describes every connected peer
        /// that has sent a failed piece ("tcp qBittorrent 5 failed, 3 repeated, banned 30 min").
        public async Task<string> CheckAsync(ClientEngine engine, TorrentManager manager)
        {
            var peers = await manager.GetPeersAsync().ConfigureAwait(false);
            var rows = new List<(PeerId Id, int Total, int Repeated, object Connection)>();
            foreach (var id in peers)
            {
                var peer = PeerOfId?.GetValue(id);
                if (peer != null)
                    rows.Add((id, ReadInt(peer, "TotalHashFails"), ReadInt(peer, "RepeatedHashFails"), ConnectionOfId?.GetValue(id)));
            }
            var (chosen, length) = MayBan() ? Choose(rows.Select(r => r.Repeated).ToList()) : (new List<int>(), TimeSpan.Zero);
            var parts = new List<string>();
            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                var ban = chosen.Contains(i) && Ban(row.Id.Uri, length);
                if (ban)
                    Disconnect(engine, manager, row.Id, row.Connection as IDisposable);
                if (row.Total == 0)
                    continue;
                var text = row.Connection?.ToString() ?? "";
                var transport = text.StartsWith("utp", StringComparison.Ordinal) ? "utp" : text.StartsWith("tcp", StringComparison.Ordinal) ? "tcp" : "?";
                parts.Add($"{transport} {row.Id.ClientApp.Client} {row.Total} failed, {row.Repeated} repeated{(ban ? $", banned {length.TotalMinutes:0} min" : "")}");
            }
            return parts.Count == 0 ? "no connected peer has sent a failed piece" : string.Join("; ", parts);
        }

        /// No ban within BanGrace of the last one.
        internal bool MayBan()
        {
            lock (gate)
                return clockMs() - lastBanMs >= (long)BanGrace.TotalMilliseconds;
        }

        private bool Ban(Uri uri, TimeSpan length)
        {
            if (!TryAddress(uri, out var address))
                return false;
            Ban(address, length);
            return true;
        }

        internal void Ban(IPAddress address, TimeSpan length)
        {
            lock (gate)
            {
                var now = clockMs();
                bannedUntil[Key(address)] = now + (long)length.TotalMilliseconds;
                lastBanMs = now;
            }
        }

        private static void Disconnect(ClientEngine engine, TorrentManager manager, PeerId id, IDisposable connection)
        {
            void Close(object _)
            {
                try { CleanupSocket.Invoke(engine.ConnectionManager, new object[] { manager, id }); }
                catch (Exception) { connection?.Dispose(); }
            }
            if (CleanupSocket != null && MainLoop?.GetValue(null) is SynchronizationContext loop)
                loop.Post(Close, null);   // MonoTorrent's peer lists change on its main loop only
            else
                connection?.Dispose();
        }

        private static int ReadInt(object target, string property) =>
            target.GetType().GetProperty(property, Any)?.GetValue(target) as int? ?? 0;

        private static bool TryAddress(Uri uri, out IPAddress address)
        {
            address = null;
            return uri != null && IPAddress.TryParse(uri.Host.Trim('[', ']'), out address);
        }

        private static string Key(IPAddress address) => (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();
    }
}
