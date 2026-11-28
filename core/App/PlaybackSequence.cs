using System;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Ru7100.Core.Playback;
using EngineSession = Ru7100.Core.Playback.PlaybackSession;

namespace Ru7100.Core.App
{
    /// The change counter behind status.wait (docs/phone-api.md, 4.1), beside SessionPlaybackCommands, which serves
    /// status.playback. Seq starts at 1 per app run and goes up by one when what the phone shows changes: a session
    /// starts or ends, the player state (playing, paused, buffering, ended, error), the video or episode, a seek, the
    /// audio or subtitle choice, binge, stop-after or the queue. Plain progress does not count: the phone moves the
    /// position on by itself while the state is playing, so a position that strays more than SeekJumpMs from where steady
    /// playback would have put it (a seek, or a stall the player did not report) counts as a change, which also corrects
    /// the phone's estimate.
    ///
    /// It compares a signature of each status the session raises (StatusChanged fires on every command and every monitor
    /// tick) and of the player's own state edges, so buffering and the end show up at once rather than at the next tick.
    public sealed class PlaybackSequence : IDisposable
    {
        public const long SeekJumpMs = 5000;
        private readonly object gate = new object();
        private readonly IClock clock;
        private readonly EngineSession session;
        private readonly IPlayerBackend player;
        private long seq = 1;
        private string signature;
        private bool active;
        private bool playing;
        private long positionMs;
        private DateTimeOffset observedAt;
        private TaskCompletionSource<bool> changed;

        /// Follows a playback session (and, when given, its player's state edges).
        public PlaybackSequence(EngineSession session, IClock clock, IPlayerBackend player = null)
            : this(clock, session?.GetStatus())
        {
            this.session = session ?? throw new ArgumentNullException(nameof(session));
            this.player = player;
            session.StatusChanged += OnStatus;
            if (player != null)
                player.StateChanged += OnPlayerState;
        }

        /// Fed by Observe (tests, other status sources). initial is the state seq 1 stands for.
        public PlaybackSequence(IClock clock, PlaybackStatus initial = null)
        {
            this.clock = clock ?? SystemClock.Instance;
            Baseline(initial);
        }

        public long Current
        {
            get { lock (gate) return seq; }
        }

        /// Compares a status with the last one seen and bumps seq when the phone would show something different.
        public void Observe(PlaybackStatus status)
        {
            TaskCompletionSource<bool> done = null;
            lock (gate)
            {
                var now = clock.UtcNow;
                var next = Signature(status);
                var bump = next != signature;
                if (!bump && active)
                {
                    var position = status.Session.PositionMs;
                    var expected = positionMs + (playing ? (long)Math.Max(0, (now - observedAt).TotalMilliseconds) : 0);
                    bump = Math.Abs(position - expected) > SeekJumpMs;
                }
                Remember(status, next, now);
                if (bump)
                {
                    seq++;
                    done = changed;
                    changed = null;
                }
            }
            done?.TrySetResult(true);
        }

        /// Returns at once with the current seq when it differs from sinceSeq; otherwise when it changes or the timeout
        /// passes, whichever comes first. Cancelling the token throws OperationCanceledException.
        public async Task<long> WaitAsync(long sinceSeq, TimeSpan timeout, CancellationToken token)
        {
            Task wake;
            lock (gate)
            {
                if (seq != sinceSeq)
                    return seq;
                if (changed == null)
                    changed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                wake = changed.Task;
            }
            using (var stop = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                var delay = clock.Delay(timeout, stop.Token);
                var first = await Task.WhenAny(wake, delay).ConfigureAwait(false);
                stop.Cancel();   // drops the timer when the change came first
                if (first != wake)
                    token.ThrowIfCancellationRequested();
            }
            return Current;
        }

        public void Dispose()
        {
            if (session != null)
                session.StatusChanged -= OnStatus;
            if (player != null)
                player.StateChanged -= OnPlayerState;
        }

        private void OnStatus(object sender, PlaybackStatus status)
        {
            if (status != null)
                Observe(status);
        }

        /// Off the player's thread: GetStatus reads the player, which some players do not allow inside their callbacks.
        private void OnPlayerState(object sender, PlayerState state) =>
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { Observe(session.GetStatus()); }
                catch (Exception) { }   // a status read during teardown: the next tick catches up
            });

        private void Baseline(PlaybackStatus status)
        {
            lock (gate)
                Remember(status, Signature(status), clock.UtcNow);
        }

        private void Remember(PlaybackStatus status, string next, DateTimeOffset now)
        {
            signature = next;
            active = status?.Active == true && status.Session != null;
            playing = active && EffectiveState(status) == PlayerState.Playing;
            positionMs = active ? status.Session.PositionMs : 0;
            observedAt = now;
        }

        private static PlayerState EffectiveState(PlaybackStatus status) =>
            status.Session.UserPaused ? PlayerState.Paused : status.PlayerState;

        /// Everything in the contract's list except the position, which is compared against the expected position.
        private static string Signature(PlaybackStatus status)
        {
            var text = new StringBuilder(160);
            var queue = status?.Queue;
            text.Append("q=").Append(queue?.Id).Append('|').Append(queue?.Status).Append('|')
                .Append(queue == null ? "" : queue.CurrentIndex.ToString(CultureInfo.InvariantCulture)).Append('|')
                .Append(queue == null ? "" : queue.Total.ToString(CultureInfo.InvariantCulture));
            if (status?.Active != true || status.Session == null)
                return text.Append(";idle").ToString();
            var s = status.Session;
            var tracks = status.Tracks;
            var subtitle = tracks?.Subtitle;
            text.Append(";s=").Append(s.Id).Append('|').Append(s.MetaId).Append('|').Append(s.VideoId)
                .Append(";st=").Append(EffectiveState(status))
                .Append(";m=").Append(s.Mode).Append('|').Append(s.StopAfterCurrent ? '1' : '0')
                .Append(";a=").Append(tracks?.SelectedAudio?.ToString(CultureInfo.InvariantCulture))
                .Append(";t=").Append(subtitle?.Kind).Append('|').Append(subtitle?.EmbeddedIndex?.ToString(CultureInfo.InvariantCulture))
                .Append('|').Append(subtitle?.External?.Url).Append('|').Append(subtitle?.Language)
                .Append('|').Append(tracks == null ? "" : tracks.SubtitleOffsetMs.ToString(CultureInfo.InvariantCulture));
            return text.ToString();
        }
    }
}
