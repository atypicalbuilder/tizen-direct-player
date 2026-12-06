#if USE_NUI
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ru7100.Core.Ui;
using Tizen.NUI;
using Path = System.IO.Path;

namespace Ru7100.TvUi
{
    /// Hosts the TV UI in a Tizen.NUI (DALi) OpenGL ES window.
    /// No 30fps C# paint loop: layouts are built and handed to NuiFramePainter only when Shell.Version changes,
    /// and DALi's native render thread drives all animations at 60Hz VSync.
    internal sealed class NuiUiHost : ITvUiHost
    {
        private const int IntroTickEveryMs = 33;
        private const int ShellTickEveryMs = 100;
        private const int RestBeforeBigFetchMs = 220;

        private readonly Window window;
        private readonly NuiDispatcher dispatcher;
        private readonly NuiFramePainter painter;
        private readonly UiAssets assets;
        private readonly PosterCache posters;
        private readonly Action exitApp;
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly Stopwatch stageClock = Stopwatch.StartNew();
        private readonly HashSet<string> prefetched = new HashSet<string>();

        private Tizen.NUI.Timer shellTimer;
        private uint shellTimerInterval = IntroTickEveryMs;
        private int builtVersion = -1;
        private UiFrame target;
        private bool forcePaint;
        private long lastKeyAt;
        private bool restedFetchDone;
        private int lastPaintedNodes;
        private int introFramesPainted;
        private int lastPaintedIntroPhase = -1;
        private bool preFlightCollected;
        private int keyEventsReceived;
        private string lastKeyName;

        public NuiUiHost(Window window, NuiDispatcher dispatcher, UiServices services, string posterCacheDirectory, Action exitApp, ITrailerPlayer trailers = null, Ru7100Probe.TizenPlayerBackend mainPlayer = null)
        {
            this.window = window ?? throw new ArgumentNullException(nameof(window));
            this.dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
            this.exitApp = exitApp;

            Shell = new TvShell(services);
            var dataDir = Path.GetDirectoryName(posterCacheDirectory.TrimEnd('/')) ?? posterCacheDirectory;
            TvUiDevFlags.Load(dataDir);
            TrailersSupported = trailers != null;
            services.TrailerPlayback = TrailersSupported;
            Trailers = trailers;

            posters = new PosterCache(posterCacheDirectory, webp: false, migrateInBackground: true) { OnError = TvUiDiagnostics.DownloadFailed };
            AssetDirectory = Path.Combine(dataDir, "ui-assets-v" + UiAssets.Version);
            assets = new UiAssets(AssetDirectory);
            SeedShippedAssets(AssetDirectory);
            var warm = assets;
            Task.Run(() => { try { warm.Prewarm(); } catch (Exception) { } });

            painter = new NuiFramePainter(window, posters, assets, dispatcher.Post, trailers, mainPlayer);

            if (trailers is Ru7100Probe.Trailer.TizenTrailerPlayer video)
            {
                video.VideoChanged += () => dispatcher.Post(() =>
                {
                    forcePaint = true;
                    Repaint();
                });
            }

            services.LaunchTrace = line => Ru7100Probe.Program.Trace(line);
            services.FetchOffUiThread = true;
            services.LaunchIntroReady = () => introFramesPainted >= 2 && UiGlyphs.Names.Where(UiGlyphs.IsLogo).All(warm.HasGlyph);
            services.LaunchHandoffReady = () =>
            {
                if (painter.PendingImages != 0 || lastPaintedNodes <= 30 || LaunchProfile.MsSinceHeavy < 300)
                    return false;
                if (Shell.Current is HomeViewModel h && h.Intro != null && h.Intro.Elapsed(h.LayoutNowMs) < 3800 && !h.InitialDataReady)
                    return false;
                if (!preFlightCollected)
                {
                    preFlightCollected = true;
                    LaunchProfile.Timed("pre-flight gc", () => GC.Collect(1, GCCollectionMode.Forced, true));
                    LaunchProfile.HeavyAt = LaunchProfile.NowMs;
                    return false;
                }
                return true;
            };
            // On NUI, UiLayout.Build already skips Home() until Intro.ShowHome, so do NOT hold ViewModel callbacks:
            // library, new-episodes, hero extras and poster prefetches finish concurrently during the 2.2 s intro.
            NuiDispatcher.Hold = null;

            window.KeyEvent += OnWindowKey;
            Ru7100Probe.Program.Trace("nui: host ready, window " + window.WindowSize.Width + "x" + window.WindowSize.Height);
        }

        public TvShell Shell { get; }
        public object PosterStats => posters.Stats;
        public string AssetDirectory { get; }
        public bool TrailersSupported { get; }
        public ITrailerPlayer Trailers { get; }
        public UiPerfStats Perf { get; } = new UiPerfStats();

        public void Start(Screen root)
        {
            Shell.Start(root);
            Repaint();
            shellTimerInterval = IntroTickEveryMs;
            shellTimer = new Tizen.NUI.Timer(shellTimerInterval);
            shellTimer.Tick += OnShellTick;
            shellTimer.Start();
        }

        private bool OnShellTick(object source, Tizen.NUI.Timer.TickEventArgs e)
        {
            var now = clock.ElapsedMilliseconds;
            Perf.Heartbeat(stageClock.Elapsed.TotalMilliseconds, shellTimerInterval);
            if (introFramesPainted == 1)
                introFramesPainted = 2;   // one render cycle has elapsed since first paint
            if (!restedFetchDone && now - lastKeyAt >= RestBeforeBigFetchMs)
            {
                restedFetchDone = true;
                Prefetch();
            }
            LaunchProfile.Timed("tick " + Shell.Current?.Kind, Shell.Tick);
            NuiDispatcher.DrainHeld();
            Repaint();
            var wantInterval = (uint)(Shell.Current is HomeViewModel h && h.Intro != null ? IntroTickEveryMs : ShellTickEveryMs);
            if (wantInterval != shellTimerInterval && shellTimer != null)
            {
                shellTimerInterval = wantInterval;
                shellTimer.Interval = wantInterval;
            }
            return true;
        }

        private void OnWindowKey(object sender, Window.KeyEventArgs e)
        {
            if (e?.Key == null || e.Key.State != Key.StateType.Down)
                return;
            keyEventsReceived++;
            lastKeyName = e.Key.KeyPressedName;
            OnKey(e.Key.KeyPressedName);
        }

        public void OnKey(string tizenKeyName)
        {
            var key = RemoteKeys.FromTizen(tizenKeyName);
            if (key == RemoteKey.None)
                return;
            lastKeyAt = clock.ElapsedMilliseconds;
            var handled = Shell.HandleKey(key);
            if (!handled && key == RemoteKey.Back)
                exitApp?.Invoke();
            Repaint();
        }

        public void Repaint()
        {
            var changed = Shell.Version != builtVersion;
            var forced = forcePaint && target != null;
            forcePaint = false;
            if (!changed && !forced)
                return;

            // While the intro cover hides Home, row/data arrivals only need to kick off poster prefetch — never
            // rebuild or interrupt the GPU intro animation unless the intro's own visual keyframe advanced.
            if (changed && !forced && Shell.Current is HomeViewModel introHome && introHome.Intro != null && !introHome.Intro.ShowHome(introHome.LayoutNowMs))
            {
                var phase = introHome.Intro.VisualPhase(introHome.LayoutNowMs);
                if (phase == lastPaintedIntroPhase)
                {
                    builtVersion = Shell.Version;
                    Prefetch();
                    return;
                }
                lastPaintedIntroPhase = phase;
            }
            else
            {
                lastPaintedIntroPhase = -1;
            }

            try
            {
                var sample = new UiFrameSample { AtMs = clock.ElapsedMilliseconds };
                var started = stageClock.Elapsed.TotalMilliseconds;
                if (changed)
                {
                    builtVersion = Shell.Version;
                    painter.ReducedMotion = Shell.Services.Player?.Settings?.ReducedMotion ?? false;
                    target = UiLayout.Build(Shell);
                    sample.BuildMs = stageClock.Elapsed.TotalMilliseconds - started;
                }
                var t0 = stageClock.Elapsed.TotalMilliseconds;
                painter.Paint(target);
                if (changed)
                    Prefetch();
                var t1 = stageClock.Elapsed.TotalMilliseconds;
                sample.PaintMs = t1 - t0;
                var c = painter.TakeCounters();
                sample.Nodes = c.Nodes;
                sample.Created = c.Created;
                sample.Removed = c.Removed;
                sample.Updated = c.Updated;
                sample.TextSet = c.TextSet;
                sample.Restacked = c.Restacked;
                Perf.Record(sample);
                lastPaintedNodes = sample.Nodes;
                if (introFramesPainted == 0 && Shell.Current != null)
                    introFramesPainted = 1;
            }
            catch (Exception error)
            {
                Tizen.Log.Error("RU7100Ui", "NUI paint failed: " + error);
                Ru7100Probe.Program.Trace("nui paint error: " + error.Message);
            }
        }

        private void Prefetch()
        {
            if (!(Shell.Current is HomeViewModel home))
                return;
            var rested = clock.ElapsedMilliseconds - lastKeyAt >= RestBeforeBigFetchMs;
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
            posters.GetAsync(url, CancellationToken.None, speculative: true).ContinueWith(done => { var _ = done.Exception; }, TaskScheduler.Default);
        }

        private static void SeedShippedAssets(string assetDirectory)
        {
            try
            {
                var shipped = Path.Combine(Tizen.Applications.Application.Current.DirectoryInfo.SharedResource, "ui");
                if (!Directory.Exists(shipped)) return;
                foreach (var file in Directory.GetFiles(shipped, "*.png"))
                {
                    var dest = Path.Combine(assetDirectory, Path.GetFileName(file));
                    if (!File.Exists(dest)) File.Copy(file, dest);
                }
            }
            catch (Exception error) { Ru7100Probe.Program.Trace("nui: seeding shipped assets failed: " + error.Message); }
        }

        // ---- diagnostics & dev tools (dev.key, dev.frame) ----

        private static int stackingBusy;

        public object StackingDump()
        {
            if (Interlocked.CompareExchange(ref stackingBusy, 1, 0) != 0)
                return new { error = "another stacking dump is running" };
            try { return OnMainLoop(() => (object)new { painter = painter.Dump(), keys = new { keyEventsReceived, lastKeyName }, perf = Perf.Snapshot(clock.ElapsedMilliseconds) }).GetAwaiter().GetResult(); }
            catch (Exception error) { return new { error = error.Message }; }
            finally { Interlocked.Exchange(ref stackingBusy, 0); }
        }

        private Task<T> OnMainLoop<T>(Func<T> read)
        {
            var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (dispatcher.IsMainThread)
            {
                try { done.TrySetResult(read()); }
                catch (Exception error) { done.TrySetException(error); }
                return done.Task;
            }
            dispatcher.Post(() =>
            {
                try { done.TrySetResult(read()); }
                catch (Exception error) { done.TrySetException(error); }
            });
            return done.Task;
        }

        private bool Settled => !painter.IsAnimating && Shell.Version == builtVersion && (Shell.Current?.PendingLoads ?? 0) == 0 && painter.PendingImages == 0;

        private object FrameReport(bool nodes, bool? settled) => new
        {
            renderer = "Tizen.NUI",
            screen = Shell.Current?.Kind.ToString(),
            version = Shell.Version,
            settled,
            animating = painter.IsAnimating,
            pendingLoads = Shell.Current?.PendingLoads ?? 0,
            objects = painter.ObjectCount,
            keys = new { keyEventsReceived, lastKeyName },
            text = UiText.RenderText(Shell),
            perf = Perf.Snapshot(clock.ElapsedMilliseconds),
            nodes = nodes && target != null
                ? target.Nodes.Select(n => new { n.Key, kind = n.Kind.ToString(), n.X, n.Y, n.W, n.H, n.Text, n.FontSize, n.Fill, n.Opacity, n.ImageUrl }).ToList()
                : null,
        };

        public async Task<object> KeyAsync(RemoteKey key, int repeat, int gapMs, int settleMs, CancellationToken token)
        {
            for (var i = 0; i < repeat; i++)
            {
                if (i > 0 && gapMs > 0)
                    await Task.Delay(gapMs, token).ConfigureAwait(false);
                await OnMainLoop(() =>
                {
                    lastKeyAt = clock.ElapsedMilliseconds;
                    Shell.HandleKey(key);
                    Repaint();
                    return true;
                }).ConfigureAwait(false);
            }
            var deadline = clock.ElapsedMilliseconds + settleMs;
            var calm = 0;
            while (clock.ElapsedMilliseconds < deadline && calm < 2)
            {
                await Task.Delay(50, token).ConfigureAwait(false);
                calm = await OnMainLoop(() => Settled).ConfigureAwait(false) ? calm + 1 : 0;
            }
            return await OnMainLoop(() => FrameReport(false, calm >= 2)).ConfigureAwait(false);
        }

        public Task<object> FrameAsync(bool nodes, bool overflow, bool reset, CancellationToken token) =>
            OnMainLoop(() =>
            {
                var report = FrameReport(nodes, Settled);
                if (reset)
                    Perf.Reset();
                return report;
            });

        public void Dispose()
        {
            window.KeyEvent -= OnWindowKey;
            if (shellTimer != null)
            {
                shellTimer.Tick -= OnShellTick;
                shellTimer.Stop();
                shellTimer.Dispose();
                shellTimer = null;
            }
            painter.Dispose();
        }
    }
}
#endif
