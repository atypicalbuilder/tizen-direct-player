using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.OS;
using Android.Views;
using Org.Dudi.Direct.UI;
using Ru7100.Core.Ui;

namespace Ru7100.Droid.Ui
{
    /// Runs the shared UI (TvShell, UiLayout) on Android: builds the target frame once per change and hands it to the
    /// Java motion stage, which animates on the UI thread's Choreographer with no managed code per frame.
    ///
    /// Loop: Shell.Tick every 100 ms on the main looper (the intro timeline, card pops and trailer dwell depend on that
    /// cadence); a rebuild only when Shell.Version changed (every key, every tick that changed something, and any other
    /// change, such as data arriving, within 33 ms as on the TV's 30 Hz loop); one packed ApplyTarget call, then
    /// BindContent for the nodes whose content changed. Navigating = the stage is animating or a
    /// key came within 250 ms; that picks the picture hand-over budget and defers the big prefetches.
    public sealed class AndroidUiHost : IDisposable, Ru7100.Core.App.IUiDevTools
    {
        private const int ShellTickEveryMs = 100;
        private const int RestBeforeBigFetchMs = 250;
        /// A change outside a key or tick (rows loading, search results, trailer reports) is drawn within this long,
        /// and changes closer together than this share one rebuild (the TV's loop runs at 30 Hz).
        private const int ChangeRepaintGapMs = 33;
        /// Shortest gap between auto-repeats passed to the shell: about the Samsung remote's repeat interval (assumed
        /// ~100 ms, not measured), against Android's ~50 ms.
        private const int RepeatPaceMs = 100;

        private readonly Activity activity;
        private readonly Action exitApp;
        private readonly MotionStage stage;
        private readonly StageBridge bridge;
        private readonly AndroidImages images;
        private readonly PosterCache posters;
        private readonly AndroidTrailerPlayer trailers;
        private readonly Handler main = new Handler(Looper.MainLooper);
        private readonly System.Diagnostics.Stopwatch work = System.Diagnostics.Stopwatch.StartNew();
        private readonly List<int> bound = new List<int>();
        private readonly double[] frameSamples = new double[1024];
        private readonly Action tick, restCheck, changedRepaint;
        private readonly EventHandler shellChanged;
        private int changedRepaintPosted;
        private long lastRebuildAt;
        private bool playerShown;
        private int builtVersion = -1;
        private UiFrame target;
        private bool animating;
        private long lastKeyAt = long.MinValue / 2;
        private RemoteKey pacedKey = RemoteKey.None;
        private long pacedAt;
        private bool restedFetchDone;
        private long nextTickAt;
        private bool started, disposed, hidden;
        private bool firstFrameTraced, firstRenderTraced, firstFramePainted, introFrameRendered, preFlightCollected;
        private int lastBuiltNodes;
        private double lastHeavyMs = -1;
        private string beatNote;
        private string trailerKey;
        private int trailerKeyId = -1;   // pinned against id reuse while the trailer plays (OnTrailerGone compares it)
        private readonly List<int> freedIds = new List<int>();
        private int keyIdsFreed;
        private int trailerX, trailerY, trailerW, trailerH;
        private readonly HashSet<string> prefetched = new HashSet<string>(StringComparer.Ordinal);

        public AndroidUiHost(Activity activity, UiServices services, string posterCacheDirectory, Action exitApp, AndroidTrailerPlayer trailers = null)
        {
            this.activity = activity ?? throw new ArgumentNullException(nameof(activity));
            if (services == null) throw new ArgumentNullException(nameof(services));
            this.exitApp = exitApp;
            this.trailers = trailers;
            tick = Tick;
            restCheck = RestCheck;
            changedRepaint = ChangedRepaint;
            shellChanged = OnShellChanged;
            Shell = new TvShell(services);
            Shell.Changed += shellChanged;
            // Without a real trailer player the trailer view would only slide the rows away over still art.
            TrailersSupported = trailers != null;
            services.TrailerPlayback = TrailersSupported;
            services.HomeTrailers = trailers?.TrailerLookup;
            AndroidUiDiagnostics.Trace = line => Trace?.Invoke(line);
            AndroidDispatcher.Log = line => Trace?.Invoke(line);
            posters = new PosterCache(posterCacheDirectory, webp: true, migrateInBackground: true) { OnError = AndroidUiDiagnostics.DownloadFailed };
            stage = new MotionStage(activity);
            stage.SetListener(new StageListener(this));
            foreach (var name in UiGlyphs.Names)
                stage.RegisterGlyph(name, UiGlyphs.Svg(name));
            bridge = new StageBridge(stage);
            images = new AndroidImages(activity, posters, stage, main)
            {
                Navigating = () => Navigating,
                TargetOf = bridge.TargetOf,
                Heavy = ms => lastHeavyMs = NowMs,
            };
            if (trailers != null)
            {
                trailers.AttachStage(stage);
                if (trailers.Started == null)
                    trailers.Started = id => services.ReportTrailerStarted(id);
                if (trailers.Ended == null)
                    trailers.Ended = id => services.ReportTrailerEnded(id);
            }
            services.LaunchTrace = line => Trace?.Invoke(line);
            services.FetchOffUiThread = true;
            // The intro starts (with its sound) once the first UI frame has actually been drawn; the logo parts are
            // vector paths registered above, so nothing has to be generated first. Its glow shadow is built off the UI
            // thread at start-up; waiting for it keeps the glow from popping in after the intro has begun.
            services.LaunchIntroReady = () => introFrameRendered && stage.ShadowsReady();
            // The logo flies into Home once Home's pictures are in, Home has been built under the cover (more than the
            // intro's ~10 nodes) and the main thread has been quiet for 300 ms; one collection runs just before.
            services.LaunchHandoffReady = () =>
            {
                if (images.PendingImages != 0 || lastBuiltNodes <= 30 || MsSinceHeavy < 300)
                    return false;
                if (!preFlightCollected)
                {
                    preFlightCollected = true;
                    GC.Collect(1, GCCollectionMode.Forced, true);
                    lastHeavyMs = NowMs;
                    return false;
                }
                return true;
            };
            AndroidDispatcher.Hold = () => Shell.Current is HomeViewModel h && h.Intro != null && h.Intro.Started && !h.Intro.ShowHome(h.LayoutNowMs);
            AndroidDispatcher.Work = ms => { if (ms >= 15) lastHeavyMs = NowMs; };
        }

        /// The stage view (1920x1080 scaled to the surface). Transparent wherever the frame has no background, so a
        /// video SurfaceView placed below it shows through.
        public View View => stage;
        public TvShell Shell { get; }
        public ITrailerPlayer Trailers => trailers;
        public bool TrailersSupported { get; }
        public object PosterStats => posters.Stats;
        public UiPerfStats Perf { get; } = new UiPerfStats();
        /// Called with launch-trace lines such as "intro: done" (the host's launch profile listens for them).
        public Action<string> Trace { get; set; }

        private static long NowMs => Android.OS.SystemClock.UptimeMillis();
        private double MsSinceHeavy => lastHeavyMs < 0 ? double.MaxValue : NowMs - lastHeavyMs;
        private bool Navigating => animating || NowMs - lastKeyAt < RestBeforeBigFetchMs;

        /// Nothing moving, nothing to rebuild, no data loading and no picture still on its way to the stage.
        private bool Settled => !animating && Shell.Version == builtVersion && (Shell.Current?.PendingLoads ?? 0) == 0 && images.PendingImages == 0;

        public void Start(Screen root)
        {
            Trace?.Invoke("ui: poster cache at " + posters.Stats);
            Shell.Start(root);
            Repaint();
            if (started)
                return;
            started = true;
            nextTickAt = NowMs + ShellTickEveryMs;
            main.PostAtTime(tick, nextTickAt);
        }

        private void Tick()
        {
            if (disposed)
                return;
            var now = NowMs;
            try
            {
                DrainStage();
                var rebuilt = Shell.Version != builtVersion;
                var loaded = images.TakeHandedOver();
                var note = loaded != null ? "images: " + loaded : rebuilt ? "layout rebuild" : null;
                // Heartbeat on the 100 ms shell tick: missed = a tick over 150 ms late, stall = over 250 ms.
                Perf.Heartbeat(now, ShellTickEveryMs, beatNote == null ? note : note == null ? beatNote : beatNote + " | " + note);
                beatNote = note;
                if (!restedFetchDone && now - lastKeyAt >= RestBeforeBigFetchMs)
                {
                    restedFetchDone = true;
                    Prefetch();
                }
                var t0 = work.Elapsed.TotalMilliseconds;
                Shell.Tick();
                if (work.Elapsed.TotalMilliseconds - t0 >= 15)
                    lastHeavyMs = NowMs;
                AndroidDispatcher.DrainHeld();
                Repaint();
            }
            catch (Exception error)
            {
                Trace?.Invoke("ui: tick failed: " + error);
            }
            finally
            {
                // Fixed rate: the next tick is due 100 ms after the last one was due, not after this one ended.
                nextTickAt += ShellTickEveryMs;
                if (nextTickAt <= now)
                    nextTickAt = now + ShellTickEveryMs;
                // Hidden (onStop) the loop rests, as a suspended TV app does, except while the launch intro still holds
                // posted work (DrainHeld above releases it); SetHidden(false) starts it again.
                if (!disposed && (!hidden || IntroHolding))
                    main.PostAtTime(tick, nextTickAt);
            }
        }

        private static bool IntroHolding
        {
            get
            {
                try { return AndroidDispatcher.Hold?.Invoke() == true; }
                catch (Exception) { return false; }
            }
        }

        /// Activity.OnStop / OnStart: the Activity now stays alive in the background after Back, so the 100 ms shell
        /// tick stops while the window is hidden and restarts when it shows again.
        public void SetHidden(bool value)
        {
            if (disposed || hidden == value)
                return;
            hidden = value;
            if (value || !started)
                return;
            main.RemoveCallbacks(tick);
            Perf.RestartHeartbeat();   // the rest is not a stall
            nextTickAt = NowMs + ShellTickEveryMs;
            main.PostAtTime(tick, nextTickAt);
        }

        /// Frame timings and draw counts the stage collected since the last tick (one call, no per-frame managed code).
        private void DrainStage()
        {
            var n = stage.DrainFrames(frameSamples);
            for (var i = 0; i < n; i++)
            {
                var interval = frameSamples[i * 2 + 1];
                Perf.Record(new UiFrameSample { AtMs = (long)frameSamples[i * 2], IntervalMs = interval, Nodes = lastBuiltNodes });
                if (interval > 50)
                    lastHeavyMs = frameSamples[i * 2];
            }
            var draws = stage.TakeDrawCount();
            for (var i = 0; i < draws; i++)
                Perf.Rendered();
            if (draws > 0 && !firstRenderTraced)
            {
                firstRenderTraced = true;
                Trace?.Invoke("ui: first render");
            }
        }

        /// Remote and keyboard keys. Returns true when consumed (DOWN and UP of every mapped key), false for keys the
        /// system should handle (volume, mute, home, power).
        public bool DispatchKey(KeyEvent e)
        {
            if (e == null)
                return false;
            var key = AndroidKeys.Map(e.KeyCode);
            if (key == RemoteKey.None)
                return false;
            if (e.Action != KeyEventActions.Down)
                return true;   // UP (and MULTIPLE) consumed: no default Back handling, no view clicks
            // Android's first auto-repeat comes after ~400-500 ms, at or past TvShell's 400 ms repeat window, so its
            // timing alone could make it a fresh press. Auto-repeats are passed as repeats (KeyEvent.RepeatCount), and
            // repeated Back presses are dropped: a held Back never confirms the exit.
            var repeat = e.RepeatCount > 0;
            if (repeat && key == RemoteKey.Back)
                return true;
            // Android then repeats every ~50 ms; the shell's escalations (seek steps, subtitle timing steps) and held
            // navigation are tuned to the TV remote's slower cadence, so repeats are passed on at most every
            // RepeatPaceMs.
            if (repeat && key == pacedKey && e.EventTime - pacedAt < RepeatPaceMs)
                return true;
            pacedKey = key;
            pacedAt = e.EventTime;
            OnKey(key, repeat);
            return true;
        }

        private void OnKey(RemoteKey key, bool repeat)
        {
            lastKeyAt = NowMs;
            ScheduleRestCheck();
            var handled = Shell.HandleKey(key, repeat);
            if (!handled && key == RemoteKey.Back)
                exitApp?.Invoke();
            Repaint();
        }

        /// Shell.Changed (any thread): one repaint posted to the main thread, at most every 33 ms. Keys and ticks
        /// repaint themselves; the posted one then finds the version built and does nothing.
        private void OnShellChanged(object sender, EventArgs e)
        {
            if (disposed || Interlocked.Exchange(ref changedRepaintPosted, 1) != 0)
                return;
            var wait = Interlocked.Read(ref lastRebuildAt) + ChangeRepaintGapMs - NowMs;
            if (wait > 0)
                main.PostDelayed(changedRepaint, wait);
            else
                main.Post(changedRepaint);
        }

        private void ChangedRepaint()
        {
            Volatile.Write(ref changedRepaintPosted, 0);
            if (!disposed)
                Repaint();
        }

        private void ScheduleRestCheck()
        {
            main.RemoveCallbacks(restCheck);
            main.PostDelayed(restCheck, RestBeforeBigFetchMs + 1);
        }

        private void RestCheck()
        {
            if (disposed || restedFetchDone || NowMs - lastKeyAt < RestBeforeBigFetchMs)
                return;
            restedFetchDone = true;
            Prefetch();
        }

        public void Repaint()
        {
            if (!firstFrameTraced)
            {
                firstFrameTraced = true;
                Trace?.Invoke("ui: first frame");
            }
            if (disposed || Shell.Version == builtVersion)
                return;
            try
            {
                var startedMs = work.Elapsed.TotalMilliseconds;
                var sample = new UiFrameSample { AtMs = NowMs };
                Interlocked.Exchange(ref lastRebuildAt, sample.AtMs);
                builtVersion = Shell.Version;
                var reduced = Shell.Services.Player?.Settings?.ReducedMotion ?? false;
                target = UiLayout.Build(Shell);
                var built = work.Elapsed.TotalMilliseconds;
                sample.BuildMs = built - startedMs;
                Apply(target, reduced);
                sample.PaintMs = work.Elapsed.TotalMilliseconds - built;
                var c = stage.TakeCounters();
                sample.Nodes = bridge.Nodes.Count;
                sample.Created = c[0];
                sample.Removed = c[1];
                sample.Updated = c[2];
                sample.TextSet = c[3];
                sample.Restacked = c[4];
                sample.Moved = c[5];
                Perf.Record(sample);
                lastBuiltNodes = sample.Nodes;
                if (sample.BuildMs + sample.PaintMs >= 15 || sample.Created > 8)
                    lastHeavyMs = NowMs;
                // After the bind: visible art is requested first, prefetch holds at most half the download slots.
                Prefetch();
                if (Shell.Current != null && !firstFramePainted)
                {
                    firstFramePainted = true;
                    stage.ArmFirstDraw();
                }
            }
            catch (Exception error)
            {
                Trace?.Invoke("ui: paint failed: " + error);
            }
        }

        private void Apply(UiFrame frame, bool reduced)
        {
            // Main playback takes the screen: the trailer lets go of its decoder and sound at once, with no fade, as
            // TizenPlayerBackend does through TrailerGate (the host's player also calls AndroidTrailerGate). Without
            // this the trailer would play on through the node's exit and the trailer's own fade.
            var player = Shell.Current is PlayerViewModel;
            if (player && !playerShown && trailers != null)
            {
                trailerKey = null;
                trailerKeyId = -1;
                trailers.StopForMainPlayback();
            }
            playerShown = player;
            var need = bridge.Apply(frame, reduced, out var trailerIndex);
            bridge.Bind(need, bound);
            var scale = stage.StageScale;
            foreach (var i in bound)
            {
                if (bridge.KindAt(i) == StageBridge.KindImage)
                    images.Want(bridge.KeyAt(i), bridge.Nodes[i], scale);
            }
            if (frame.Background == null)
                images.ReleaseCache();   // the player: nothing to scroll back to for a while
            UpdateTrailer(trailerIndex >= 0 ? bridge.Nodes[trailerIndex] : null);
            if (bridge.SweepDue)
            {
                bridge.Sweep(trailerKeyId, freedIds);
                foreach (var id in freedIds)
                    images.Forget(id);
                keyIdsFreed += freedIds.Count;
            }
        }

        /// The first Trailer node drives the trailer player: Show when its key appears or changes, SetMuted while it
        /// stays (and the rect when it moves), Hide once its track has left the stage, which is after the node's exit
        /// fade (the stage reports it, so a key coming back during the fade keeps playing).
        private void UpdateTrailer(UiNode node)
        {
            if (trailers == null || node == null)
                return;
            if (node.Key != trailerKey)
            {
                trailerKey = node.Key;
                trailerKeyId = bridge.FindKeyId(node.Key);
                trailerX = node.X; trailerY = node.Y; trailerW = node.W; trailerH = node.H;
                trailers.Show(node.TitleId, node.VideoId, node.X, node.Y, node.W, node.H, node.Muted);
                return;
            }
            trailers.SetMuted(node.Muted);
            if (node.X != trailerX || node.Y != trailerY || node.W != trailerW || node.H != trailerH)
            {
                trailerX = node.X; trailerY = node.Y; trailerW = node.W; trailerH = node.H;
                trailers.UpdateRect(node.X, node.Y, node.W, node.H);
            }
        }

        private void OnTrailerGone(int keyId)
        {
            if (trailers == null || trailerKey == null || trailerKeyId != keyId)
                return;
            if (bridge.TargetOf(keyId) != null)
                return;   // back in the frame (a new track for the same key): keep playing
            trailerKey = null;
            trailerKeyId = -1;
            trailers.Hide();
        }

        /// After onResume or a surface re-creation: rebind and redraw everything.
        public void Invalidate()
        {
            stage.ResetContent();
            builtVersion = -1;
            Repaint();
        }

        // ---- prefetch (downloads only, never decodes) ----

        /// The art of the titles focus can reach with one key press: card art for the cards about to scroll in, and,
        /// once focus rests, the billboard file and logo of the titles one press away (as TvUiHost.Prefetch).
        private void Prefetch()
        {
            if (!(Shell.Current is HomeViewModel home))
                return;
            var rested = NowMs - lastKeyAt >= RestBeforeBigFetchMs;
            restedFetchDone = rested;
            var rows = home.Rows;
            var at = home.FocusedRowIndex;
            for (var r = Math.Max(0, at - 1); r <= at + 2 && r < rows.Count; r++)
            {
                var row = rows[r];
                if (row.IsMenu || row.Items.Count == 0)
                    continue;
                var column = home.FocusedColumn(row);
                for (var c = column - 1; c <= column + (r == at ? 5 : 4); c++)
                {
                    if (c < 0 || c >= row.Items.Count)
                        continue;
                    var tile = row.Items[c];
                    var near = r == at ? Math.Abs(c - column) <= 1 : c == column;
                    Fetch(UiLayout.HomeCardArt(row.Style, tile));
                    if (near && rested)
                    {
                        Fetch(UiFormat.BackgroundFor(tile.Id));
                        Fetch(tile.Logo);
                    }
                }
            }
        }

        private void Fetch(string url)
        {
            if (string.IsNullOrEmpty(url) || !url.StartsWith("http", StringComparison.Ordinal) || !prefetched.Add(url))
                return;
            if (prefetched.Count > 2000)
                prefetched.Clear();
            posters.GetAsync(url, CancellationToken.None, speculative: true).ContinueWith(done => { var ignored = done.Exception; }, TaskScheduler.Default);
        }

        // ---- diagnostics ----

        /// Light snapshot for the diagnostics command; full adds the stacking dump.
        public object Diagnostics(bool full)
        {
            var counts = OnMainOr(() => new[] { stage.NodeCount(), stage.ViewCount(), bridge.LiveIds, keyIdsFreed }, new[] { -1, -1, -1, -1 });
            var d = AndroidUiDiagnostics.Read();
            // The fields of TvUiDiagnostics.Snapshot at the same top level and with the same names (generated-asset
            // fields have no Android counterpart: glyphs are vector paths and shadows in-memory images, under stage);
            // the Android-only fields sit beside them.
            return new
            {
                imagesLoaded = d.Loaded,
                imageLoadFailures = d.LoadFailures,
                lastImageLoadError = d.LastLoadError,
                downloadFailures = d.DownloadFailures,
                lastDownloadError = d.LastDownloadError,
                recentImages = d.Recent,
                posterCache = posters.Stats,
                trailerView = TrailersSupported,
                trailer = trailers?.Diagnostics,
                devFlags = (object)null,
                stacking = full ? StackingDump() : null,
                bitmapCacheHits = d.CacheHits,
                bitmapCache = new { pictures = images.CachedBitmaps, megabytes = Math.Round(images.CachedBytes / 1048576.0, 1), pending = images.PendingImages, queued = images.QueuedImages },
                stage = new { nodes = counts[0], views = counts[1], glyphPaths = stage.GlyphCount(), shadowImages = stage.ShadowCount(), shadowsReady = stage.ShadowsReady(), scale = stage.StageScale, keyIds = counts[2], keyIdsFreed = counts[3] },
            };
        }

        private static int stackingBusy;

        /// Every node the stage holds in stacking order (geometry, alpha, visibility, what covers it). Hops to the main
        /// thread and waits up to 2 s; one at a time.
        public object StackingDump()
        {
            if (Interlocked.CompareExchange(ref stackingBusy, 1, 0) != 0)
                return new { error = "another stacking dump is running" };
            try
            {
                object result = null;
                Exception failure = null;
                Action read = () =>
                {
                    try { result = new { painter = Newtonsoft.Json.Linq.JToken.Parse(stage.Dump(400)), perf = Perf.Snapshot(NowMs) }; }
                    catch (Exception error) { failure = error; }
                };
                if (AndroidDispatcher.IsMainThread)
                    read();
                else
                {
                    using (var done = new ManualResetEventSlim())
                    {
                        main.Post(() => { read(); done.Set(); });
                        if (!done.Wait(2000))
                            return new { error = "main thread did not answer within 2 s" };
                    }
                }
                return failure != null ? new { error = failure.ToString() } : result;
            }
            finally
            {
                Interlocked.Exchange(ref stackingBusy, 0);
            }
        }

        private T OnMainOr<T>(Func<T> read, T fallback)
        {
            if (AndroidDispatcher.IsMainThread)
                return read();
            try
            {
                var task = OnMain(read);
                return task.Wait(2000) ? task.Result : fallback;
            }
            catch (Exception) { return fallback; }
        }

        // ---- dev tools (admin API: dev.key, dev.frame) ----

        private Task<T> OnMain<T>(Func<T> read)
        {
            var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            Action run = () =>
            {
                try { done.TrySetResult(read()); }
                catch (Exception error) { done.TrySetException(error); }
            };
            if (AndroidDispatcher.IsMainThread)
                run();
            else
                main.Post(run);
            return done.Task;
        }

        private object FrameReport(bool nodes, bool overflow, bool? settled) => new
        {
            screen = Shell.Current?.Kind.ToString(),
            version = Shell.Version,
            settled,
            animating,
            pendingLoads = Shell.Current?.PendingLoads ?? 0,
            objects = stage.NodeCount(),
            text = UiText.RenderText(Shell),
            perf = Perf.Snapshot(NowMs),
            overflow = overflow ? TextOverflow() : null,
            nodes = nodes && target != null
                ? target.Nodes.Select(n => new { n.Key, kind = n.Kind.ToString(), n.X, n.Y, n.W, n.H, n.Text, n.FontSize, n.Fill, n.Opacity, n.ImageUrl }).ToList()
                : null,
        };

        private List<object> TextOverflow()
        {
            var list = new List<object>();
            foreach (var line in (stage.TextOverflow() ?? "").Split('\n'))
            {
                var p = line.Split('\t');
                if (p.Length < 8)
                    continue;
                list.Add(new
                {
                    key = p[0], text = p[7], size = int.TryParse(p[5], out var size) ? size : 0, bold = p[6] == "true", box = p[4],
                    native = p[3], formatted = p[3], tooWide = p[1] == "true", tooTall = p[2] == "true"
                });
            }
            return list;
        }

        public async Task<object> KeyAsync(RemoteKey key, int repeat, int gapMs, int settleMs, CancellationToken token)
        {
            for (var i = 0; i < repeat; i++)
            {
                if (i > 0 && gapMs > 0)
                    await Task.Delay(gapMs, token).ConfigureAwait(false);
                // Not OnKey: an unhandled Back on Home must not leave the app (and with it the API).
                await OnMain(() =>
                {
                    lastKeyAt = NowMs;   // as a remote key: prefetch and the picture budget see it
                    ScheduleRestCheck();
                    Shell.HandleKey(key);
                    Repaint();
                    return true;
                }).ConfigureAwait(false);
            }
            var deadline = NowMs + settleMs;
            var calm = 0;
            while (NowMs < deadline && calm < 2)
            {
                await Task.Delay(60, token).ConfigureAwait(false);
                calm = await OnMain(() => Settled).ConfigureAwait(false) ? calm + 1 : 0;
            }
            return await OnMain(() => FrameReport(false, false, calm >= 2)).ConfigureAwait(false);
        }

        public Task<object> FrameAsync(bool nodes, bool overflow, bool reset, CancellationToken token) =>
            OnMain(() =>
            {
                DrainStage();
                var report = FrameReport(nodes, overflow, Settled);
                if (reset)
                    Perf.Reset();
                return report;
            });

        /// Main thread. The system wants memory back while the app is hidden: drop the decoded pictures (up to 64 MB);
        /// the stage asks for what it shows again when it is next drawn.
        public void ReleaseImageCache()
        {
            if (disposed) return;
            images.ReleaseCache();
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            Shell.Changed -= shellChanged;
            // A later Activity builds its own shell: this one's screens close, so a Home left here stops reloading its
            // rows on every recommendations change and lets go of its data.
            try { Shell.CloseAll(); }
            catch (Exception error) { Trace?.Invoke("ui: closing screens failed: " + error.Message); }
            main.RemoveCallbacks(tick);
            main.RemoveCallbacks(restCheck);
            main.RemoveCallbacks(changedRepaint);
            trailers?.Hide();
            stage.SetListener(null);
            images.Dispose();
            AndroidDispatcher.Hold = null;
            AndroidDispatcher.Work = null;
        }

        // ---- stage callbacks (UI thread) ----

        private void OnAnimatingChanged(bool value) => animating = value;

        private void OnFirstDraw()
        {
            if (introFrameRendered)
                return;
            introFrameRendered = true;
            Trace?.Invoke("ui: first ui frame on screen");
        }

        private sealed class StageListener : Java.Lang.Object, MotionStage.IListener
        {
            private readonly AndroidUiHost host;

            public StageListener(AndroidUiHost host) { this.host = host; }

            void MotionStage.IListener.OnAnimatingChanged(bool animating) => host.OnAnimatingChanged(animating);

            void MotionStage.IListener.OnTrailerGone(int key) => host.OnTrailerGone(key);

            void MotionStage.IListener.OnFirstDraw() => host.OnFirstDraw();
        }
    }
}
