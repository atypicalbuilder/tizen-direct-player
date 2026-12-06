// Finding the TV (docs/phone-api.md, section 3): the cached address, then every host of the phone's own /24 on port
// 45552 (400 ms each, up to 64 at once), then the address entered by hand. The first `/hello` that answers as a Direct
// TV (app "direct", apiVersion 1) wins.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Direct.Phone.Client
{
    public sealed class DiscoveryResult
    {
        public TvAddress Address { get; set; }
        public TvHello Hello { get; set; }
        public string Source { get; set; }        // cached | subnet | manual
    }

    public sealed class TvDiscovery
    {
        public static readonly TimeSpan ProbeTimeout = TimeSpan.FromMilliseconds(400);
        public static readonly TimeSpan DirectTimeout = TimeSpan.FromSeconds(2);
        public const int ProbeParallelism = 64;

        private readonly Func<TvAddress, TimeSpan, CancellationToken, Task<TvHello>> hello;

        public TvDiscovery(Func<TvAddress, TimeSpan, CancellationToken, Task<TvHello>> hello)
        {
            this.hello = hello ?? throw new ArgumentNullException(nameof(hello));
        }

        /// local: the phone's own IPv4 address on the Wi-Fi, or null when it has none (no subnet probe then).
        public async Task<DiscoveryResult> FindAsync(TvAddress cached, IPAddress local, TvAddress manual, CancellationToken token)
        {
            if (cached != null)
            {
                var answer = await hello(cached, DirectTimeout, token).ConfigureAwait(false);
                if (answer != null) return new DiscoveryResult { Address = cached, Hello = answer, Source = "cached" };
            }
            if (local != null)
            {
                // A second pass catches a TV whose answer missed the 400 ms window the first time (the first requests
                // of a process are slow while the HTTP stack warms up, and a busy Wi-Fi can delay a reply).
                for (var pass = 0; pass < 2; pass++)
                {
                    var found = await ProbeSubnetAsync(local, token).ConfigureAwait(false);
                    if (found != null) return found;
                }
            }
            if (manual != null && !manual.Equals(cached))
            {
                var answer = await hello(manual, DirectTimeout, token).ConfigureAwait(false);
                if (answer != null) return new DiscoveryResult { Address = manual, Hello = answer, Source = "manual" };
            }
            return null;
        }

        public async Task<DiscoveryResult> ProbeSubnetAsync(IPAddress local, CancellationToken token)
        {
            var hosts = SubnetHosts(local);
            if (hosts.Count == 0) return null;
            using (var done = CancellationTokenSource.CreateLinkedTokenSource(token))
            using (var gate = new SemaphoreSlim(ProbeParallelism))
            {
                DiscoveryResult winner = null;
                var tasks = hosts.Select(async host =>
                {
                    try { await gate.WaitAsync(done.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                    try
                    {
                        var address = new TvAddress(host.ToString());
                        var answer = await hello(address, ProbeTimeout, done.Token).ConfigureAwait(false);
                        if (answer != null && Interlocked.CompareExchange(ref winner, new DiscoveryResult { Address = address, Hello = answer, Source = "subnet" }, null) == null)
                            done.Cancel();
                    }
                    catch (OperationCanceledException) { }
                    finally { gate.Release(); }
                }).ToList();
                try { await Task.WhenAll(tasks).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                token.ThrowIfCancellationRequested();
                return winner;
            }
        }

        /// One sweep of the /24 around `local` on Samsung's port 8001 for the TV whose MAC is `mac` (a TV in standby
        /// or just woken answers there before Direct runs). Its Direct address, or null.
        public static async Task<TvAddress> FindSamsungByMacAsync(IPAddress local, string mac,
            Func<string, TimeSpan, CancellationToken, Task<SamsungInfo>> info, CancellationToken token)
        {
            var wanted = MacAddress.Normalize(mac);
            var hosts = SubnetHosts(local);
            if (wanted == null || hosts.Count == 0) return null;
            using (var done = CancellationTokenSource.CreateLinkedTokenSource(token))
            using (var gate = new SemaphoreSlim(ProbeParallelism))
            {
                TvAddress winner = null;
                var tasks = hosts.Select(async host =>
                {
                    try { await gate.WaitAsync(done.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                    try
                    {
                        var answer = await info(host.ToString(), ProbeTimeout, done.Token).ConfigureAwait(false);
                        if (answer != null && string.Equals(MacAddress.Normalize(answer.Mac), wanted, StringComparison.OrdinalIgnoreCase)
                            && Interlocked.CompareExchange(ref winner, new TvAddress(host.ToString()), null) == null)
                            done.Cancel();
                    }
                    catch (OperationCanceledException) { }
                    finally { gate.Release(); }
                }).ToList();
                try { await Task.WhenAll(tasks).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                token.ThrowIfCancellationRequested();
                return winner;
            }
        }

        /// Every host of the /24 around `local`: .1 to .254, without the phone itself. Empty for non-IPv4 or loopback.
        public static IReadOnlyList<IPAddress> SubnetHosts(IPAddress local)
        {
            var list = new List<IPAddress>();
            if (local == null || local.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(local)) return list;
            var bytes = local.GetAddressBytes();
            for (var last = 1; last <= 254; last++)
            {
                if (last == bytes[3]) continue;
                list.Add(new IPAddress(new[] { bytes[0], bytes[1], bytes[2], (byte)last }));
            }
            return list;
        }
    }
}
