using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ru7100.Core;
using Ru7100.Core.App;
using Ru7100.Core.Playback;
using Ru7100.Tests.Playback;
using Xunit;

namespace Ru7100.Tests.App
{
    /// status.wait's counter (docs/phone-api.md 4.1): it starts at 1, goes up once for each listed change, never for
    /// plain progress, and the long poll returns at once, on a change, or at its timeout.
    public class PlaybackSequenceTests
    {
        private static readonly CancellationToken None = CancellationToken.None;

        private static PlaybackStatus Idle() => new PlaybackStatus { Phase = "idle", PlayerState = PlayerState.Idle };

        private static PlaybackStatus Playing(long positionMs = 60_000, string videoId = "tt0903747:1:2", PlayerState state = PlayerState.Playing) => new PlaybackStatus
        {
            Phase = "playing",
            Active = true,
            PlayerState = state,
            Session = new SessionStatus { Id = "s1", MetaId = "tt0903747", VideoId = videoId, Mode = "single", PositionMs = positionMs, DurationMs = 2_800_000 },
            Tracks = new TrackStatus { SelectedAudio = 0, Subtitle = new SubtitleDecision { Kind = SubtitleKind.Embedded, EmbeddedIndex = 1, Language = "eng" } },
        };

        [Fact]
        public void StartsAtOneAndCountsEachListedChangeOnce()
        {
            var clock = new ManualClock();
            var seq = new PlaybackSequence(clock, Idle());
            Assert.Equal(1, seq.Current);

            var steps = new List<(string What, Action<PlaybackStatus> Change)>
            {
                ("buffering", s => s.PlayerState = PlayerState.Buffering),
                ("error", s => s.PlayerState = PlayerState.Error),
                ("paused", s => s.Session.UserPaused = true),
                ("next episode", s => s.Session.VideoId = "tt0903747:1:3"),
                ("audio", s => s.Tracks.SelectedAudio = 1),
                ("subtitle off", s => s.Tracks.Subtitle = new SubtitleDecision { Kind = SubtitleKind.None }),
                ("subtitle offset", s => s.Tracks.SubtitleOffsetMs = 500),
                ("binge", s => s.Session.Mode = "binge"),
                ("stop after", s => s.Session.StopAfterCurrent = true),
                ("queue", s => s.Queue = new QueueStatus { Id = "queue:1", Status = "playing", CurrentIndex = 0, Total = 2 }),
                ("queue item", s => s.Queue = new QueueStatus { Id = "queue:1", Status = "playing", CurrentIndex = 1, Total = 2 }),
            };

            seq.Observe(Playing());
            Assert.Equal(2, seq.Current);   // a session started
            var expected = 2L;
            foreach (var (what, change) in steps)
            {
                var status = Playing();
                // Keep the earlier changes, so each step changes exactly one thing.
                foreach (var (_, earlier) in steps)
                {
                    if (earlier == change) break;
                    earlier(status);
                }
                change(status);
                seq.Observe(status);
                expected++;
                Assert.True(expected == seq.Current, what + " should count once (seq " + seq.Current + ")");
                seq.Observe(status);   // the same status again (a monitor tick) is not a change
                Assert.True(expected == seq.Current, what + " repeated should not count");
            }

            seq.Observe(Idle());
            Assert.Equal(expected + 1, seq.Current);   // the session ended
        }

        [Fact]
        public async Task ProgressDoesNotCountButASeekDoes()
        {
            var clock = new ManualClock();
            var seq = new PlaybackSequence(clock, Playing(60_000));
            await clock.AdvanceAsync(TimeSpan.FromSeconds(5));
            seq.Observe(Playing(65_200));                 // steady playback, a little drift
            await clock.AdvanceAsync(TimeSpan.FromSeconds(5));
            seq.Observe(Playing(70_000));
            Assert.Equal(1, seq.Current);

            seq.Observe(Playing(130_000));                // jumped a minute ahead
            Assert.Equal(2, seq.Current);
            seq.Observe(Playing(120_000));                // back 10 s
            Assert.Equal(3, seq.Current);

            var paused = Playing(120_000);
            paused.Session.UserPaused = true;
            seq.Observe(paused);
            Assert.Equal(4, seq.Current);
            await clock.AdvanceAsync(TimeSpan.FromSeconds(30));
            seq.Observe(paused);                          // paused: the position holds, time passing is not a change
            Assert.Equal(4, seq.Current);
        }

        [Fact]
        public async Task WaitReturnsAtOnceWhenSeqDiffers()
        {
            var clock = new ManualClock();
            var seq = new PlaybackSequence(clock, Idle());
            Assert.Equal(1, await seq.WaitAsync(7, TimeSpan.FromSeconds(20), None));   // an older run's seq
            seq.Observe(Playing());
            Assert.Equal(2, await seq.WaitAsync(1, TimeSpan.FromSeconds(20), None));
        }

        [Fact]
        public async Task WaitEndsAtTheTimeoutWithTheSameSeq()
        {
            var clock = new ManualClock();
            var seq = new PlaybackSequence(clock, Idle());
            var wait = seq.WaitAsync(1, TimeSpan.FromSeconds(20), None);
            await clock.AdvanceAsync(TimeSpan.FromSeconds(19));
            Assert.False(wait.IsCompleted);
            await clock.AdvanceAsync(TimeSpan.FromSeconds(1));
            Assert.Equal(1, await wait);
        }

        [Fact]
        public async Task WaitWakesOnTheBump()
        {
            var clock = new ManualClock();
            var seq = new PlaybackSequence(clock, Idle());
            var first = seq.WaitAsync(1, TimeSpan.FromSeconds(20), None);
            var second = seq.WaitAsync(1, TimeSpan.FromSeconds(20), None);
            await ManualClock.Settle();
            Assert.False(first.IsCompleted);
            seq.Observe(Playing());
            Assert.Equal(2, await first.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(2, await second.WaitAsync(TimeSpan.FromSeconds(5)));
        }

        [Fact]
        public async Task CancellingTheWaitThrows()
        {
            var clock = new ManualClock();
            var seq = new PlaybackSequence(clock, Idle());
            using (var cancel = new CancellationTokenSource())
            {
                var wait = seq.WaitAsync(1, TimeSpan.FromSeconds(20), cancel.Token);
                cancel.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
            }
        }
    }
}
