// The phone's one connection to the TV, shared by Home and the now-playing notification: discovery, one open
// status.wait loop (docs/phone-api.md, section 4.1), the snapshot, the commands and Play on TV. Everything it changes
// is changed on the main thread, and listeners hear about it through Changed.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Android.Content;
using Android.Net;
using Android.OS;
using Android.Util;
using Direct.Phone.Client;
using Direct.Phone.Media;
using Newtonsoft.Json;

namespace Direct.Phone.App
{
    public enum LinkState { Searching, Connected, NotFound, Unreachable, NotPaired, Rejected }

    [Flags]
    public enum LinkChange { Link = 1, Status = 2, Snapshot = 4, Play = 8 }

    public sealed class TvLink
    {
        public const string Tag = "DirectPhone";
        private static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(15);
        private readonly Context context;
        private readonly Handler main = new Handler(Looper.MainLooper);
        private readonly HashSet<string> owners = new HashSet<string>();
        private readonly SemaphoreSlim poke = new SemaphoreSlim(0);
        private CancellationTokenSource loop;
        private CancellationTokenSource playing;
        private bool searchedOnce;
        private bool probeNext = true;

        private TvLink(Context context)
        {
            this.context = context;
            Store = new PhoneStore(context);
            Client = new TvClient(PhoneKey.FromAssembly(typeof(TvLink).Assembly)) { Address = Store.CachedAddress ?? Store.ManualAddress };
            Samsung = new SamsungTv { Token = Store.SamsungToken };
            Samsung.TokenIssued += issued => Store.SamsungToken = issued;
            Keys = new SamsungKeys(Samsung, () => Client.Address?.Host);
            Keys.Failed += OnKeysFailed;
            Snapshot = PhoneSnapshot.ParseJson(Store.SnapshotJson);
            TvClient.Trace += line => Log.Debug(Tag, line);
            State = Client.HasKey ? LinkState.Searching : LinkState.NotPaired;
        }

        public static TvLink Instance { get; private set; }

        public static void Init(Context context)
        {
            if (Instance == null) Instance = new TvLink(context.ApplicationContext);
        }

        public PhoneStore Store { get; }
        public TvClient Client { get; }
        public SamsungTv Samsung { get; }
        /// The TV's own remote keys (volume), over one Samsung socket kept open while they're in use.
        public SamsungKeys Keys { get; }
        public LinkState State { get; private set; }
        public string StateMessage { get; private set; }
        public TvHello Hello { get; private set; }
        public PhoneSnapshot Snapshot { get; private set; }
        public StatusUpdate Status { get; private set; }
        private string sessionKey;
        private DateTimeOffset snapshotAt;
        public PlayProgress Progress { get; private set; }
        public PlayArgs ProgressArgs { get; private set; }
        public Tile ProgressTile { get; private set; }

        public string TvName => Hello != null && Hello.HasOwnName ? Hello.DisplayName : Store.TvName ?? Hello?.DisplayName ?? "TV";
        /// What the TV is playing now (a session that has not ended), or null.
        public TvSession Now => State == LinkState.Connected ? Status?.Playback?.Current : null;
        public bool Reachable => State == LinkState.Connected || (State == LinkState.NotPaired && Hello != null);

        /// Raised on the main thread.
        public event Action<LinkChange> Changed;
        /// A short, calm message for the user (raised on the main thread).
        public event Action<string> Message;

        public long PositionNow()
        {
            var status = Status;
            return PlaybackClock.PositionMs(status?.Playback?.Current, status?.ReceivedAt ?? DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        }

        // ---- the loop ----

        /// Home (while on screen) and the media notification (while it shows) each keep the loop running.
        public void Attach(string owner)
        {
            owners.Add(owner);
            // Home back on screen with an old snapshot: ask for a newer one (the TV may have played meanwhile).
            if (owner == "home" && State == LinkState.Connected && HomeFreshness.IsStale(snapshotAt, DateTimeOffset.UtcNow))
                _ = RefreshSnapshotAsync();
            if (loop == null)
            {
                probeNext = true;
                loop = new CancellationTokenSource();
                var token = loop.Token;
                Task.Run(() => RunAsync(token));
            }
            else Poke();
        }

        public void Detach(string owner)
        {
            owners.Remove(owner);
            if (owners.Count == 0 && loop != null)
            {
                loop.Cancel();
                loop = null;
            }
        }

        /// The next search also probes the subnet (a pull to refresh while the TV is not found).
        public void RequestProbe()
        {
            probeNext = true;
            Poke();
        }

        /// Ends a wait in the loop early (a new address, the TV just woke, a pull to refresh).
        public void Poke()
        {
            if (poke.CurrentCount == 0) poke.Release();
        }

        private async Task RunAsync(CancellationToken token)
        {
            int? seq = null;
            var failures = 0;
            var waitSupported = true;
            var needSearch = true;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    if (needSearch)
                    {
                        if (!searchedOnce) OnMain(() => SetState(Client.HasKey ? LinkState.Searching : LinkState.NotPaired, null));
                        var found = await DiscoverAsync(token).ConfigureAwait(false);
                        searchedOnce = true;
                        if (found == null)
                        {
                            Log.Info(Tag, "TV not found (cached " + (Client.Address?.ToString() ?? "none") + ", manual " + (Store.ManualAddress?.ToString() ?? "none") + ")");
                            OnMain(() =>
                            {
                                Hello = null;
                                SetState(Client.HasKey ? (Client.Address == null ? LinkState.NotFound : LinkState.Unreachable) : LinkState.NotPaired, null);
                            });
                            await PauseAsync(RetryEvery, token).ConfigureAwait(false);
                            continue;
                        }
                        needSearch = false;
                        seq = null;
                        failures = 0;
                        if (Client.HasKey) _ = RefreshSnapshotAsync();
                    }
                    if (!Client.HasKey)
                    {
                        OnMain(() => SetState(LinkState.NotPaired, null));
                        await PauseAsync(TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
                        needSearch = true;
                        continue;
                    }

                    var result = waitSupported
                        ? await Client.StatusWaitAsync(seq, 20000, token).ConfigureAwait(false)
                        : await Client.StatusAsync(token).ConfigureAwait(false);
                    if (result.Ok)
                    {
                        failures = 0;
                        var update = waitSupported
                            ? StatusUpdate.Parse(result.Result, DateTimeOffset.UtcNow)
                            : new StatusUpdate { Seq = 0, Playback = TvPlayback.Parse(result.Result?["playback"]) ?? new TvPlayback(), ReceivedAt = DateTimeOffset.UtcNow };
                        if (update != null)
                        {
                            // seq restarts at 1 when the TV app restarts: compare with !=, never >.
                            seq = update.Seq;
                            OnMain(() =>
                            {
                                SetState(LinkState.Connected, null);
                                ApplyStatus(update);
                            });
                        }
                        if (!waitSupported) await PauseAsync(TimeSpan.FromSeconds(3), token).ConfigureAwait(false);
                        continue;
                    }
                    if (result.Code == "unknown_command" && waitSupported)
                    {
                        // A TV app from before status.wait: poll status instead.
                        Log.Info(Tag, "status.wait is not available on this TV; polling status");
                        waitSupported = false;
                        continue;
                    }
                    if (result.Code == "unauthorized")
                    {
                        OnMain(() => SetState(LinkState.Rejected, "The TV didn't accept this phone's key."));
                        await PauseAsync(RetryEvery, token).ConfigureAwait(false);
                        continue;
                    }
                    // Any other failure: wait 2 s and retry; after 3 in a row the TV counts as unreachable.
                    if (++failures >= 3)
                    {
                        Log.Info(Tag, "TV unreachable: " + result.Code + " " + result.Message);
                        OnMain(() =>
                        {
                            Hello = null;
                            SetState(LinkState.Unreachable, null);
                            ApplyStatus(null);
                        });
                        needSearch = true;
                        continue;
                    }
                    await PauseAsync(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
                }
            }
            catch (System.OperationCanceledException) { }
            catch (Exception error)
            {
                Log.Error(Tag, "TV loop stopped: " + error);
            }
        }

        private async Task PauseAsync(TimeSpan delay, CancellationToken token)
        {
            while (poke.CurrentCount > 0) poke.Wait(0);
            await poke.WaitAsync(delay, token).ConfigureAwait(false);
        }

        private async Task<DiscoveryResult> DiscoverAsync(CancellationToken token)
        {
            var discovery = new TvDiscovery((address, timeout, t) => Client.HelloAsync(address, timeout, t));
            var cached = Client.Address ?? Store.CachedAddress;
            // The subnet probe (253 hosts) runs on the first search and when asked; retries try the known addresses only.
            var local = probeNext ? LocalWifiAddress() : null;
            probeNext = false;
            var found = await discovery.FindAsync(cached, local, Store.ManualAddress, token).ConfigureAwait(false);
            if (found == null) return null;
            Log.Info(Tag, "TV found at " + found.Address + " (" + found.Source + ")");
            Client.Address = found.Address;
            Store.CachedAddress = found.Address;
            if (found.Hello.HasOwnName) Store.TvName = found.Hello.DisplayName;
            Store.Mac = found.Hello.Mac;
            OnMain(() =>
            {
                Hello = found.Hello;
                Raise(LinkChange.Link);
            });
            await LearnFromSamsungAsync(found.Address, found.Hello, token).ConfigureAwait(false);
            return found;
        }

        /// Samsung's own API (port 8001) gives the TV's real name (Tizen's /hello always says "TV") and its MAC.
        private async Task LearnFromSamsungAsync(TvAddress address, TvHello hello, CancellationToken token)
        {
            if (hello.HasOwnName && (hello.Mac != null || Store.Mac != null)) return;
            var info = await Samsung.InfoAsync(address.Host, TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
            if (info == null) return;
            if (info.Mac != null) Store.Mac = info.Mac;
            if (!hello.HasOwnName && info.Name != null)
            {
                Store.TvName = info.Name;
                OnMain(() => Raise(LinkChange.Link));
            }
        }

        /// The phone's IPv4 address on Wi-Fi or Ethernet (never cellular: probing a carrier's subnet is pointless).
        private IPAddress LocalWifiAddress()
        {
            try
            {
                var cm = (ConnectivityManager)context.GetSystemService(Context.ConnectivityService);
                var network = cm.ActiveNetwork;
                var caps = network == null ? null : cm.GetNetworkCapabilities(network);
                if (caps == null || !(caps.HasTransport(TransportType.Wifi) || caps.HasTransport(TransportType.Ethernet))) return null;
                var props = cm.GetLinkProperties(network);
                foreach (var link in props?.LinkAddresses ?? new List<LinkAddress>())
                    if (link.Address is Java.Net.Inet4Address v4 && !v4.IsLoopbackAddress && IPAddress.TryParse(v4.HostAddress, out var ip))
                        return ip;
            }
            catch (Exception error)
            {
                Log.Warn(Tag, "no local address: " + error.Message);
            }
            return null;
        }

        // ---- state ----

        private void SetState(LinkState state, string message)
        {
            if (State == state && StateMessage == message) return;
            State = state;
            StateMessage = message;
            Raise(LinkChange.Link | LinkChange.Status);
        }

        private void ApplyStatus(StatusUpdate update)
        {
            Status = update;
            Raise(LinkChange.Status);
            if (Now != null) NowPlayingService.Ensure(context);
            // Continue watching learns what was watched on the TV only from a new snapshot.
            var key = HomeFreshness.SessionKey(update?.Playback?.Current);
            if (HomeFreshness.SessionMovedOn(sessionKey, key))
                main.PostDelayed(() => _ = RefreshSnapshotAsync(), (long)HomeFreshness.AfterSessionDelay.TotalMilliseconds);
            sessionKey = key;
        }

        private void Raise(LinkChange change)
        {
            try { Changed?.Invoke(change); }
            catch (Exception error) { Log.Error(Tag, "listener failed: " + error); }
        }

        private void Say(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            OnMain(() => Message?.Invoke(text));
        }

        private void OnMain(Action action)
        {
            if (Looper.MyLooper() == Looper.MainLooper) action();
            else main.Post(action);
        }

        // ---- snapshot ----

        public async Task<bool> RefreshSnapshotAsync()
        {
            if (!Client.HasKey || Client.Address == null) return false;
            var result = await Client.SnapshotAsync(Snapshot?.Version, CancellationToken.None).ConfigureAwait(false);
            if (!result.Ok)
            {
                Log.Info(Tag, "snapshot: " + result.Code + " " + result.Message);
                return false;
            }
            var snapshot = PhoneSnapshot.Parse(result.Result);
            if (snapshot == null) return false;
            snapshotAt = DateTimeOffset.UtcNow;
            if (snapshot.Unchanged && Snapshot != null) return true;
            var json = result.Result.ToString(Formatting.None);
            Store.SnapshotJson = json;
            OnMain(() =>
            {
                Snapshot = snapshot;
                Raise(LinkChange.Snapshot);
            });
            return true;
        }

        // ---- commands (the remote, the notification) ----

        public async Task<bool> SendAsync(Func<CancellationToken, Task<TvResult>> call, string failure = null)
        {
            TvResult result;
            try { result = await call(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception error)
            {
                Log.Warn(Tag, "command failed: " + error.Message);
                result = TvResult.Failure("unreachable", "The TV isn't answering.");
            }
            if (!result.Ok)
            {
                Say(failure ?? result.Message);
                Poke();
            }
            return result.Ok;
        }

        /// The TV's volume, one step like the remote's button: up for a positive direction, down for a negative one.
        public void Volume(int direction)
        {
            if (direction == 0) return;
            Keys.Press(direction > 0 ? TvKeys.VolumeUp : TvKeys.VolumeDown);
        }

        /// Holds the TV's volume key down until VolumeRelease: the TV repeats it at its own pace, like a held remote.
        public void VolumeHold(int direction)
        {
            if (direction == 0) return;
            Keys.Hold(direction > 0 ? TvKeys.VolumeUp : TvKeys.VolumeDown);
        }

        public void VolumeRelease() => Keys.Release();

        public void ToggleMute() => Keys.Press(TvKeys.Mute);

        private void OnKeysFailed(LaunchResult result)
        {
            switch (result)
            {
                case LaunchResult.NotAllowed:
                    Say("Choose Allow on the TV so the phone can change its volume.");
                    break;
                case LaunchResult.Denied:
                    Say("The TV refused the phone. Allow \"" + SamsungRemote.ClientName + "\" in the TV's Device Connection Manager.");
                    break;
                default:
                    Say("The TV's volume isn't reachable right now.");
                    break;
            }
        }

        public void TogglePause()
        {
            var session = Now;
            if (session == null) return;
            var resume = !session.IsPlaying;
            Optimistic(s => s.State = resume ? "PLAYING" : "PAUSED");
            _ = SendAsync(t => resume ? Client.ResumeAsync(t) : Client.PauseAsync(t));
        }

        public void SeekBy(int seconds)
        {
            var session = Now;
            if (session == null) return;
            SeekTo(PositionNow() + seconds * 1000L);
        }

        public void SeekTo(long positionMs)
        {
            var session = Now;
            if (session == null) return;
            if (session.DurationMs > 0) positionMs = Math.Min(positionMs, Math.Max(0, session.DurationMs - 1000));
            positionMs = Math.Max(0, positionMs);
            Optimistic(s => s.PositionMs = positionMs);
            _ = SendAsync(t => Client.SeekAsync(positionMs / 1000.0, t));
        }

        public void NextEpisode()
        {
            var next = PlayArgs.NextEpisode(Now);
            if (next == null) return;
            _ = SendAsync(t => Client.PlayAsync(next, t), "The TV couldn't start the next episode.");
        }

        public void SetStopAfterCurrent(bool enabled)
        {
            if (Now == null) return;
            Optimistic(s => s.StopAfterCurrent = enabled);
            _ = SendAsync(t => Client.StopAfterCurrentAsync(enabled, t));
        }

        public void SelectAudio(int index)
        {
            Optimistic(s => s.SelectedAudio = index);
            _ = SendAsync(t => Client.SelectAudioAsync(index, t));
        }

        public void SelectSubtitle(int index)
        {
            Optimistic(s => s.SelectedSubtitle = index);
            _ = SendAsync(t => Client.SelectSubtitleAsync(index, t));
        }

        public async void AddToList(Tile tile)
        {
            if (tile == null) return;
            if (await SendAsync(t => Client.LibraryAddAsync(tile.Id, t)).ConfigureAwait(false)) Say("Added " + tile.Name + " to My list");
        }

        /// kind: thumbs_up | thumbs_down | not_interested.
        public async void Feedback(Tile tile, string kind)
        {
            if (tile == null) return;
            if (await SendAsync(t => Client.FeedbackAsync(tile.Id, tile.Type, kind, t)).ConfigureAwait(false))
                Say(kind == "thumbs_up" ? "Glad you like it. Your TV will show more like it."
                    : kind == "thumbs_down" ? "Got it. Your TV will show fewer like it."
                    : "Got it. " + tile.Name + " won't be suggested again.");
        }

        /// Applies a command's effect at once (the next status.wait answer confirms or corrects it).
        private void Optimistic(Action<TvSession> change)
        {
            var status = Status;
            var session = status?.Playback?.Current;
            if (session == null) return;
            session.PositionMs = PositionNow();
            change(session);
            Status = new StatusUpdate { Seq = status.Seq, Playback = status.Playback, ReceivedAt = DateTimeOffset.UtcNow };
            Raise(LinkChange.Status);
        }

        // ---- Play on TV ----

        public void Play(PlayArgs args, Tile tile)
        {
            if (args == null) return;
            playing?.Cancel();
            var cts = new CancellationTokenSource();
            playing = cts;
            ProgressArgs = args;
            ProgressTile = tile;
            Progress = new PlayProgress { Step = PlayStep.Starting, Text = "Starting " + (args.Name ?? "playback") + "…", TvOn = Reachable, AppOpen = Reachable };
            Raise(LinkChange.Play);
            var reporter = new MainProgress(this, cts);
            Task.Run(async () =>
            {
                PlayProgress last;
                try { last = await new PlayOnTv(new PlayHost(this)).RunAsync(args, reporter, cts.Token).ConfigureAwait(false); }
                catch (System.OperationCanceledException) { return; }
                catch (Exception error)
                {
                    Log.Error(Tag, "Play on TV failed: " + error);
                    last = new PlayProgress { Step = PlayStep.Failed, Text = "Something went wrong. Try again." };
                    ((IProgress<PlayProgress>)reporter).Report(last);
                }
                if (last.Step == PlayStep.Playing)
                {
                    Poke();
                    _ = RefreshSnapshotAsync();
                    main.PostDelayed(() => { if (playing == cts) ClearProgress(); }, 1500);
                }
            });
        }

        public void CancelPlay(bool stopTv)
        {
            var started = Progress?.Step == PlayStep.Starting;
            playing?.Cancel();
            playing = null;
            ClearProgress();
            PlayNotifier.Cancel(context);
            if (stopTv && started) _ = SendAsync(t => Client.StopAsync(t));
        }

        public void ClearProgress()
        {
            if (Progress == null) return;
            Progress = null;
            ProgressArgs = null;
            ProgressTile = null;
            Raise(LinkChange.Play);
        }

        private sealed class MainProgress : IProgress<PlayProgress>
        {
            private readonly TvLink link;
            private readonly CancellationTokenSource owner;

            public MainProgress(TvLink link, CancellationTokenSource owner)
            {
                this.link = link;
                this.owner = owner;
            }

            public void Report(PlayProgress value)
            {
                link.OnMain(() =>
                {
                    if (link.playing != owner) return;
                    link.Progress = value;
                    link.Raise(LinkChange.Play);
                    PlayNotifier.Show(link.context, link.ProgressArgs?.Name, value);
                });
            }
        }

        private sealed class PlayHost : IPlayOnTvHost
        {
            private readonly TvLink link;

            public PlayHost(TvLink link) { this.link = link; }

            public TvAddress Address => link.Client.Address ?? link.Store.CachedAddress ?? link.Store.ManualAddress;
            public string Mac => link.Hello?.Mac ?? link.Store.Mac;
            public DateTimeOffset Now => DateTimeOffset.UtcNow;

            public async Task<TvHello> HelloAsync(TvAddress address, TimeSpan timeout, CancellationToken token)
            {
                var hello = await link.Client.HelloAsync(address, timeout, token).ConfigureAwait(false);
                if (hello != null && link.State != LinkState.Connected)
                {
                    link.Client.Address = address;
                    link.Poke();
                }
                return hello;
            }

            public Task<SamsungInfo> SamsungInfoAsync(string host, TimeSpan timeout, CancellationToken token) => link.Samsung.InfoAsync(host, timeout, token);
            public bool SamsungPaired => !string.IsNullOrEmpty(link.Samsung.Token);

            public async Task<LaunchResult> SamsungLaunchAsync(string host, TimeSpan allowWait, CancellationToken token)
            {
                var result = await link.Samsung.LaunchAsync(host, allowWait, token).ConfigureAwait(false);
                Log.Info(Tag, "Samsung launch: " + result);
                return result;
            }

            public int SendWakeOnLan(string mac, string host)
            {
                var sent = WakeOnLan.Send(mac, host);
                Log.Info(Tag, "Wake-on-LAN: " + sent + " packets for " + mac);
                return sent;
            }

            public async Task<TvAddress> FindByMacAsync(string mac, CancellationToken token)
            {
                var local = link.LocalWifiAddress();
                if (local == null) return null;
                var found = await TvDiscovery.FindSamsungByMacAsync(local, mac, (h, timeout, t) => link.Samsung.InfoAsync(h, timeout, t), token).ConfigureAwait(false);
                if (found != null) Log.Info(Tag, "TV found by its MAC at " + found);
                return found;
            }

            public void Moved(TvAddress address)
            {
                link.Client.Address = address;
                link.Store.CachedAddress = address;
            }

            public Task<TvResult> PlayAsync(PlayArgs play, CancellationToken token)
            {
                if (link.Client.Address == null) link.Client.Address = Address;
                return link.Client.PlayAsync(play, token);
            }

            public Task<TvResult> StatusWaitAsync(int? sinceSeq, int timeoutMs, CancellationToken token) => link.Client.StatusWaitAsync(sinceSeq, timeoutMs, token);
            public void Learned(SamsungInfo info) => link.Store.Mac = info?.Mac;
            public Task DelayAsync(TimeSpan delay, CancellationToken token) => Task.Delay(delay, token);
        }

        // ---- the TV sheet ----

        /// The address typed in the TV sheet: remembered, tried at once, and used from now on when it answers.
        public async Task<bool> UseManualAddressAsync(TvAddress address)
        {
            Store.ManualAddress = address;
            if (address == null) return false;
            var hello = await Client.HelloAsync(address, TimeSpan.FromSeconds(3), CancellationToken.None).ConfigureAwait(false);
            if (hello == null) return false;
            Client.Address = address;
            Store.CachedAddress = address;
            if (hello.HasOwnName) Store.TvName = hello.DisplayName;
            Store.Mac = hello.Mac;
            OnMain(() =>
            {
                Hello = hello;
                Raise(LinkChange.Link);
            });
            await LearnFromSamsungAsync(address, hello, CancellationToken.None).ConfigureAwait(false);
            Poke();
            return true;
        }

        /// Searches again, the whole subnet included. The last address stays saved: it is tried first, and Play on TV
        /// needs it (with the MAC) to wake a TV that is asleep, which no search can find.
        public void SearchAgain()
        {
            Client.Address = null;
            searchedOnce = false;
            probeNext = true;
            OnMain(() => SetState(Client.HasKey ? LinkState.Searching : LinkState.NotPaired, null));
            if (loop != null)
            {
                // Restart the loop so it begins with a search.
                loop.Cancel();
                loop = new CancellationTokenSource();
                var token = loop.Token;
                Task.Run(() => RunAsync(token));
            }
        }
    }
}
