// Play on TV (docs/phone-api.md, section 5; docs/phone-companion.md "Play on TV, step by step"): wake the TV when it
// is off, open Direct when it is closed (retrying while the TV finishes starting, else asking for the remote), then play and watch status.wait until the TV reports the title playing.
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
        /// Opens Direct through Samsung's remote socket; allowWait is how long to wait for the TV to accept the phone.
        Task<LaunchResult> SamsungLaunchAsync(string host, TimeSpan allowWait, CancellationToken token);
        /// True once the TV has accepted the phone (it issued a token), so no "Allow" prompt is expected.
        bool SamsungPaired { get; }
        int SendWakeOnLan(string mac, string host);
        /// One sweep of the phone's /24 on Samsung's port 8001 for the TV with this MAC (asleep in standby or just
        /// woken); its Direct address, or null. Used when the address is unknown or the TV moved to a new one.
        Task<TvAddress> FindByMacAsync(string mac, CancellationToken token);
        /// The TV answered at a new address: remember it.
        void Moved(TvAddress address);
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
        /// How long a TV that answered nothing at its known address gets before the phone looks for it elsewhere on
        /// the network. The RU7100 answers on port 8001 about 2-5 s after the wake packet.
        public static readonly TimeSpan WakeAtKnownAddress = TimeSpan.FromSeconds(12);
        /// How long the phone keeps sending the launch: a TV just woken takes a while before its launcher takes commands.
        public static readonly TimeSpan OpenWait = TimeSpan.FromSeconds(60);
        /// How long Direct gets to answer after a launch went through (about 10 s from cold on the RU7100).
        public static readonly TimeSpan AppStartWait = TimeSpan.FromSeconds(20);
        /// How long the TV gets to accept the phone on its socket. The RU7100 answers anywhere from at once to 17 s
        /// later even with a token (measured 2026-11-29), and the first time someone has to choose Allow.
        public static readonly TimeSpan AllowWaitPaired = TimeSpan.FromSeconds(20);
        public static readonly TimeSpan AllowWaitFirst = TimeSpan.FromSeconds(40);
        /// When the phone can't open Direct, how long it waits for the viewer to open it with the remote.
        public static readonly TimeSpan ManualWait = TimeSpan.FromSeconds(120);
        public static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(2);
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
            if (address == null && host.Mac == null)
                return Report(progress, Fail("The TV hasn't been found yet. Turn it on with the remote and open Direct once, so the phone can learn it."));
            var state = new PlayProgress();

            // 1. Is Direct answering already?
            var hello = address == null ? null : await host.HelloAsync(address, TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
            if (hello == null)
            {
                // 2. Is the TV on? Samsung's own API answers while it is on (and on some models in standby).
                Report(progress, Step(state, PlayStep.Waking, "Waking the TV…"));
                var info = address == null ? null : await host.SamsungInfoAsync(address.Host, TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
                if (info != null) host.Learned(info);
                if (info == null || !info.IsOn)
                {
                    var mac = info?.Mac ?? host.Mac;
                    if (mac == null)
                        return Report(progress, Fail("The phone doesn't know how to wake this TV yet. Turn it on with the remote, then try again."));
                    host.SendWakeOnLan(mac, address?.Host);
                    if (address != null)
                        info = await WaitForOnAsync(address, mac, info == null ? WakeAtKnownAddress : WakeWait, token).ConfigureAwait(false);
                    if (info == null)
                    {
                        // Not at the address the phone knew (the router gave the TV a new one), or no address known:
                        // look for the TV by its MAC, waking it again on every sweep.
                        var moved = await WaitAsync(async t =>
                        {
                            host.SendWakeOnLan(mac, address?.Host);
                            return await host.FindByMacAsync(mac, t).ConfigureAwait(false);
                        }, WakeWait, token).ConfigureAwait(false);
                        if (moved == null) return Report(progress, Fail("The TV didn't wake up. Check that it's plugged in, then try again."));
                        address = moved;
                        host.Moved(address);
                        info = await WaitForOnAsync(address, mac, WakeWait, token).ConfigureAwait(false);
                        if (info == null) return Report(progress, Fail("The TV didn't wake up. Check that it's plugged in, then try again."));
                    }
                    host.Learned(info);
                }

                // 3. Open Direct, 4. wait for it.
                state.TvOn = true;
                hello = await OpenAsync(address, state, progress, token).ConfigureAwait(false);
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

        /// Sends the launch until Direct answers, retrying while the TV finishes starting. When the phone can't open
        /// it, says so plainly and waits for the viewer to open Direct with the remote, then carries on.
        private async Task<TvHello> OpenAsync(TvAddress address, PlayProgress state, IProgress<PlayProgress> progress, CancellationToken token)
        {
            Report(progress, Step(state, PlayStep.Opening, host.SamsungPaired ? "Opening Direct…" : "Opening Direct… If the TV asks, choose Allow."));
            var until = host.Now + OpenWait;
            var allowMissing = false;
            while (host.Now < until)
            {
                var paired = host.SamsungPaired;
                var launch = await host.SamsungLaunchAsync(address.Host, paired ? AllowWaitPaired : AllowWaitFirst, token).ConfigureAwait(false);
                if (launch == LaunchResult.Sent)
                {
                    var opened = await WaitAsync(t => host.HelloAsync(address, TimeSpan.FromSeconds(1), t), AppStartWait, token).ConfigureAwait(false);
                    if (opened != null) return opened;
                    continue;   // the TV took the command but Direct didn't come up: send it again
                }
                // Whatever happened, the viewer may have opened Direct meanwhile.
                var hello = await host.HelloAsync(address, TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
                if (hello != null) return hello;
                if (launch == LaunchResult.Denied || (launch == LaunchResult.NotAllowed && !paired))
                {
                    allowMissing = true;
                    break;
                }
                await host.DelayAsync(RetryEvery, token).ConfigureAwait(false);
            }

            Report(progress, Step(state, PlayStep.Opening, allowMissing
                ? "The TV is on. Open Direct with the remote. To let the phone open it, allow Direct Phone in the TV's Device Connection Manager."
                : "The TV is on. Open Direct with the remote."));
            return await WaitAsync(t => host.HelloAsync(address, TimeSpan.FromSeconds(1), t), ManualWait, token).ConfigureAwait(false);
        }

        public static bool Matches(TvSession session, PlayArgs play)
        {
            if (session == null || play == null) return false;
            if (!string.IsNullOrEmpty(play.Query) && play.Query.StartsWith("tt", StringComparison.Ordinal) && session.Id != play.Query) return false;
            if (play.Season != null && play.Episode != null) return session.Season == play.Season && session.Episode == play.Episode;
            return true;
        }

        /// Waits for Samsung's API at this address to say the TV is on, re-sending the wake packet while it says standby.
        private Task<SamsungInfo> WaitForOnAsync(TvAddress address, string mac, TimeSpan limit, CancellationToken token) =>
            WaitAsync(async t =>
            {
                var answer = await host.SamsungInfoAsync(address.Host, TimeSpan.FromSeconds(1), t).ConfigureAwait(false);
                if (answer != null && !answer.IsOn) { host.SendWakeOnLan(mac, address.Host); return null; }
                return answer;
            }, limit, token);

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
