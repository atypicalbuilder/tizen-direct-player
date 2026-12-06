using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using MonoTorrent;
using MonoTorrent.Client;
using Ru7100.Core;
using Ru7100.Tests.Sources;
using Ru7100Probe;
using Xunit;

namespace Ru7100.Tests.Playback
{
    /// Regressions from the 2026-11-30 review. The opener's torrents are private; these tests build its entries,
    /// prefetch leases and opened sources around a real (offline) MonoTorrent manager.
    public class TorrentSourceOpenerFixTests : IDisposable
    {
        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        private const string Hash = "0123456789abcdef0123456789abcdef01234567";
        private readonly string root = Path.Combine(Path.GetTempPath(), "ru7100-opener-fix-" + Guid.NewGuid().ToString("N"));
        private TestTorrent torrent;
        private TorrentSourceOpener opener;

        public void Dispose()
        {
            opener?.Dispose();
            torrent?.Dispose();
            try { Directory.Delete(root, true); } catch (Exception) { }
        }

        private static readonly Type EntryType = typeof(TorrentSourceOpener).GetNestedType("Entry", BindingFlags.NonPublic);
        private static readonly Type LeaseType = typeof(TorrentSourceOpener).GetNestedType("PrefetchLease", BindingFlags.NonPublic);
        private static readonly Type OpenedType = typeof(TorrentSourceOpener).GetNestedType("OpenedTorrent", BindingFlags.NonPublic);

        private static void Set(object target, string field, object value) => target.GetType().GetField(field, Any).SetValue(target, value);
        private static T Get<T>(object target, string field) => (T)target.GetType().GetField(field, Any).GetValue(target);

        private async Task<TorrentSourceOpener> OpenerAsync(TorrentSourceSettings settings = null)
        {
            torrent = await TestTorrent.CreateAsync(4 * 16384, 8, 4 * 16384);
            settings = settings ?? new TorrentSourceSettings();
            settings.RootDirectory = root;
            return opener = new TorrentSourceOpener(settings);
        }

        private object AddEntry(RollingPieceWriter.Cache cache, int leases)
        {
            var entry = Activator.CreateInstance(EntryType);
            Set(entry, "Hash", Hash);
            Set(entry, "Directory", torrent.Directory);
            Set(entry, "Manager", torrent.Manager);
            Set(entry, "Cache", cache);
            Set(entry, "Leases", leases);
            Set(entry, "LastUsed", DateTimeOffset.UtcNow);
            var entries = (IDictionary)typeof(TorrentSourceOpener).GetField("entries", Any).GetValue(opener);
            lock (entries)
                entries[Hash] = entry;
            return entry;
        }

        // ---------------- #2: reclaim vs a lease taken meanwhile ----------------

        private RollingPieceWriter.Cache FilledCache()
        {
            var writer = new RollingPieceWriter(Factories.Default.CreatePieceWriter(4));
            var cache = writer.Register(torrent.Directory, torrent.Manager, null, 4L * 4 * 16384);
            cache.ReadPosition = 0;
            cache.Write(torrent.File, 0, new byte[16384]);
            Assert.True(cache.AllocatedBytes > 0);
            return cache;
        }

        [Fact]
        public async Task AnIdleTorrentsCacheIsReclaimedOverTheBudget()
        {
            await OpenerAsync(new TorrentSourceSettings { AggregateCacheBytes = 0 });
            var cache = FilledCache();
            AddEntry(cache, leases: 0);
            Assert.True(opener.ReclaimIdleMemory("test") > 0);
            Assert.Equal(0, cache.AllocatedBytes);
        }

        /// The reclaim picked an idle torrent, then an open leased and restarted it before the release: the new stream's
        /// pieces were dropped from under it. The release now re-checks under the entry's lock (where leases are taken).
        [Fact]
        public async Task ATorrentLeasedAfterTheReclaimChoseItKeepsItsCache()
        {
            await OpenerAsync(new TorrentSourceSettings { AggregateCacheBytes = 0 });
            var cache = FilledCache();
            var entry = AddEntry(cache, leases: 0);
            opener.BeforeReclaim = hash =>
            {
                lock (entry)
                    Set(entry, "Leases", 1);   // AcquireAsync's lease, taken under the same lock
            };
            Assert.Equal(0, opener.ReclaimIdleMemory("test"));
            Assert.True(cache.AllocatedBytes > 0);
        }

        // ---------------- #7: season-pack prefetch leases ----------------

        private object AddLease(int? fileIndex, bool ready)
        {
            var lease = Activator.CreateInstance(LeaseType, new object[] { fileIndex });
            Set(lease, "Ready", ready);
            var leases = (IDictionary)typeof(TorrentSourceOpener).GetField("prefetchLeases", Any).GetValue(opener);
            lock (leases)
                leases[Hash] = lease;
            return lease;
        }

        private static StreamCandidate Episode(int fileIndex) => new StreamCandidate { InfoHash = Hash, FileIndex = fileIndex, Name = "pack" };

        [Fact]
        public async Task APrefetchedEpisodeOfAPackDoesNotCountForAnotherEpisode()
        {
            await OpenerAsync();
            AddLease(fileIndex: 1, ready: true);
            Assert.True(opener.IsPrefetched(Episode(1)));
            Assert.False(opener.IsPrefetched(Episode(2)));
        }

        [Fact]
        public async Task PrefetchingAnotherEpisodeOfThePackReplacesTheOldLease()
        {
            await OpenerAsync();
            var old = AddLease(fileIndex: 1, ready: true);
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();   // stops it at the acquire, after the lease bookkeeping
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opener.PrefetchAsync(Episode(2), cancelled.Token));
            }
            Assert.True(((CancellationToken)LeaseType.GetProperty("Ended").GetValue(old)).IsCancellationRequested);
            Assert.False(opener.IsPrefetched(Episode(1)));
        }

        // ---------------- #15: a buffer-full cap left on the torrent ----------------

        /// The cap is lifted only by the previous stream's monitor on its way out, which swallows a failed update: a
        /// re-open (replay, next episode of a pack) then prebuffered at 1 KB/s. Opens now lift a leftover cap first.
        [Fact]
        public async Task AnOpenLiftsABufferFullCapLeftOnTheTorrent()
        {
            await OpenerAsync();
            var manager = torrent.Manager;
            await manager.UpdateSettingsAsync(new TorrentSettingsBuilder(manager.Settings) { MaximumDownloadRate = 1024 }.ToSettings());
            var log = new System.Collections.Generic.List<string>();
            await TorrentSourceOpener.LiftThrottleAsync(manager, new SemaphoreSlim(1, 1), log.Add);
            Assert.Equal(0, manager.Settings.MaximumDownloadRate);
            Assert.Single(log);
            await TorrentSourceOpener.LiftThrottleAsync(manager, new SemaphoreSlim(1, 1), log.Add);   // no cap: nothing to do
            Assert.Single(log);
        }

        // ---------------- #8: the kept torrent is the one that was played ----------------

        private IDisposable Opened(object entry) =>
            (IDisposable)Activator.CreateInstance(OpenedType, Any, null,
                new object[] { opener, entry, torrent.File, new MemoryStream(new byte[64]), null }, null);

        /// A race loser or a late winner the race discards closes without the player ever reading from it. It took the
        /// kept slot, so its linger paused it (RAM cache and peers held) instead of stopping it.
        [Fact]
        public async Task OnlyASourceThePlayerReadFromBecomesTheKeptTorrent()
        {
            await OpenerAsync();
            var entry = AddEntry(cache: null, leases: 4);   // leases stay up: no linger in this test
            Opened(entry).Dispose();
            Assert.Null(Get<string>(opener, "keptHash"));

            var played = Opened(entry);
            OpenedType.GetMethod("OnRange").Invoke(played, new object[] { 0L, true });
            played.Dispose();
            Assert.Equal(Hash, Get<string>(opener, "keptHash"));
        }
    }
}
