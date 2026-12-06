using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Ru7100.Core;
using Ru7100.Core.Playback;
using Xunit;

namespace Ru7100.Tests.Playback
{
    /// Regressions from the 2026-11-30 review.
    public class PrimitivesFixTests
    {
        /// Records every Delay and whether its token was cancelled.
        private sealed class RecordingClock : IClock
        {
            public readonly List<CancellationToken> Tokens = new List<CancellationToken>();
            public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
            public Task Delay(TimeSpan delay, CancellationToken token)
            {
                lock (Tokens)
                    Tokens.Add(token);
                return Task.Delay(Timeout.Infinite, token);
            }
        }

        /// A finished operation disposes its budget: the budget's timer must stop then, not stay pending (holding the
        /// source and a timer) for the rest of its 15-60 s.
        [Fact]
        public void DisposingABudgetStopsItsTimer()
        {
            var clock = new RecordingClock();
            var budget = TaskHelpers.Budget(clock, TimeSpan.FromSeconds(60), CancellationToken.None);
            var timer = clock.Tokens.Single();
            Assert.False(timer.IsCancellationRequested);
            budget.Dispose();
            Assert.True(timer.IsCancellationRequested);
        }

        [Fact]
        public async Task ABudgetStillCancelsWhenItRunsOutOrItsParentIsCancelled()
        {
            var clock = new ManualClock();
            using (var budget = TaskHelpers.Budget(clock, TimeSpan.FromSeconds(10), CancellationToken.None))
            {
                await clock.AdvanceAsync(TimeSpan.FromSeconds(9));
                Assert.False(budget.IsCancellationRequested);
                await clock.AdvanceAsync(TimeSpan.FromSeconds(2));
                await Wait.Until(() => budget.IsCancellationRequested, "the budget ran out");
            }
            using (var parent = new CancellationTokenSource())
            using (var budget = TaskHelpers.Budget(clock, TimeSpan.FromSeconds(10), parent.Token))
            {
                parent.Cancel();
                Assert.True(budget.IsCancellationRequested);
            }
            using (var parent = new CancellationTokenSource())
            {
                parent.Cancel();
                using (var budget = TaskHelpers.Budget(clock, TimeSpan.FromSeconds(10), parent.Token))
                    Assert.True(budget.IsCancellationRequested);
            }
        }

        /// Writes in the order they were issued, and lets the test hold the first one.
        private sealed class OrderedStore : IKeyValueStore
        {
            public readonly ConcurrentDictionary<string, string> Values = new ConcurrentDictionary<string, string>();
            public TaskCompletionSource<bool> HoldFirstWrite;
            public Task<string> ReadAsync(string key, CancellationToken token) =>
                Task.FromResult(Values.TryGetValue(key, out var value) ? value : null);
            public async Task WriteAsync(string key, string value, CancellationToken token)
            {
                var hold = Interlocked.Exchange(ref HoldFirstWrite, null);
                if (hold != null)
                    await hold.Task.ConfigureAwait(false);
                Values[key] = value;
            }
        }

        /// Concurrent preference updates: the last write to land holds every update (each snapshot is taken in the
        /// write's turn, so an older snapshot can never land after a newer one).
        [Fact]
        public async Task ConcurrentPreferenceUpdatesAllReachTheStore()
        {
            var hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var store = new OrderedStore { HoldFirstWrite = hold };
            var preferences = new TrackPreferenceStore(store, new ManualClock());
            var first = preferences.UpdateAsync("tt0", "eng", null, CancellationToken.None);   // its write is held
            var others = Enumerable.Range(1, 40)
                .Select(i => Task.Run(() => preferences.UpdateAsync("tt" + i, "jpn", "eng", CancellationToken.None))).ToArray();
            await Task.Delay(50);
            hold.TrySetResult(true);
            await Task.WhenAll(others.Concat(new[] { first }));
            var saved = JsonConvert.DeserializeObject<Dictionary<string, TrackPreference>>(store.Values[PlaybackKeys.TrackPreferences]);
            Assert.Equal(41, saved.Count);
            for (var i = 0; i <= 40; i++)
                Assert.True(saved.ContainsKey("tt" + i), "missing tt" + i);
        }

        /// Two first reads at once used to load two dictionaries; the second could replace the first and lose what was
        /// written into it meanwhile.
        [Fact]
        public async Task ConcurrentFirstReadsShareOneLoadedDictionary()
        {
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var store = new GatedReadStore(gate.Task);
            var preferences = new TrackPreferenceStore(store, new ManualClock());
            var update = preferences.UpdateAsync("tt1", "eng", "heb", CancellationToken.None);
            var read = preferences.GetAsync("tt1", CancellationToken.None);
            gate.SetResult(true);
            await update;
            await read;
            Assert.Equal("heb", (await preferences.GetAsync("tt1", CancellationToken.None))?.SubtitleLanguage);
        }

        private sealed class GatedReadStore : IKeyValueStore
        {
            private readonly Task gate;
            public GatedReadStore(Task gate) { this.gate = gate; }
            public async Task<string> ReadAsync(string key, CancellationToken token)
            {
                await gate.ConfigureAwait(false);
                return null;
            }
            public Task WriteAsync(string key, string value, CancellationToken token) => Task.CompletedTask;
        }
    }
}
