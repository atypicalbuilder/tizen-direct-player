// Play on TV (docs/phone-api.md, section 5; docs/phone-companion.md "Play on TV, step by step"): wake the TV when it
// is off, open Direct when it is closed, then play and watch status.wait until the TV reports the title playing.
// Every Play and Resume button, and the notification, run this one sequence.
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Direct.Phone.Client
{
    public enum PlayStep { Waking, Opening, Starting, Playing, Failed }

    public sealed class PlayProgress
    {
        public PlayStep Step { get; set; }
        /// What the user reads: "Waking the TV…", "Opening Direct…", "Starting <title>…", "Playing", or the failure.
        public string Text { get; set; }
        /// Which of the first two steps (the TV is on, Direct is open) are done, so the sheet can tick them.
        public bool TvOn { get; set; }
        public bool AppOpen { get; set; }
    }

    /// What the sequence needs from the outside world (the real one, or fakes in tests).
    public interface IPlayOnTvHost
    {
        TvAddress Address { get; }
        string Mac { get; }
        Task<TvHello> HelloAsync(TvAddress address, TimeSpan timeout, CancellationToken token);
        Task<SamsungInfo> SamsungInfoAsync(string host, TimeSpan timeout, CancellationToken token);
        Task<bool> SamsungLaunchAsync(string host, CancellationToken token);
        int SendWakeOnLan(string mac, string host);
        Task<TvResult> PlayAsync(PlayArgs play, CancellationToken token);
        Task<TvResult> StatusWaitAsync(int? sinceSeq, int timeoutMs, CancellationToken token);
        void Learned(SamsungInfo info);
        Task DelayAsync(TimeSpan delay, CancellationToken token);
        DateTimeOffset Now { get; }
    }

    public sealed class PlayOnTv
    {
        public static readonly TimeSpan PollEvery = TimeSpan.FromSeconds(1);
        public static readonly TimeSpan WakeWait = TimeSpan.FromSeconds(30);
        public static readonly TimeSpan OpenWait = TimeSpan.FromSeconds(30);
        public static readonly TimeSpan StartWait = TimeSpan.FromSeconds(90);

        private readonly IPlayOnTvHost host;

        public PlayOnTv(IPlayOnTvHost host)
        {
            this.host = host ?? throw new ArgumentNullException(nameof(host));
        }

        /// Runs the sequence. Returns the last progress (Playing or Failed). Cancelling the token stops it quietly.
        public async Task<PlayProgress> RunAsync(PlayArgs play, IProgress<PlayProgress> progress, CancellationToken token)
        {
            var address = host.Address;
            if (address == null) return Report(progress, Fail("The TV hasn't been found yet. Check that the phone is on the home Wi-Fi."));
            var state = new PlayProgress();

            // 1. Is Direct answering already?
            var hello = await host.HelloAsync(address, TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
            if (hello == null)
            {
                // 2. Is the TV on? Samsung's own API answers while it is on (and on some models in standby).
                Report(progress, Step(state, PlayStep.Waking, "Waking the TV…"));
                var info = await host.SamsungInfoAsync(address.Host, TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
                if (info != null) host.Learned(info);
                if (info == null || !info.IsOn)
                {
                    var mac = info?.Mac ?? host.Mac;
                    if (mac == null)
                        return Report(progress, Fail("The phone doesn't know how to wake this TV yet. Turn it on with the remote, then try again."));
                    host.SendWakeOnLan(mac, address.Host);
                    info = await WaitAsync(async t =>
                    {
                        var answer = await host.SamsungInfoAsync(address.Host, TimeSpan.FromSeconds(1), t).ConfigureAwait(false);
                        if (answer != null && !answer.IsOn) { host.SendWakeOnLan(mac, address.Host); return null; }
                        return answer;
                    }, WakeWait, token).ConfigureAwait(false);
                    if (info == null) return Report(progress, Fail("The TV didn't wake up. Check that it's plugged in, then try again."));
                    host.Learned(info);
                }

                // 3. Open Direct, 4. wait for it.
                state.TvOn = true;
                Report(progress, Step(state, PlayStep.Opening, "Opening Direct…"));
                await host.SamsungLaunchAsync(address.Host, token).ConfigureAwait(false);
                hello = await WaitAsync(t => host.HelloAsync(address, TimeSpan.FromSeconds(1), t), OpenWait, token).ConfigureAwait(false);
                if (hello == null) return Report(progress, Fail("Direct didn't open on the TV. Open it with the remote, then try again."));
            }
            else
            {
                state.TvOn = true;
            }
            state.AppOpen = true;

            // 5. Play, then watch status.wait until the TV plays this title.
            Report(progress, Step(state, PlayStep.Starting, "Starting " + (play.Name ?? "playback") + "…"));
            var started = host.Now;
            var result = await host.PlayAsync(play, token).ConfigureAwait(false);
            if (!result.Ok) return Report(progress, Fail(result.Unreachable ? "The TV stopped answering. Try again." : result.Message));
            var status = TvPlayback.Text(result.Result?["status"]);
            if (status == "confirmation_required" || status == "ambiguous" || status == "caught_up")
            {
                var proposal = TvPlayback.Text(result.Result?["proposal"]);
                return Report(progress, Fail(status == "caught_up" ? "You're caught up on " + (play.Name ?? "this show") + "."
                    : proposal ?? "The TV needs you to choose on the screen."));
            }

            int? seq = null;
            var failures = 0;
            while (host.Now - started < StartWait)
            {
                var wait = await host.StatusWaitAsync(seq, 10000, token).ConfigureAwait(false);
                if (!wait.Ok)
                {
                    if (++failures >= 3) return Report(progress, Fail("The TV stopped answering. Try again."));
                    await host.DelayAsync(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
                    continue;
                }
                failures = 0;
                var update = StatusUpdate.Parse(wait.Result, host.Now);
                if (update == null) continue;
                seq = update.Seq;
                var session = update.Playback.Current;
                if (session != null && Matches(session, play))
                {
                    if (session.IsPlaying) return Report(progress, Step(state, PlayStep.Playing, "Playing"));
                    if (session.State == "ERROR") return Report(progress, Fail("The TV couldn't play " + (play.Name ?? "it") + "."));
                }
                else if (update.Playback.LastSession != null && Matches(update.Playback.LastSession, play) && update.Playback.LastSession.State == "ERROR")
                {
                    return Report(progress, Fail("The TV couldn't play " + (play.Name ?? "it") + "."));
                }
            }
            return Report(progress, Fail("The TV is taking too long to start " + (play.Name ?? "playing") + "."));
        }

        public static bool Matches(TvSession session, PlayArgs play)
        {
            if (session == null || play == null) return false;
            if (!string.IsNullOrEmpty(play.Query) && play.Query.StartsWith("tt", StringComparison.Ordinal) && session.Id != play.Query) return false;
            if (play.Season != null && play.Episode != null) return session.Season == play.Season && session.Episode == play.Episode;
            return true;
        }

        private async Task<T> WaitAsync<T>(Func<CancellationToken, Task<T>> poll, TimeSpan limit, CancellationToken token) where T : class
        {
            var until = host.Now + limit;
            while (true)
            {
                var value = await poll(token).ConfigureAwait(false);
                if (value != null) return value;
                if (host.Now >= until) return null;
                await host.DelayAsync(PollEvery, token).ConfigureAwait(false);
            }
        }

        private static PlayProgress Step(PlayProgress state, PlayStep step, string text) =>
            new PlayProgress { Step = step, Text = text, TvOn = state.TvOn, AppOpen = state.AppOpen };

        private static PlayProgress Fail(string text) => new PlayProgress { Step = PlayStep.Failed, Text = text };

        private static PlayProgress Report(IProgress<PlayProgress> progress, PlayProgress value)
        {
            progress?.Report(value);
            return value;
        }
    }
}
