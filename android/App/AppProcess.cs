// The Android TV app's composition root: a port of probe/Program.cs. It composes the remote UI (core/Ui through
// AndroidUiHost), the playback session engine (core/Playback on Media3 and the on-device torrent engine) and the agent
// API (core/Api) through core/App's AppHost, so remote keys and MCP commands drive the same session.
//
// Unlike Tizen, where Program is both the process and the window, an Android Activity can be destroyed and created
// again while the process lives. Everything bound to the process (the media endpoint on 45550, the API on 45551, the
// torrent listen ports, AppHost and its PlaybackSession, the player) is built once here; each MainActivity only brings
// its views (the video SurfaceView and the UI stage) and a UI host attached to the same AppHost.
//
// Ports this process opens (all but the torrent ports on loopback only):
//   45550       torrent media endpoint for the player (TorrentMediaServer on MiniHttpServer; 127.0.0.1 and ::1)
//   45551       agent API (only when the package embeds API keys)
//   45552       the phone companion's API on every interface (only when an embedded key is a lan key; docs/phone-api.md)
//   27492, 29317 or 31846 (the first free; IPv6 TCP may take the next port up): torrent TCP/uTP/DHT listen ports,
//               mapped on the router with UPnP / NAT-PMP when one answers
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Net.Wifi;
using Android.OS;
using Ru7100.Core.Api;
using Ru7100.Core.App;
using Ru7100.Core.Ui;
using Ru7100.Droid.Player;
using Ru7100.Droid.Ui;
using Ru7100Probe;
using LaunchProfile = Ru7100.TvUi.LaunchProfile;

namespace Ru7100.Droid.App
{
    internal static class AppProcess
    {
        /// Development transport: loopback only, reached through `adb forward tcp:45551 tcp:45551` (the TV's port).
        private const string ApiPrefix = "http://127.0.0.1:45551/";
        private const string KeysResource = "Ru7100Probe.api-keys.json";
        /// Idle torrent data kept for quick re-opens (binge, failover back, restore), as on the TV. The stream itself is
        /// the rolling RAM cache (160 MB by default, TorrentSourceSettings), so a movie never fills storage.
        private const long IdleCacheBudgetBytes = 512L * 1024 * 1024;
        private static readonly TimeSpan TrimDelay = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan WarmDelay = TimeSpan.FromSeconds(4);

        private static readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        private static readonly DateTime processStart = SafeProcessStart();
        private static readonly List<string> early = new List<string>();
        private static Action<string> appLog;
        /// Set on the thread copying the early start-up lines into AppHost's tail, so only those copies skip the log
        /// file and logcat (they are already there); lines other threads write meanwhile are kept.
        [ThreadStatic] private static bool replaying;
        private static string tracePath;

        private static Context appContext;
        private static string data;
        private static Media3PlayerBackend player;
        private static DeferredSourceOpener openerSource;
        private static TorrentSourceOpener opener => openerSource?.IfCreated;
        private static Task init;
        private static AppHost app;
        private static AndroidDispatcher dispatcher;
        private static ApiHttpServer api;
        /// The phone companion's listener on the LAN (port 45552, lan keys only); null without a lan key.
        private static ApiHttpServer lan;
        private static LaunchSoundPlayer launchSound;
        private static WifiManager.MulticastLock multicast;
        private static readonly UiDevToolsProxy devTools = new UiDevToolsProxy();
        private static bool devToolsRegistered;
        private static bool backgroundServicesStarted;
        private static bool restoreOffered;
        private static bool servicesReady;
        /// The launch intro (with its sound and the GC settings around it) has been started: once per process. A UI
        /// built again for a later Activity opens Home as it is, like the TV's resume after Back.
        private static bool introStarted;

        // The current Activity and what belongs to it (main thread only).
        private static MainActivity activity;
        /// The Activity whose window holds `ui` and `trailers` (it can differ from `activity` while a new Activity is
        /// being created and the old one is not yet destroyed).
        private static MainActivity uiOwner;
        private static AndroidUiHost ui;
        private static AndroidTrailerPlayer trailers;
        private static bool backgrounded;
        private static bool stopped;
        private static bool paused;   // between onPause and onResume of the current Activity
        private static bool trimmed;
        private static LoopRunnable trimTask;

        public static Media3PlayerBackend Player => player;
        public static AppHost App => app;

        /// The process has already shown its UI (services built, intro started): a new Activity attaches at once and
        /// needs no launch splash.
        public static bool Warm => introStarted;

        private static DateTime SafeProcessStart()
        {
            try { return System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime(); }
            catch (Exception) { return DateTime.UtcNow; }
        }

        private static int SafePid()
        {
            try { return Android.OS.Process.MyPid(); }
            catch (Exception) { return -1; }
        }

        /// Start-up lines with the time since the process started. They go to the app's log once AppHost exists
        /// (buffered until then and copied in, so dev.diagnostics shows where launch time goes), and FATAL lines also
        /// to startup.log in the app's external files folder (readable with adb without run-as).
        internal static void Trace(string line)
        {
            try
            {
                LaunchProfile.Mark(line);
                if (line == "intro: done")
                {
                    LaunchProfile.StopAfter(4000);
                    SetLatency(System.Runtime.GCLatencyMode.Interactive);
                }
                line = "+" + (long)(DateTime.UtcNow - processStart).TotalMilliseconds + " ms " + line;
                var sink = appLog;
                if (sink != null) sink(line);
                else
                {
                    lock (early) early.Add(line);
                    AppLog.Write(line);
                }
                if (tracePath != null && line.IndexOf("FATAL", StringComparison.Ordinal) >= 0)
                    File.AppendAllText(tracePath, DateTime.UtcNow.ToString("O") + " " + line + "\n");
            }
            catch (Exception) { }
        }

        /// The TV's GC latency switch around the intro; the Mono runtime may not support it, which costs nothing.
        private static void SetLatency(System.Runtime.GCLatencyMode mode)
        {
            try { System.Runtime.GCSettings.LatencyMode = mode; }
            catch (Exception) { }
        }

        // ---------------- process start (Application.OnCreate) ----------------

        public static void InitProcess(Application application)
        {
            // Start-up runs many small reads on pool threads at once: give the pool enough threads up front.
            ThreadPool.SetMinThreads(12, 12);
            LaunchProfile.ProcessMs = () => (long)(DateTime.UtcNow - processStart).TotalMilliseconds;
            appContext = application.ApplicationContext ?? application;
            data = appContext.FilesDir.AbsolutePath;
            AppLog.Start(data);
            try
            {
                var external = appContext.GetExternalFilesDir(null)?.AbsolutePath;
                if (external != null)
                {
                    Directory.CreateDirectory(external);
                    tracePath = Path.Combine(external, "startup.log");
                    File.WriteAllText(tracePath, "");
                }
            }
            catch (Exception) { }
            WatchForCrashes();
            Trace("create: begin");
            // Newtonsoft's first typed read and the HTTP stack load many assemblies on first use: do that now on an idle
            // core, so the services and the start-up reads don't pay for it on their critical path.
            Task.Run(() =>
            {
                try
                {
                    Newtonsoft.Json.JsonConvert.DeserializeObject<Dictionary<string, string>>("{\"a\":\"b\"}");
                    Newtonsoft.Json.Linq.JObject.Parse("{\"a\":[1]}");
                    using (new System.Net.Http.HttpClientHandler()) { }
                    Trace("warm-up: json + http loaded");
                }
                catch (Exception) { }
            });
            StartRunLog();
            launchSound = new LaunchSoundPlayer(appContext, line => Trace(line));
        }

        // ---------------- activity attach ----------------

        /// Activity.OnCreate. The first Activity of the process builds the composition (the player on the main thread,
        /// the services on the pool, then the UI back on the main thread); a later one attaches its views to it.
        public static void Attach(MainActivity owner, Android.Views.SurfaceView surface)
        {
            // A relaunch can create the new Activity before the old (finishing) one is destroyed: its UI goes now, so the
            // new window gets its own host, and the old Activity's late callbacks are ignored from here on.
            if (activity != null && activity != owner)
                ReleaseUi("superseded");
            activity = owner;
            if (player == null)
            {
                Trace("create: player");
                player = new Media3PlayerBackend(owner, surface, line => AppLog.Write("player: " + line));
                player.TunnelingEnabled = File.Exists(Path.Combine(data, "player-tunneling"));   // an empty flag file turns tunnelled playback on
                player.StateChanged += (_, state) => activity?.OnPlayerState(state);
                dispatcher = new AndroidDispatcher();
                // Player commands from core threads wait out the launch intro's held beats, as on the TV.
                player.Post = dispatcher.Post;
                Task.Run(() =>
                {
                    try { CreateServices(); }
                    catch (Exception error)
                    {
                        Trace("FATAL services: " + error);
                        MainLooper.Handler.Post(() => activity?.ShowFatal(error));
                        return;
                    }
                    MainLooper.Handler.Post(() =>
                    {
                        servicesReady = true;
                        if (activity != null) CreateUi(activity);
                    });
                });
                return;
            }
            Trace("activity: attached again");
            player.AttachSurface(surface);
            owner.OnPlayerState(player.State);
            if (servicesReady)
                CreateUi(owner);
        }

        /// Activity.OnDestroy: release what belongs to that Activity; the process composition stays.
        public static void Detach(MainActivity owner, Android.Views.SurfaceView surface)
        {
            player?.DetachSurface(surface);
            if (owner == uiOwner)
                ReleaseUi("destroyed");
            if (owner == activity)
                activity = null;
        }

        /// Main thread: disposes the UI host and trailer player of the Activity that owns them.
        private static void ReleaseUi(string why)
        {
            if (ui == null && trailers == null)
                return;
            Trace("ui: released (" + why + ")");
            devTools.Target = null;
            if (player != null) player.BeforeMainPlayback = null;
            if (ui != null) app?.DetachShell(ui.Shell);   // no session attach or restore offer reaches a disposed shell
            try { ui?.Dispose(); } catch (Exception error) { Trace("ui dispose: " + error.Message); }
            try { trailers?.Dispose(); } catch (Exception error) { Trace("trailers dispose: " + error.Message); }
            ui = null;
            trailers = null;
            uiOwner = null;
        }

        private static void CreateServices()
        {
            // The torrent engine is built on first use or by the warm-up after Home shows (StartBackgroundServices).
            // The media endpoint the player reads from (process-long, MiniHttpServer): listener lifecycle and faults.
            MediaEndpoint.Log = line => Trace("http " + line);
            var utp = !File.Exists(Path.Combine(data, "utp-off"));   // an empty "utp-off" file in the data folder turns uTP off (A/B)
            openerSource = new DeferredSourceOpener(() =>
            {
                Trace("create: opener");
                var built = new TorrentSourceOpener(new TorrentSourceSettings
                {
                    RootDirectory = Path.Combine(data, "media"),
                    IdleCacheBudgetBytes = IdleCacheBudgetBytes,
                    EnableUtp = utp,
                    // TorrentSourceOpener prefixes its lines with "torrent: " itself.
                    Log = line => { var host = app; if (host != null) host.Log(line); else AppLog.Write(line); },
                });
                Trace("create: opener done");
                return built;
            });
            Trace("create: apphost");
            var store = new FileKeyValueStore(Path.Combine(data, "store"));
            app = NewAppHost(new AppPlatform
            {
                Store = store,
                Player = player,
                Opener = openerSource,
                Dispatcher = dispatcher,
                // One HTTP handler for add-ons, the Stremio API, subtitles and extras (connections and TLS are reused).
                Http = new System.Net.Http.HttpClientHandler(),
                Log = line => { if (!replaying) AppLog.Write(line); },   // replaying: this thread is copying early lines
                // Cheap by default (safe to poll during playback); {"full": true} adds the storage scan and the UI stacking dump.
                Diagnostics = () => new
                {
                    mediaHttp = MediaEndpoint.StatsOf(TorrentMediaServer.Port), apiHttp = api?.Stats,
                    cacheMb = (opener?.CacheAllocatedBytes ?? 0) / (1024 * 1024), activeTorrents = opener?.ActiveTorrents ?? 0,
                    torrentNetwork = opener?.NetworkSummary, torrentNet = opener?.NetworkHealth, torrentConnections = opener?.ConnectionSummary,
                    dataDirectory = data, lastCrash = ProcessInfo.ReadLastCrash(data), previousExit = ProcessInfo.PreviousExit,
                    previousExitReason = ProcessInfo.PreviousExitReason,
                    expectedUnobserved = ProcessInfo.ExpectedUnobserved, rssMb = ProcessInfo.ReadRssMb(),
                    launchProfile = LaunchProfile.Snapshot(), ui = UiDiagnostics(false), player = player?.Diagnostics,
                    device = ProcessInfo.Device(appContext), multicastLock = multicast?.IsHeld == true,
                },
                FullDiagnostics = () => new
                {
                    activeTorrents = opener?.ActiveTorrents ?? 0, torrentNetwork = opener?.NetworkSummary, torrentNet = opener?.NetworkHealth,
                    torrentConnections = opener?.ConnectionSummary, dataDirectory = data, storage = ProcessInfo.StorageReport(data),
                    lastCrash = ProcessInfo.ReadLastCrash(data), previousExit = ProcessInfo.PreviousExit,
                    expectedUnobserved = ProcessInfo.ExpectedUnobserved, rssMb = ProcessInfo.ReadRssMb(),
                    launchProfile = LaunchProfile.Snapshot(), ui = UiDiagnostics(true), player = player?.Diagnostics,
                    device = ProcessInfo.Device(appContext),
                },
            });
            Trace("create: apphost done");
            // Start-up reads begin now, while the UI is being built on the main thread.
            init = Task.Run(async () =>
            {
                try { await app.InitializeAsync(lifetime.Token).ConfigureAwait(false); }
                catch (Exception error) { Trace("init: " + error); }
                Trace("init: done");
            });
        }

        private static AppHost NewAppHost(AppPlatform platform)
        {
            var host = new AppHost(platform);
            appLog = host.Log;
            lock (early)
            {
                // Already in logcat and the file: copy them into the host's tail only.
                replaying = true;
                try { foreach (var line in early) host.Log(line); }
                finally { replaying = false; }
                early.Clear();
            }
            return host;
        }

        private static object UiDiagnostics(bool full)
        {
            var host = ui;
            if (host == null) return null;
            try { return host.Diagnostics(full); }
            catch (Exception error) { return "ui diagnostics failed: " + error.GetType().Name + " " + error.Message; }
        }

        /// Main thread. Builds the UI for `owner`: the trailer player, the UI host and Home, with the launch intro the
        /// first time in the process.
        private static void CreateUi(MainActivity owner)
        {
            if (owner != activity || owner.IsFinishing || owner.IsDestroyed || ui != null)
                return;
            owner.StopBreathing();   // building the UI holds the main thread: settle the splash first so it never hitches
            var cold = !introStarted;
            Trace(cold ? "create: ui" : "create: ui (warm)");
            uiOwner = owner;
            try
            {
                trailers = new AndroidTrailerPlayer(owner, dispatcher, () => player.IsBusy, player.ReleaseIfIdle, line => Trace(line));
                trailers.Suspended = paused;   // the services can finish while the Activity is already paused
            }
            catch (Exception error)
            {
                // Previews off (still art), the rest of the app unaffected.
                Trace("trailers unavailable: " + error.GetType().Name + " " + error.Message);
                trailers = null;
            }
            // The trailer must give up its decoder and sound before the main player is built: an immediate stop with no
            // fade through AndroidTrailerGate (Tizen's TrailerGate), set by the live AndroidTrailerPlayer.
            player.BeforeMainPlayback = () =>
            {
                try { AndroidTrailerGate.BeforeMainPlayback?.Invoke(); }
                catch (Exception error) { Trace("trailer stop: " + error.Message); }
            };
            // Packaged images (the APK's assets, from probe/shared/res): no network, nothing to fail.
            app.Ui.ResourceUrl = relative => "asset:///" + relative.TrimStart('/');
            app.Ui.LaunchSound = () => launchSound?.Play();
            try
            {
                ui = new AndroidUiHost(owner, app.Ui, Path.Combine(data, "posters"), owner.ExitToBackground, trailers);
                ui.Trace = Trace;
                ui.SetHidden(stopped);   // built while the Activity is already hidden: the tick rests until onStart
                owner.SetStage(ui.View);
                app.AttachShell(ui.Shell);
                devTools.Target = ui;
                if (!devToolsRegistered)
                {
                    UiDevCommands.Register(app.Router, devTools);
                    devToolsRegistered = true;
                }
                if (cold)
                {
                    introStarted = true;
                    // Start the intro with a clean heap (fewer collections mid-animation) and keep blocking collections
                    // rare until it is done (restored on "intro: done").
                    GC.Collect();
                    SetLatency(System.Runtime.GCLatencyMode.SustainedLowLatency);
                    var host = ui;
                    ui.Start(new HomeViewModel().WithLaunchIntro(() => OfferRestoreWhenReady(host), init));
                    // One shell tick now, while the splash is still static: the first tick compiles Home's tick paths,
                    // which otherwise land on the intro's first beat.
                    LaunchProfile.Timed("warm tick", () => ui.Shell.Tick());
                }
                else
                {
                    // A later Activity (a relaunch after Back): Home as a resume, with no intro, sound or GC switch.
                    ui.Start(new HomeViewModel());
                    // A session still active gets its player screen back (AttachShell only records it as running, so
                    // AppHost's own attach, which waits for a session to start, never fires for it).
                    if (app.Session.GetStatus().Active)
                        ui.Shell.AttachPlayer();
                    // The first Activity went before its offer reached a live UI (gone during the intro or before
                    // the start-up reads finished): this one makes it.
                    if (!restoreOffered)
                        OfferRestoreWhenReady(ui);
                    ui.Shell.Tick();
                }
                ui.Repaint();
                owner.HideSplashAfterNextFrame();
                Trace("ui: home shown");
            }
            catch (Exception error)
            {
                Trace("FATAL ui start: " + error);
                owner.ShowFatal(error);
            }
            finally
            {
                // The API and the torrent engine also run when the UI failed: the agent can still read diagnostics.
                StartBackgroundServices();
            }
        }

        /// Once the start-up reads are in: offers to resume the last session (AppHost.OfferRestore). Once per process,
        /// and only to the UI host that asked while it is still the live one; if that host is gone, the next one asks.
        private static void OfferRestoreWhenReady(AndroidUiHost host)
        {
            init.ContinueWith(_ => dispatcher.Post(() =>
            {
                if (lifetime.IsCancellationRequested || restoreOffered || host == null || host != ui) return;
                restoreOffered = true;
                app.OfferRestore();
            }), TaskScheduler.Default);
        }

        /// Not needed for the first frames: the agent API, the soak sampler, then the torrent engine and its warm-up
        /// once the intro has had time to hand over. Once per process.
        private static void StartBackgroundServices()
        {
            if (backgroundServicesStarted) return;
            backgroundServicesStarted = true;
            Task.Run(() => { Trace("create: api"); StartApi(); });
            StartSoakSampler();
            Task.Delay(WarmDelay, lifetime.Token).ContinueWith(t =>
            {
                if (t.IsCanceled) return;
                MainLooper.Handler.Post(() => { if (!stopped) AcquireMulticast(); });   // not for an app already hidden
                try { openerSource.Value.Warm(); } catch (Exception error) { Trace("warm: " + error.Message); }
            }, TaskScheduler.Default);
        }

        private static void StartApi()
        {
            string keysJson;
            using (var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream(KeysResource))
            {
                if (resource == null)
                {
                    Trace("agent API disabled: the package has no API keys (build with -p:ApiKeysPath=..., see scripts/android-dev.sh)");
                    return;
                }
                using (var reader = new StreamReader(resource))
                    keysJson = reader.ReadToEnd();
            }
            try
            {
                var keys = ApiKey.ParseKeyFile(keysJson);
                var server = new ApiHttpServer(app.Router, new ApiAuthenticator(keys), new[] { ApiPrefix });
                server.Log += line => AppLog.Write("api: " + line);
                server.Start();
                api = server;
                Trace("agent API on " + ApiPrefix + " (" + keys.Count + " keys)");
                if (keys.Any(k => k.Lan))
                    StartLan(keys);
            }
            catch (Exception error)
            {
                api = null;
                Trace("agent API unavailable: " + error);
            }
        }

        /// The phone's listener (docs/phone-api.md): the same router on every interface, lan keys only, plus the unsigned
        /// GET /hello. Its own try: a port it cannot bind never takes the loopback API down. Android hides the MAC from
        /// apps (null in /hello); the name is the device name from Settings.
        private static void StartLan(IReadOnlyList<ApiKey> keys)
        {
            try
            {
                var hello = LanHello.Create(LanHello.Android, PackageVersion(), DeviceName(), LanHello.ReadMac());
                var server = ApiHttpServer.ForLan(app.Router, keys, () => hello);
                server.Log += line => AppLog.Write("lan: " + line);
                server.Start();
                lan = server;
                Trace("phone API on " + ApiHttpServer.LanPrefix + " (" + keys.Count(k => k.Lan) + " lan keys)");
            }
            catch (Exception error)
            {
                lan = null;
                Trace("phone API unavailable: " + error.Message);
            }
        }

        private static string PackageVersion()
        {
            try
            {
#pragma warning disable CA1422, CS0618   // GetPackageInfo(string, int): the flags overload replaces it only on API 33+
                return appContext.PackageManager?.GetPackageInfo(appContext.PackageName, 0)?.VersionName;
#pragma warning restore CA1422, CS0618
            }
            catch (Exception) { return null; }
        }

        /// The name the viewer gave the TV (Settings > Device > About), when the system keeps one.
        private static string DeviceName()
        {
            try { return Android.Provider.Settings.Global.GetString(appContext.ContentResolver, "device_name"); }
            catch (Exception) { return null; }
        }

        // ---------------- multicast (UPnP / NAT-PMP discovery on Wi-Fi) ----------------

        /// Wi-Fi drops multicast in power save unless an app holds this lock; the engine's UPnP router search (SSDP)
        /// needs it. Held while the app is in front, released by the background trim. Not needed on Ethernet.
        private static void AcquireMulticast()
        {
            try
            {
                if (multicast == null)
                {
                    var wifi = appContext.GetSystemService(Context.WifiService) as WifiManager;
                    if (wifi == null) return;
                    multicast = wifi.CreateMulticastLock("ru7100-upnp");
                    multicast.SetReferenceCounted(false);
                }
                if (!multicast.IsHeld) multicast.Acquire();
            }
            catch (Exception error) { Trace("multicast lock: " + error.Message); }
        }

        private static void ReleaseMulticast()
        {
            try { if (multicast?.IsHeld == true) multicast.Release(); }
            catch (Exception error) { Trace("multicast lock: " + error.Message); }
        }

        // ---------------- lifecycle (main thread) ----------------

        /// Activity.OnPause. Also fires for a transient overlay that leaves the video visible (Assistant, a system
        /// panel), so playback is left alone here (Media3's audio focus covers a speaking Assistant); the session pauses
        /// on onStop, when the window is really hidden, as the TV's OnPause does. Only the trailer goes now, and none
        /// may start until onResume: the UI host keeps ticking, so a card or billboard dwell can still ask for one.
        public static void OnBackground(MainActivity owner)
        {
            if (owner != activity) return;
            paused = true;
            try { if (trailers != null) trailers.Suspended = true; } catch (Exception) { }   // hides the current preview
        }

        /// Activity.OnResume: previews may start again (the session reconciles on onStart).
        public static void OnForeground(MainActivity owner)
        {
            if (owner != activity) return;
            paused = false;
            try { if (trailers != null) trailers.Suspended = false; } catch (Exception) { }
        }

        /// Activity.OnStop: no longer visible. Like the TV's OnPause: hide the trailer, pause and save the session, so
        /// nothing plays unseen. Android may end the process from here without another callback, so the TV's terminate
        /// work (save the session so it stays restorable, flush history, settings and feedback) runs now, off the main
        /// thread; after TrimDelay hidden, idle resources go back to the system.
        public static void OnStopped(MainActivity owner)
        {
            // A late onStop of an Activity already replaced by a new one must not arm the trim behind the visible app.
            if (owner != activity) return;
            stopped = true;
            try { ui?.SetHidden(true); } catch (Exception error) { Trace("ui hidden: " + error.Message); }
            if (app == null) return;
            var host = app;
            Task pause = null;
            if (!backgrounded)
            {
                backgrounded = true;
                player.InBackground = true;
                RunEvent("background rss=" + ProcessInfo.ReadRssMb() + "MB");
                try { trailers?.Hide(); } catch (Exception) { }
                // Started here so SetBackground(true) applies at once; the flush below waits for its save.
                pause = host.PauseForBackgroundAsync(CancellationToken.None);
            }
            trimmed = false;
            trimTask = trimTask ?? new LoopRunnable(() => { if (stopped) Trim("background"); });
            MainLooper.Handler.RemoveCallbacks(trimTask);
            MainLooper.Handler.PostDelayed(trimTask, (long)TrimDelay.TotalMilliseconds);
            Task.Run(async () =>
            {
                if (pause != null)
                {
                    try { await pause.ConfigureAwait(false); }
                    catch (Exception error) { Trace("background pause: " + error.Message); }
                }
                try { await host.ShutdownAsync(CancellationToken.None).ConfigureAwait(false); }
                catch (Exception error) { Trace("shutdown flush: " + error.Message); }
                FlushPlaybackTrace();
            });
        }

        /// Activity.OnStart: visible again (the TV's OnResume). The session reopens its source if the decoder was taken
        /// meanwhile.
        public static void OnStarted(MainActivity owner)
        {
            if (owner != activity) return;
            stopped = false;
            try { ui?.SetHidden(false); } catch (Exception error) { Trace("ui shown: " + error.Message); }
            if (trimTask != null) MainLooper.Handler.RemoveCallbacks(trimTask);
            if (backgroundServicesStarted && opener != null) AcquireMulticast();
            if (app == null || !backgrounded) return;
            backgrounded = false;
            player.InBackground = false;
            RunEvent("foreground");
            Trace("resume" + (trimmed ? " (after trim)" : "") + ": rss " + ProcessInfo.ReadRssMb() + " MB");
            try { ui?.Invalidate(); } catch (Exception error) { Trace("ui invalidate: " + error.Message); }
            _ = app.ResumeFromBackgroundAsync(CancellationToken.None);
        }

        /// ComponentCallbacks2.OnTrimMemory. UI_HIDDEN needs nothing extra (OnStop's timer covers it); BACKGROUND trims
        /// at once; the low-memory levels also go to the run log as "low memory".
        public static void OnTrimMemory(TrimMemory level)
        {
            string name;
            switch (level)
            {
                case TrimMemory.RunningLow: name = "running low"; break;
                case TrimMemory.RunningCritical: name = "running critical"; break;
                case TrimMemory.Background:
                    // Routine on recent Android once the app is in the background: trim, but it is not a memory warning.
                    RunEvent("background trim (system)");
                    Trim("background");
                    return;
                case TrimMemory.Moderate: name = "moderate"; break;
                case TrimMemory.Complete: name = "complete"; break;
                default: return;
            }
            Trace("low memory: " + name);
            RunEvent("low memory: " + name);
            Trim("low memory");
        }

        public static void OnLowMemory()
        {
            Trace("low memory: system");
            RunEvent("low memory: system");
            Trim("low memory");
        }

        /// Main thread. Remote and keyboard keys for the UI host; false when the system should handle the key.
        public static bool DispatchKey(Android.Views.KeyEvent e)
        {
            var host = ui;
            if (host == null) return false;
            try { return host.DispatchKey(e); }
            catch (Exception error)
            {
                Trace("key: " + error.GetType().Name + " " + error.Message);
                return false;
            }
        }

        /// Back on Home (the shell asked to exit): the task moves back with the Activity kept, so the next launch
        /// resumes it; if the system destroys it meanwhile, a new Activity reuses this composition (no services rebuilt,
        /// the torrent engine still warm).
        public static void ExitedWithBack() => RunEvent("back: to background");

        /// Main thread. Releases what is idle first (trailer, a finished player's decoder, prefetches, idle torrent
        /// caches); hidden in the background the player itself goes too (the session reopens it on return). During
        /// playback that is all: a forced compacting collection would stop every managed thread, media delivery
        /// included. With nothing playing, the full compaction runs off the main thread.
        private static void Trim(string why)
        {
            try
            {
                var before = ProcessInfo.ReadRssMb();
                try { trailers?.Hide(); } catch (Exception) { }
                if (backgrounded || stopped)
                {
                    player?.ReleaseForBackground();
                    // After Back the UI host stays alive in the background: give its picture cache back too.
                    try { ui?.ReleaseImageCache(); } catch (Exception error) { Trace("trim images: " + error.Message); }
                }
                else player?.ReleaseIfIdle();
                opener?.ReleasePrefetches();
                var reclaimed = opener?.ReclaimIdleMemory(why) ?? 0;
                if (why == "background") ReleaseMulticast();
                trimmed = true;
                var playing = player?.IsBusy == true || app?.Session?.IsBusy == true;
                Ru7100.Core.Playback.PlaybackTimeline.Shared.Add("memory", "trim (" + why + ") rss=" + before + " MB playing=" + playing + " reclaimed=" + reclaimed / (1024 * 1024) + " MB");
                if (playing)
                {
                    GC.Collect(2, GCCollectionMode.Optimized, false);
                    Trace("trim (" + why + ") during playback: idle resources released, no forced compaction; rss " + before + " MB");
                    return;
                }
                Task.Run(() =>
                {
                    try
                    {
                        // The Mono runtime on Android does not support LOH compaction modes: ask, never require.
                        try { System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce; }
                        catch (PlatformNotSupportedException) { }
                        GC.Collect(2, GCCollectionMode.Forced, true, true);
                        GC.WaitForPendingFinalizers();
                        Trace("trim (" + why + "): rss " + before + " -> " + ProcessInfo.ReadRssMb() + " MB");
                    }
                    catch (Exception error) { Trace("trim: " + error.Message); }
                });
            }
            catch (Exception error) { Trace("trim: " + error.Message); }
        }

        // ---------------- run log, playback trace, crashes ----------------
        // One line per lifecycle event, appended as it happens (start, background, foreground, Back, low memory, crash).
        // Android ends a cached or memory-starved process with no callback, so a run whose last line is "background" was
        // ended without notice. The previous run's file is kept for diagnostics (previousExit).

        private const string RunLogFile = "run-log.txt";
        private const string PreviousRunLogFile = "run-log-previous.txt";
        private const string PlaybackTraceFile = "playback-trace.log";
        private static string runLogPath;

        private static void StartRunLog()
        {
            try
            {
                runLogPath = Path.Combine(data, RunLogFile);
                var previousPath = Path.Combine(data, PreviousRunLogFile);
                if (File.Exists(runLogPath))
                {
                    if (File.Exists(previousPath)) File.Delete(previousPath);
                    File.Move(runLogPath, previousPath);
                }
                var lines = File.Exists(previousPath) ? File.ReadAllLines(previousPath) : Array.Empty<string>();
                ProcessInfo.PreviousExit = ExitHistory.Summarize(lines);
                ProcessInfo.PreviousExitReason = ProcessInfo.ReadSystemExitReason(appContext);
                Trace("previous run: " + ProcessInfo.PreviousExit.Kind + " - " + ProcessInfo.PreviousExit.Text +
                    (ProcessInfo.PreviousExitReason != null ? " (system: " + ProcessInfo.PreviousExitReason + ")" : ""));
            }
            catch (Exception error) { Trace("run log: " + error.Message); }
            try
            {
                // The timeline on disk (dev.timeline {"saved": true}): samples, health, recovery, seeks, opens, HTTP
                // ranges, buffering, memory and lifecycle, bounded to two 2 MB files across runs.
                Ru7100.Core.Playback.PlaybackTimeline.Shared.File = new Ru7100.Core.Playback.TimelineFile(Path.Combine(data, PlaybackTraceFile),
                    Ru7100.Core.Playback.TimelineFile.DefaultMaxBytes, TimeSpan.FromSeconds(3));
            }
            catch (Exception error) { Trace("playback trace: " + error.Message); }
            RunEvent("start pid=" + SafePid());
        }

        private static void FlushPlaybackTrace()
        {
            try { Ru7100.Core.Playback.PlaybackTimeline.Shared.File?.Flush(); }
            catch (Exception) { }
        }

        internal static void RunEvent(string what)
        {
            Ru7100.Core.Playback.PlaybackTimeline.Shared.Add("run", what);
            FlushPlaybackTrace();
            var path = runLogPath;
            if (path == null) return;
            try { File.AppendAllText(path, DateTime.UtcNow.ToString("O") + " " + what + "\n"); }
            catch (Exception) { }
        }

        private static readonly object crashGate = new object();
        private static readonly List<Exception> recentCrashes = new List<Exception>();
        private static string lastFatalKey;
        private static long lastCrashAt = long.MinValue;

        /// True when `error` (or an exception it wraps, such as the managed exception inside a JavaProxyThrowable) was
        /// already written, or, between fatal kinds only, when the same exception type and message were written in the
        /// last two seconds (a Java copy of a managed crash is a different object). A non-fatal record never hides a
        /// fatal one by that rule.
        private static bool IsRepeatCrash(object error, bool fatal)
        {
            if (!(error is Exception exception))
                return false;
            var chain = new List<Exception>();
            for (var e = exception; e != null && chain.Count < 8; e = e.InnerException)
                chain.Add(e);
            var root = chain[chain.Count - 1];
            var key = root.GetType().Name + ": " + root.Message;
            var now = System.Environment.TickCount64;
            lock (crashGate)
            {
                var seen = chain.Any(e => recentCrashes.Any(r => ReferenceEquals(r, e)))
                    || (fatal && key == lastFatalKey && now - lastCrashAt < 2000);
                recentCrashes.AddRange(chain);
                if (recentCrashes.Count > 32) recentCrashes.RemoveRange(0, recentCrashes.Count - 32);
                if (fatal)
                {
                    lastFatalKey = key;
                    lastCrashAt = now;
                }
                return seen;
            }
        }

        /// Writes unhandled exceptions from any thread (managed threads, Java callbacks into managed code, Java threads)
        /// to last-crash.txt with the timeline's tail; dev.diagnostics shows it after the next launch.
        private static void WatchForCrashes()
        {
            AppDomain.CurrentDomain.UnhandledException += (s, e) => WriteCrash("unhandled (terminating=" + e.IsTerminating + " pid=" + SafePid() + ")", e.ExceptionObject);
            TaskScheduler.UnobservedTaskException += (s, e) =>
            {
                e.SetObserved();
                if (CrashFilter.IsExpected(e.Exception))
                {
                    // Expected teardown (an aborted socket call, a cancellation): counted, kept out of the crash file.
                    ProcessInfo.CountExpectedUnobserved();
                    return;
                }
                WriteCrash("unobserved task", e.Exception);
            };
            // Exceptions thrown by managed code called from Java (player listeners, view callbacks, Choreographer).
            Android.Runtime.AndroidEnvironment.UnhandledExceptionRaiser += (s, e) => WriteCrash("unhandled (android pid=" + SafePid() + ")", e.Exception);
            try
            {
                var previous = Java.Lang.Thread.DefaultUncaughtExceptionHandler;
                Java.Lang.Thread.DefaultUncaughtExceptionHandler = new JavaCrashHandler(previous);
            }
            catch (Exception error) { Trace("crash handler: " + error.Message); }
        }

        internal static void WriteCrash(string kind, object error)
        {
            // The same crash can arrive through more than one hook (AppDomain, AndroidEnvironment, the Java thread
            // handler), wrapped differently each time: write it once.
            if (IsRepeatCrash(error, kind.StartsWith("unhandled", StringComparison.Ordinal)))
                return;
            try
            {
                var text = DateTime.UtcNow.ToString("O") + " " + kind + ": " + error + "\n";
                if (kind.StartsWith("unhandled", StringComparison.Ordinal))
                {
                    RunEvent("crash " + kind);
                    text += "timeline:\n  " + string.Join("\n  ", Ru7100.Core.Playback.PlaybackTimeline.Shared.Lines(60)) + "\n";
                }
                var path = Path.Combine(data, ProcessInfo.CrashFile);
                var old = File.Exists(path) ? File.ReadAllText(path) : "";
                if (old.Length > 16000) old = old.Substring(old.Length - 16000);
                File.WriteAllText(path, old + text);
            }
            catch (Exception) { }
            Trace("FATAL " + kind + ": " + error);
            if (kind.StartsWith("unhandled", StringComparison.Ordinal))
                AppLog.Drain(300);
        }

        private sealed class JavaCrashHandler : Java.Lang.Object, Java.Lang.Thread.IUncaughtExceptionHandler
        {
            private readonly Java.Lang.Thread.IUncaughtExceptionHandler previous;
            public JavaCrashHandler(Java.Lang.Thread.IUncaughtExceptionHandler previous) => this.previous = previous;

            public void UncaughtException(Java.Lang.Thread t, Java.Lang.Throwable e)
            {
                try { WriteCrash("unhandled (java thread " + t?.Name + " pid=" + SafePid() + ")", e); } catch (Exception) { }
                previous?.UncaughtException(t, e);
            }
        }

        // ---------------- soak-test sampler (dev.timeline kind "process") ----------------

        private static long heartbeatMs = -1;
        private static readonly System.Diagnostics.Stopwatch uptime = System.Diagnostics.Stopwatch.StartNew();
        private static Timer soakTimer;
        private static long soakMaxGap;
        private static LoopRunnable heartbeat;

        /// Every 10 s while a session is active (every 60 s otherwise): RSS, GC collections, pool threads, stream cache
        /// RAM, media server counters and the longest gap between 250 ms main-thread heartbeats. The field names are
        /// the TV's (eflGapMax, eflSinceBeat) so the same tooling reads both; here they measure the Android main looper.
        private static void StartSoakSampler()
        {
            heartbeat = new LoopRunnable(() =>
            {
                var now = uptime.ElapsedMilliseconds;
                var last = Interlocked.Exchange(ref heartbeatMs, now);
                if (last >= 0 && now - last > Interlocked.Read(ref soakMaxGap))
                    Interlocked.Exchange(ref soakMaxGap, now - last);
                if (!lifetime.IsCancellationRequested)
                    MainLooper.Handler.PostDelayed(heartbeat, 250);
            });
            MainLooper.Handler.PostDelayed(heartbeat, 250);
            var quietTicks = 0;
            soakTimer = new Timer(_ =>
            {
                try
                {
                    var busy = app?.Session?.IsBusy == true;
                    if (!busy && ++quietTicks % 6 != 0)
                        return;
                    var gap = Interlocked.Exchange(ref soakMaxGap, 0);
                    var sinceBeat = uptime.ElapsedMilliseconds - Interlocked.Read(ref heartbeatMs);
                    ThreadPool.GetAvailableThreads(out var workers, out var io);
                    ThreadPool.GetMaxThreads(out var maxWorkers, out var maxIo);
                    var media = MediaEndpoint.StatsOf(TorrentMediaServer.Port);
                    var cacheMb = opener == null ? 0 : opener.CacheAllocatedBytes / (1024 * 1024);
                    Ru7100.Core.Playback.PlaybackTimeline.Shared.Add("process",
                        $"rss={ProcessInfo.ReadRssMb()}MB gc={GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)} heap={GC.GetTotalMemory(false) / (1024 * 1024)}MB " +
                        $"cache={cacheMb}MB pool={maxWorkers - workers}/{maxIo - io} eflGapMax={gap}ms eflSinceBeat={sinceBeat}ms " +
                        (media == null ? "media=off" : $"media open={media.Open} req={media.Requests} faults={media.Faults} timeouts={media.Timeouts} acceptErrors={media.AcceptErrors}") +
                        $" unobservedExpected={ProcessInfo.ExpectedUnobserved}");
                }
                catch (Exception error) { Trace("soak sampler: " + error.Message); }
            }, null, 10000, 10000);
        }

        /// The dev.key / dev.frame commands, registered once, follow whichever UI host the current Activity has.
        private sealed class UiDevToolsProxy : IUiDevTools
        {
            public volatile IUiDevTools Target;

            public Task<object> KeyAsync(RemoteKey key, int repeat, int gapMs, int settleMs, CancellationToken token) =>
                (Target ?? throw new ApiException("unavailable", "The UI is not on screen", 503)).KeyAsync(key, repeat, gapMs, settleMs, token);

            public Task<object> FrameAsync(bool nodes, bool overflow, bool reset, CancellationToken token) =>
                (Target ?? throw new ApiException("unavailable", "The UI is not on screen", 503)).FrameAsync(nodes, overflow, reset, token);
        }
    }
}
