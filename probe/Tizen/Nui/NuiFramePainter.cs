#if USE_NUI
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Ru7100.Core.Ui;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Ru7100.TvUi
{
    /// Native GPU (DALi / OpenGL ES) painter for UiFrame on Tizen 5.0.
    ///
    /// C# builds the target layout once per state change; DALi's native C++ render thread runs ALL position,
    /// size and opacity animations at locked 60Hz VSync in a single batched Animation, and decodes images
    /// asynchronously off the main loop.
    internal sealed class NuiFramePainter : IDisposable
    {
        private enum ViewRole { Box, RoundedBox, Gradient, Image, Text, Hole }

        private struct CachedColor
        {
            public float R, G, B, A;
            public Color Native;
        }

        private readonly struct VisualKey : IEquatable<VisualKey>
        {
            public readonly byte Kind; // 1=RoundedBox, 2=CornerOverlay, 3=Shadow, 4=Glyph, 5=Gradient
            public readonly int A;
            public readonly int B;
            public readonly string Path;
            public readonly string ColorHex;

            public VisualKey(byte kind, int a, int b, string path, string colorHex)
            {
                Kind = kind;
                A = a;
                B = b;
                Path = path;
                ColorHex = colorHex;
            }

            public bool Equals(VisualKey other) =>
                Kind == other.Kind && A == other.A && B == other.B
                && string.Equals(Path, other.Path, StringComparison.Ordinal)
                && string.Equals(ColorHex, other.ColorHex, StringComparison.Ordinal);

            public override bool Equals(object obj) => obj is VisualKey other && Equals(other);

            public override int GetHashCode()
            {
                unchecked
                {
                    var h = (Kind * 397) ^ A;
                    h = (h * 397) ^ B;
                    h = (h * 397) ^ (Path != null ? StringComparer.Ordinal.GetHashCode(Path) : 0);
                    h = (h * 397) ^ (ColorHex != null ? StringComparer.Ordinal.GetHashCode(ColorHex) : 0);
                    return h;
                }
            }
        }

        private sealed class Entry
        {
            public string Key;
            public View View;
            public ViewRole Role;
            public UiNode Applied;
            public UiNode Node;
            public bool Fresh = true;
            public bool OverlayFresh;
            public bool Parked;
            public bool Exiting;
            public bool Visible;
            public bool Occluded;
            public bool ResourcePending;
            public bool CountedPending;
            public long ResourceDeadlineMs;
            public bool AwaitingTexture;
            public string ImageUrl;
            public string LocalPath;
            public bool? Loaded;
            public int ImageW, ImageH;
            public PixelRect? Opaque;
            public bool HasPixelArea, AnimCrop;
            public float AreaX, AreaY, AreaW, AreaH;
            /// Target geometry/opacity currently animated toward (or settled at).
            public float TargetX, TargetY, TargetW, TargetH, TargetAlpha = 1f;
            /// Which properties are currently mid-flight in batchAnim (so an interruption resumes them cleanly).
            public bool AnimPos, AnimSize, AnimAlpha;
            /// Monotonic ms when this entry's current GPU animation completes (<= now means settled).
            public long FinishAtMs;
            /// Paint serial stamp when this entry was handled in the current Paint() call.
            public int AnimPaintId;
            /// Optional 1-object hollow 9-patch corner overlay for rounded images.
            public View CornerOverlay;
            public bool CornerOverlayVisible;
            public int CornerRadius;
            public string CornerColor;
            /// Stored delegate so DestroyView can unsubscribe ResourceReady and release native callback handles.
            public EventHandler<ImageView.ResourceReadyEventArgs> ResourceReadyHandler;
            public int ZOrder = -1;
            /// True when this TextLabel last rendered rich markup (UiNode.Runs), so reusing it as plain text resets markup/underline/spacing.
            public bool WasRichText;
        }

        private const string HoleKey = "\u0001video-hole";
        private const int ParkLimit = 180;
        private const int ParkedPictureLimit = 36;
        private const int ScreenTransitionMs = UiAnimator.ScreenTransitionMs;
        private const int ScreenSlidePx = UiAnimator.ScreenSlidePx;
        private const int ResourceTimeoutMs = 1200;
        private const int DeferredDisposeDelayMs = 150;

        private readonly Window window;
        private readonly View stage;
        private readonly View background;
        private readonly PosterCache posters;
        private readonly UiAssets assets;
        private readonly ITrailerPlayer trailers;
        private readonly Ru7100Probe.TizenPlayerBackend mainPlayer;
        /// Letterbox bars for the player screen (children of the background view, so always under every node).
        private View barA, barB;
        private int lastVideoW = -1, lastVideoH = -1;
        private string lastLetterbox;
        private bool letterboxVisible;
        private bool backgroundVisible;
        private readonly Action<Action> post;
        private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        private readonly Stopwatch clock = Stopwatch.StartNew();

        private readonly Dictionary<string, Entry> entries = new Dictionary<string, Entry>();
        private readonly Dictionary<string, LinkedListNode<KeyValuePair<string, Entry>>> parked = new Dictionary<string, LinkedListNode<KeyValuePair<string, Entry>>>();
        private readonly LinkedList<KeyValuePair<string, Entry>> parkOrder = new LinkedList<KeyValuePair<string, Entry>>();
        private readonly HashSet<string> seenKeys = new HashSet<string>();
        private readonly NuiStackOrder stackOrder = new NuiStackOrder();
        private readonly List<View> stageOrder = new List<View>(256);
        private readonly List<string> departed = new List<string>();
        private readonly HashSet<string> coveredKeys = new HashSet<string>();
        private readonly List<UiNode> deferredNodes = new List<UiNode>(8);
        private readonly List<Entry> pendingResourceEntries = new List<Entry>(16);
        private readonly Queue<(View View, long ReadyAtMs)> disposeQueue = new Queue<(View, long)>(32);

        private readonly ConcurrentDictionary<string, Lazy<string>> fittedLogos = new ConcurrentDictionary<string, Lazy<string>>();
        private readonly ConcurrentDictionary<string, (int W, int H)> imageSizes = new ConcurrentDictionary<string, (int W, int H)>();
        private readonly Dictionary<string, CachedColor> colorCache = new Dictionary<string, CachedColor>(64);
        private readonly Dictionary<VisualKey, PropertyMap> visualMapCache = new Dictionary<VisualKey, PropertyMap>(64);
        private readonly Dictionary<string, PropertyMap> strokeMapCache = new Dictionary<string, PropertyMap>(8);
        private readonly Dictionary<int, PropertyMap> subtitleOutlineCache = new Dictionary<int, PropertyMap>(8);

        // Cached Color constants (disposed in Dispose()).
        private readonly Color colorTransparent;
        private readonly Color colorWhite;
        private readonly Color colorBlack;

        // Cached TextLabel PropertyMaps so text updates don't allocate native SWIG maps per node.
        private readonly PropertyMap boldStyle;
        private readonly PropertyMap regularStyle;
        private readonly PropertyMap italicStyle;
        private readonly PropertyMap boldItalicStyle;
        private readonly PropertyMap subtitleOutline;
        private readonly PropertyMap subtitleShadow;
        private readonly PropertyMap emptyMap;

        private List<string> lastOrder = new List<string>();
        private List<string> spareOrder = new List<string>();
        private string lastScreenKey;
        private string lastBackground = "";
        private string trailerKey;
        private int parkedPictures;
        private int pendingImages;

        /// Deferred hero:bg:* load while rapidly scrolling (fired on MaintenanceTick once focus rests).
        private Entry deferredHeroEntry;
        private UiNode deferredHeroNode;
        private string deferredHeroUrl;

        /// Single reusable GPU animation driving all currently-moving views in lockstep (never disposed in Finished).
        private readonly Animation batchAnim;
        private bool batchRunning;
        private bool batchDirty;
        private long batchFinishAtMs;
        private int batchGeneration;
        private int batchFinishedGen = -1;
        private int paintSerial;
        private bool batchPreparedThisPaint;
        private bool batchCancelledThisPaint;
        private bool batchHasNewAnim;
        private int batchDuration;
        private List<Entry> activeAnimEntries = new List<Entry>(64);
        private List<Entry> prevAnimEntries = new List<Entry>(64);
        private List<Entry> exitingEntries = new List<Entry>(16);
        private List<Entry> pendingParkList = new List<Entry>(16);
        private List<Entry> hideOnBatchEnd = new List<Entry>(16);
        private List<Entry> pendingHideList = new List<Entry>(16);

        /// Dedicated reusable GPU animation for smooth hero:bg crossfades (keeps outgoing backdrop solid underneath
        /// until the incoming 1080p backdrop finishes decoding, then dissolves cleanly on top with zero blank flash).
        private readonly Animation heroFadeAnim;
        private bool heroFadeRunning;
        private Entry heroFadeTarget;
        private Entry heldHeroBg;
        private string activeHeroBgKey;

        private static readonly AlphaFunction MoveCurve = new AlphaFunction(new Vector2(0.2f, 0f), new Vector2(0f, 1f));
        private static readonly AlphaFunction FadeInCurve = new AlphaFunction(AlphaFunction.BuiltinFunctions.EaseOutSine);
        private static readonly AlphaFunction FadeOutCurve = new AlphaFunction(AlphaFunction.BuiltinFunctions.EaseIn);

        public struct Counters
        {
            public int Nodes, Created, Removed, Updated, Animated, TextSet, Restacked, ImagesApplied;
        }

        private Counters counters;

        public NuiFramePainter(Window window, PosterCache posters, UiAssets assets, Action<Action> post, ITrailerPlayer trailers = null, Ru7100Probe.TizenPlayerBackend mainPlayer = null)
        {
            this.window = window ?? throw new ArgumentNullException(nameof(window));
            this.posters = posters ?? throw new ArgumentNullException(nameof(posters));
            this.assets = assets ?? throw new ArgumentNullException(nameof(assets));
            this.post = post ?? (a => a());
            this.trailers = trailers ?? new StillImageTrailerPlayer();
            this.mainPlayer = mainPlayer;

            colorTransparent = new Color(0f, 0f, 0f, 0f);
            colorWhite = new Color(1f, 1f, 1f, 1f);
            colorBlack = new Color(0f, 0f, 0f, 1f);

            boldStyle = new PropertyMap();
            using (var v = new PropertyValue("bold")) boldStyle.Add("weight", v);
            using (var v = new PropertyValue("normal")) boldStyle.Add("slant", v);
            regularStyle = new PropertyMap();
            using (var v = new PropertyValue("regular")) regularStyle.Add("weight", v);
            using (var v = new PropertyValue("normal")) regularStyle.Add("slant", v);
            italicStyle = new PropertyMap();
            using (var v = new PropertyValue("regular")) italicStyle.Add("weight", v);
            using (var v = new PropertyValue("italic")) italicStyle.Add("slant", v);
            boldItalicStyle = new PropertyMap();
            using (var v = new PropertyValue("bold")) boldItalicStyle.Add("weight", v);
            using (var v = new PropertyValue("italic")) boldItalicStyle.Add("slant", v);
            subtitleOutline = new PropertyMap();
            using (var vc = new PropertyValue(colorBlack)) subtitleOutline.Add("color", vc);
            using (var vw = new PropertyValue(2.5f)) subtitleOutline.Add("width", vw);
            subtitleShadow = new PropertyMap();
            using (var sc = new Color(0f, 0f, 0f, 0.85f))
            using (var vc = new PropertyValue(sc))
                subtitleShadow.Add("color", vc);
            using (var so = new Vector2(0f, 3f))
            using (var vo = new PropertyValue(so))
                subtitleShadow.Add("offset", vo);
            using (var sb = new PropertyValue(6f))
                subtitleShadow.Add("blurRadius", sb);
            emptyMap = new PropertyMap();

            stage = MakeBaseView(0, 0, UiFrame.Width, UiFrame.Height);
            stage.Name = "stage";
            window.Add(stage);

            // Background sits permanently at stage index 0 (never moved). Hidden during normal browsing because
            // window.BackgroundColor already clears the 1080p framebuffer for free on tile-based Mali GPUs; shown
            // only for video-hole / card-hole / letterbox bars.
            background = MakeBaseView(0, 0, UiFrame.Width, UiFrame.Height);
            background.Name = "background";
            background.Hide();
            backgroundVisible = false;
            StageAdd(background);

            batchAnim = new Animation(1);
            batchAnim.Finished += OnBatchFinished;

            heroFadeAnim = new Animation(1);
            heroFadeAnim.Finished += OnHeroFadeFinished;
        }

        /// True while the user is rapidly navigating (key repeat / fast flicks): defers 1080p hero:bg:* loads
        /// until focus rests so GPU texture uploads don't stall 60Hz card scrolling.
        public Func<bool> IsRapidNavigating { get; set; }

        public bool ReducedMotion { get; set; }
        public int ObjectCount => entries.Count;
        public int PendingImages => Volatile.Read(ref pendingImages);
        public bool IsAnimating => batchRunning && clock.ElapsedMilliseconds < batchFinishAtMs;

        /// Called periodically on the NUI main loop (~100 ms from NuiUiHost.OnShellTick):
        /// 1) Sweeps pending ResourceReady deadlines (replaces per-image Task.Delay timers).
        /// 2) Drains deferred native View disposes safely >= 150 ms after stage.Remove.
        /// 3) Starts any hero:bg:* load deferred during rapid scrolling once focus rests.
        public void MaintenanceTick()
        {
            var now = clock.ElapsedMilliseconds;

            if (pendingResourceEntries.Count > 0)
            {
                for (var i = pendingResourceEntries.Count - 1; i >= 0; i--)
                {
                    var e = pendingResourceEntries[i];
                    if (!e.ResourcePending)
                    {
                        RemoveAtSwap(pendingResourceEntries, i);
                        continue;
                    }
                    if (now >= e.ResourceDeadlineMs)
                    {
                        RemoveAtSwap(pendingResourceEntries, i);
                        FinishResourcePending(e);
                        if (!e.Parked && !e.Exiting && e.View is ImageView iv && iv.LoadingStatus == ImageView.LoadingStatusType.Ready)
                            RevealReadyImage(e, iv);
                        else
                            SetVisible(e, false);
                    }
                }
            }

            if (disposeQueue.Count > 0)
            {
                while (disposeQueue.Count > 0 && disposeQueue.Peek().ReadyAtMs <= now)
                {
                    var dead = disposeQueue.Dequeue().View;
                    try { dead.Dispose(); } catch (Exception) { }
                }
            }

            FlushDeferredHeroLoad();
        }

        private void FlushDeferredHeroLoad()
        {
            if (deferredHeroEntry == null)
                return;
            if (IsRapidNavigating != null && IsRapidNavigating())
                return;
            var entry = deferredHeroEntry;
            var node = deferredHeroNode;
            var url = deferredHeroUrl;
            deferredHeroEntry = null;
            deferredHeroNode = null;
            deferredHeroUrl = null;
            if (entry.Key == activeHeroBgKey && !entry.Parked && !entry.Exiting && entry.ImageUrl == url
                && entry.Loaded == null && entry.View is ImageView heroImg)
            {
                LoadRemoteImage(entry, heroImg, entry.Node ?? node, url);
            }
        }

        private static void RemoveAtSwap<T>(List<T> list, int index)
        {
            var last = list.Count - 1;
            if (index < last)
                list[index] = list[last];
            list.RemoveAt(last);
        }

        private void SetBackgroundVisible(bool visible)
        {
            if (backgroundVisible == visible)
                return;
            backgroundVisible = visible;
            if (visible)
                background.Show();
            else
                background.Hide();
        }

        /// Places the two letterbox bars for the playing video and returns a key for the layout, or null when the
        /// picture's size is unknown (then nothing is painted, so the video is never covered).
        private string Letterbox()
        {
            int w, h;
            if (mainPlayer == null || !mainPlayer.TryGetPictureSize(out w, out h))
                return null;
            if (w == lastVideoW && h == lastVideoH && lastLetterbox != null)
            {
                if (lastLetterbox != "@full" && !letterboxVisible && barA != null)
                {
                    barA.Show();
                    barB.Show();
                    letterboxVisible = true;
                }
                return lastLetterbox;
            }
            lastVideoW = w;
            lastVideoH = h;
            const int W = UiFrame.Width, H = UiFrame.Height;
            var scale = Math.Min((double)W / w, (double)H / h);
            var pw = (int)Math.Round(w * scale);
            var ph = (int)Math.Round(h * scale);
            // Bars stop 1 px short of the picture, so rounding never covers a line of it.
            int ax, ay, aw, ah, bx, by, bw, bh;
            if (H - ph >= 6)
            {
                var bar = (H - ph) / 2 - 1;
                ax = 0; ay = 0; aw = W; ah = bar;
                bx = 0; by = H - bar; bw = W; bh = bar;
            }
            else if (W - pw >= 6)
            {
                var bar = (W - pw) / 2 - 1;
                ax = 0; ay = 0; aw = bar; ah = H;
                bx = W - bar; by = 0; bw = bar; bh = H;
            }
            else
            {
                HideLetterbox();
                lastLetterbox = "@full";
                return "@full";
            }
            if (barA == null)
            {
                barA = MakeBaseView(0, 0, 1, 1);
                barA.Name = "letterbox-a";
                barA.BackgroundColor = colorBlack;
                background.Add(barA);
                barB = MakeBaseView(0, 0, 1, 1);
                barB.Name = "letterbox-b";
                barB.BackgroundColor = colorBlack;
                background.Add(barB);
                letterboxVisible = true;
            }
            var key = "@bars:" + aw + "x" + ah + "," + bw + "x" + bh + "@" + bx + "," + by;
            if (key != lastLetterbox)
            {
                lastLetterbox = key;
                SetPos(barA, ax, ay);
                SetSize(barA, aw, ah);
                SetPos(barB, bx, by);
                SetSize(barB, bw, bh);
                Ru7100Probe.Program.Trace("nui: letterbox " + w + "x" + h + " -> " + key);
            }
            if (!letterboxVisible)
            {
                barA.Show();
                barB.Show();
                letterboxVisible = true;
            }
            return key;
        }

        private void HideLetterbox()
        {
            if (!letterboxVisible)
                return;
            letterboxVisible = false;
            barA?.Hide();
            barB?.Hide();
        }

        private void OnHeroFadeFinished(object sender, EventArgs e)
        {
            if (!heroFadeRunning)
                return;
            heroFadeRunning = false;
            heroFadeTarget = null;
            RetireHeldHeroBg();
        }

        private void StopHeroCrossfade()
        {
            heroFadeTarget = null;
            if (!heroFadeRunning)
                return;
            heroFadeRunning = false;
            try
            {
                heroFadeAnim.Stop(Animation.EndActions.Cancel);
                heroFadeAnim.Clear();
            }
            catch (Exception) { }
        }

        private void RetireHeldHeroBg()
        {
            var old = heldHeroBg;
            heldHeroBg = null;
            if (old == null || old.Key == activeHeroBgKey)
                return;
            if (entries.TryGetValue(old.Key, out var current) && current == old)
            {
                old.Exiting = false;
                entries.Remove(old.Key);
                Park(old.Key, old);
                counters.Removed++;
            }
        }

        private void StartHeroCrossfade(Entry incoming, ImageView img)
        {
            StopHeroCrossfade();
            try { heroFadeAnim.Clear(); } catch (Exception) { }

            var ms = !ReducedMotion && incoming.Node != null ? Math.Min(280, Math.Max(160, incoming.Node.EnterMs)) : 0;
            if (ms <= 0 || heldHeroBg == null)
            {
                img.Opacity = incoming.TargetAlpha;
                SetVisible(incoming, true);
                RetireHeldHeroBg();
                return;
            }
            img.Opacity = 0f;
            SetVisible(incoming, true);
            heroFadeAnim.Duration = ms;
            heroFadeAnim.AnimateTo(img, "Opacity", incoming.TargetAlpha, 0, ms, FadeInCurve);
            heroFadeTarget = incoming;
            heroFadeRunning = true;
            heroFadeAnim.Play();
        }

        private void OnBatchFinished(object sender, EventArgs e)
        {
            if (!batchRunning || batchFinishedGen == batchGeneration)
                return;
            batchFinishedGen = batchGeneration;
            batchRunning = false;
            batchFinishAtMs = 0;

            for (var i = 0; i < activeAnimEntries.Count; i++)
            {
                var entry = activeAnimEntries[i];
                // On Tizen 5 a cancelled/restarted size animation can finish with the
                // old requested size even though position reached its destination.
                // Commit only resized views, once per batch, before culling fallbacks.
                if (entry.AnimSize && !entry.Parked && !entry.Exiting && entry.View != null)
                {
                    SetSize(entry.View, entry.TargetW, entry.TargetH);
                    ApplyCropTarget(entry);
                    if (entry.CornerOverlay != null)
                        SetSize(entry.CornerOverlay, entry.TargetW, entry.TargetH);
                }
                entry.AnimPos = entry.AnimSize = entry.AnimAlpha = false;
                entry.FinishAtMs = 0;
            }
            // During a shrink the backing still covers the control panel below the image.
            // Cull it only after both rectangles have reached their matching sizes.
            for (var i = 0; i < activeAnimEntries.Count; i++)
            {
                var image = activeAnimEntries[i];
                if (image.Role == ViewRole.Image && image.Loaded == true && image.Visible && !image.Exiting)
                    HideOccludedFallbacks(image.Key);
            }
            activeAnimEntries.Clear();

            for (var i = 0; i < pendingHideList.Count; i++)
            {
                var entry = pendingHideList[i];
                if (entry.TargetAlpha <= 0.001f && !entry.Parked && entry.View != null)
                    SetVisible(entry, false);
            }
            pendingHideList.Clear();

            for (var i = 0; i < pendingParkList.Count; i++)
            {
                var entry = pendingParkList[i];
                if (entry.Exiting && entries.TryGetValue(entry.Key, out var current) && current == entry)
                {
                    entry.Exiting = false;
                    entries.Remove(entry.Key);
                    Park(entry.Key, entry);
                    counters.Removed++;
                }
            }
            pendingParkList.Clear();
        }

        public Counters TakeCounters()
        {
            var taken = counters;
            counters = default(Counters);
            return taken;
        }

        private void CancelRunningBatchForPaint()
        {
            if (batchPreparedThisPaint)
                return;
            batchPreparedThisPaint = true;
            if (batchRunning)
            {
                batchRunning = false;
                batchFinishAtMs = 0;
                batchGeneration++;
                try { batchAnim.Stop(Animation.EndActions.Cancel); } catch (Exception) { }
                try { batchAnim.Clear(); } catch (Exception) { }
                batchDirty = false;
                batchCancelledThisPaint = true;

                // Snapshot animating entries so unrelated still-moving views resume seamlessly before Play().
                var tmp = prevAnimEntries;
                prevAnimEntries = activeAnimEntries;
                activeAnimEntries = tmp;
                activeAnimEntries.Clear();

                // Pending hides whose alpha reached 0 are already in prevAnimEntries (AnimAlpha=true) or finished;
                // flush any that already finished their fade, and clear pending lists (rebuilt for the new batch).
                pendingHideList.Clear();
                pendingParkList.Clear();
            }
            else if (batchDirty)
            {
                try { batchAnim.Clear(); } catch (Exception) { }
                batchDirty = false;
            }
        }

        private Animation EnsureBatch(int neededMs)
        {
            CancelRunningBatchForPaint();
            batchHasNewAnim = true;
            batchDirty = true;
            if (neededMs > batchDuration)
                batchDuration = neededMs;
            return batchAnim;
        }

        private void RecordAnimated(Entry entry)
        {
            if (entry.AnimPaintId != paintSerial)
            {
                entry.AnimPaintId = paintSerial;
                activeAnimEntries.Add(entry);
            }
        }

        public void Paint(UiFrame frame)
        {
            if (frame == null)
                return;

            var now = clock.ElapsedMilliseconds;
            var screenChanged = lastScreenKey != null && frame.ScreenKey != lastScreenKey;
            lastScreenKey = frame.ScreenKey;

            paintSerial++;
            batchPreparedThisPaint = false;
            batchCancelledThisPaint = false;
            batchHasNewAnim = false;
            batchDuration = 0;
            exitingEntries.Clear();
            hideOnBatchEnd.Clear();

            // Screen transitions always cancel any in-flight animations cleanly.
            if (screenChanged && batchRunning)
                CancelRunningBatchForPaint();

            // Single scan for both Trailer index and active hero:bg:* key (zero delegates, single pass).
            var nodes = frame.Nodes;
            var nodeCount = nodes.Count;
            var trailerAt = -1;
            string nextHeroBgKey = null;
            for (var at = 0; at < nodeCount; at++)
            {
                var n = nodes[at];
                if (trailerAt < 0 && n.Kind == UiNodeKind.Trailer)
                {
                    if (!TvUiDevFlags.NoCardHole || FullScreen(n))
                        trailerAt = at;
                }
                if (nextHeroBgKey == null && n.Key != null && n.Key.StartsWith("hero:bg:", StringComparison.Ordinal))
                    nextHeroBgKey = n.Key;
            }

            var video = trailers as Ru7100Probe.Trailer.IVideoHoleSource;
            var holeOpen = video != null && video.ShowingVideo;
            var cover = holeOpen ? Clamp01(video.CoverOpacity) : 1.0;
            var cardHole = holeOpen && !(video.HoleX <= 0 && video.HoleY <= 0 && video.HoleW >= UiFrame.Width && video.HoleH >= UiFrame.Height);

            if (!holeOpen || cardHole && trailerAt < 0)
                coveredKeys.Clear();
            else if (trailerAt >= 0)
            {
                coveredKeys.Clear();
                var hx = video.HoleX;
                var hy = video.HoleY;
                var hr = hx + video.HoleW;
                var hb = hy + video.HoleH;
                for (var at = 0; at < trailerAt; at++)
                {
                    var n = nodes[at];
                    if (n.Key == null)
                        continue;
                    var touches = n.X < hr && hx < n.X + n.W && n.Y < hb && hy < n.Y + n.H;
                    // A pop-out can cover neighbours' badges, captions and small logos. Only its
                    // own matching stills belong above the video during the dissolve.
                    var still = n.Kind == UiNodeKind.Image && n.X == hx && n.Y == hy && n.X + n.W == hr && n.Y + n.H == hb;
                    if (cardHole ? still : touches)
                        coveredKeys.Add(n.Key);
                }
            }

            var needTransparentWindow = holeOpen && (!cardHole || trailerAt >= 0);
            // Player screen: the window is transparent so the video plane shows, but the video plane leaves its
            // letterbox bars see-through too, and under our alpha window that shows the TV's launcher. Paint the bars
            // black ourselves, under every node, around the picture as LetterBox mode places it.
            var letterbox = frame.Background == null && !holeOpen ? Letterbox() : null;
            string bgState;
            if (!holeOpen)
                bgState = letterbox != null ? letterbox : (frame.Background ?? "");
            else if (cardHole)
                bgState = (frame.Background ?? "") + (trailerAt >= 0 ? "@card" : "@card-closing");
            else
                bgState = (frame.Background ?? "") + "@" + Math.Round(cover, 2);

            if (bgState != lastBackground)
            {
                lastBackground = bgState;
                if (letterbox != null)
                {
                    // Remove ColorVisual from background so it draws 0 pixels while still parenting barA/barB.
                    background.Background = emptyMap;
                    SetBackgroundVisible(true);
                    window.BackgroundColor = colorTransparent;
                }
                else if (frame.Background == null || holeOpen && !cardHole && cover <= 0.005)
                {
                    HideLetterbox();
                    SetBackgroundVisible(false);
                    window.BackgroundColor = colorTransparent;
                }
                else if (!needTransparentWindow)
                {
                    // Normal UI browsing: window.BackgroundColor already clears the 1080p framebuffer to opaque ink
                    // via free Mali tile glClear — hide the redundant full-screen background quad (saves 2.07M writes/frame).
                    HideLetterbox();
                    SetBackgroundVisible(false);
                    var c = ParseCachedColor(frame.Background);
                    if (c.A >= 0.999f)
                        window.BackgroundColor = c.Native;
                    else
                        using (var opaque = new Color(c.R, c.G, c.B, 1f))
                            window.BackgroundColor = opaque;
                }
                else
                {
                    // Transparent window (cardHole or fading full-screen trailer): background must draw opaque/fading ink
                    // so PlaceHole (BlendMode=0) can punch cleanly through it.
                    HideLetterbox();
                    var c = ParseCachedColor(frame.Background);
                    var a = cardHole ? 1f : (float)cover;
                    if (a >= 0.999f && c.A >= 0.999f)
                        background.BackgroundColor = c.Native;
                    else
                        using (var bgc = new Color(c.R, c.G, c.B, c.A * a))
                            background.BackgroundColor = bgc;
                    SetBackgroundVisible(true);
                    window.BackgroundColor = colorTransparent;
                }
            }

            if (frame.Background == null && parkedPictures > 0)
                ReleaseParkedPictures();

            counters.Nodes = nodeCount;
            var seen = seenKeys;
            seen.Clear();
            var order = spareOrder;
            order.Clear();

            var heroBgSwitched = nextHeroBgKey != activeHeroBgKey;
            activeHeroBgKey = nextHeroBgKey;
            if (screenChanged || nextHeroBgKey == null)
            {
                StopHeroCrossfade();
                RetireHeldHeroBg();
            }

            UiNode trailer = null;
            var useDeferred = cardHole && trailerAt >= 0;
            if (useDeferred)
                deferredNodes.Clear();

            for (var at = 0; at < nodeCount; at++)
            {
                var node = nodes[at];
                if (node.Kind == UiNodeKind.Trailer)
                {
                    if (at != trailerAt)
                        continue;
                    trailer = node;
                    if (useDeferred)
                    {
                        PlaceHole(node, seen, order);
                        for (var d = 0; d < deferredNodes.Count; d++)
                            Place(deferredNodes[d], seen, order, screenChanged, now);
                        deferredNodes.Clear();
                        useDeferred = false;
                    }
                    continue;
                }
                if (holeOpen && node.Key != null && (trailerAt < 0 || at < trailerAt) && coveredKeys.Contains(node.Key))
                {
                    if (cover <= 0.005 && !cardHole)
                        continue;
                    node = node.Clone();
                    node.Opacity *= cover;
                    // Cover opacity is stepped at 30fps by TizenTrailerPlayer: apply directly without restarting 170-320ms GPU animations.
                    node.MoveMs = 0;
                    if (useDeferred)
                    {
                        deferredNodes.Add(node);
                        continue;
                    }
                }
                Place(node, seen, order, screenChanged, now);
            }

            if (entries.Count > seen.Count)
            {
                departed.Clear();
                foreach (var kv in entries)
                    if (!seen.Contains(kv.Key))
                        departed.Add(kv.Key);
                for (var di = 0; di < departed.Count; di++)
                {
                    var stale = departed[di];
                    if (!entries.TryGetValue(stale, out var entry))
                        continue;   // an earlier RetireHeldHeroBg() in this loop may already have removed it
                    // Keep the previous loaded hero:bg:* solid underneath until the incoming hero:bg:* is Ready & crossfaded.
                    if (!screenChanged && nextHeroBgKey != null && stale.StartsWith("hero:bg:", StringComparison.Ordinal))
                    {
                        if (entry == heldHeroBg)
                            continue;   // still held underneath until incoming crossfade completes
                        if (entry.Visible && entry.Loaded == true && !entry.ResourcePending)
                        {
                            if (entry == heroFadeTarget)
                                StopHeroCrossfade();
                            RetireHeldHeroBg();
                            heldHeroBg = entry;
                            entry.Exiting = true;
                            entry.View.Opacity = 1f;
                            SetVisible(entry, true);
                            continue;
                        }
                        // Unready departing hero:bg:* (swiped past before it loaded): park immediately, keep existing heldHeroBg.
                        if ((entry.AnimPos || entry.AnimSize || entry.AnimAlpha) && batchRunning && !batchCancelledThisPaint)
                            CancelRunningBatchForPaint();
                        entries.Remove(stale);
                        Park(stale, entry);
                        counters.Removed++;
                        continue;
                    }
                    if (entry.Exiting)
                    {
                        var remaining = (int)(entry.FinishAtMs - now);
                        if (screenChanged || ReducedMotion || remaining <= 16)
                        {
                            if ((entry.AnimPos || entry.AnimSize || entry.AnimAlpha) && batchRunning && !batchCancelledThisPaint)
                                CancelRunningBatchForPaint();
                            entries.Remove(stale);
                            Park(stale, entry);
                            counters.Removed++;
                        }
                        else if (batchCancelledThisPaint)
                        {
                            // Batch was cancelled this paint: re-queue this exiting fade so it finishes cleanly.
                            var b = EnsureBatch(remaining);
                            b.AnimateTo(entry.View, "Opacity", 0f, 0, remaining, FadeOutCurve);
                            if (entry.CornerOverlay != null)
                                b.AnimateTo(entry.CornerOverlay, "Opacity", 0f, 0, remaining, FadeOutCurve);
                            entry.AnimAlpha = true;
                            RecordAnimated(entry);
                            exitingEntries.Add(entry);
                        }
                        continue;
                    }
                    var exitMs = !screenChanged && !ReducedMotion && entry.Visible && entry.Applied != null ? entry.Applied.ExitMs : 0;
                    if (exitMs > 0)
                    {
                        entry.Exiting = true;
                        entry.TargetAlpha = 0f;
                        entry.FinishAtMs = now + exitMs;
                        entry.AnimPos = false;
                        entry.AnimSize = false;
                        entry.AnimAlpha = true;
                        var b = EnsureBatch(exitMs);
                        b.AnimateTo(entry.View, "Opacity", 0f, 0, exitMs, FadeOutCurve);
                        if (entry.CornerOverlay != null)
                            b.AnimateTo(entry.CornerOverlay, "Opacity", 0f, 0, exitMs, FadeOutCurve);
                        RecordAnimated(entry);
                        exitingEntries.Add(entry);
                    }
                    else
                    {
                        if ((entry.AnimPos || entry.AnimSize || entry.AnimAlpha) && batchRunning && !batchCancelledThisPaint)
                            CancelRunningBatchForPaint();
                        entries.Remove(stale);
                        Park(stale, entry);
                        counters.Removed++;
                    }
                }
            }

            if (trailer == null && trailerKey != null)
            {
                trailers.Hide();
                trailerKey = null;
            }
            else if (trailer != null)
            {
                if (trailer.Key != trailerKey)
                {
                    trailers.Show(trailer.TitleId, trailer.VideoId, trailer.X, trailer.Y, trailer.W, trailer.H, trailer.Muted);
                    trailerKey = trailer.Key;
                }
                else
                    trailers.SetMuted(trailer.Muted);
            }

            // Keep heldHeroBg stacked immediately below activeHeroBgKey (and behind hero:fade-left/bottom).
            if (heldHeroBg != null)
            {
                if (nextHeroBgKey == null || heldHeroBg.Key == nextHeroBgKey)
                {
                    heldHeroBg = null;
                }
                else
                {
                    var idx = order.IndexOf(nextHeroBgKey);
                    if (idx >= 0)
                    {
                        order.Insert(idx, heldHeroBg.Key);
                        seen.Add(heldHeroBg.Key);
                    }
                    else
                        RetireHeldHeroBg();
                }
            }

            Restack(order);

            // If we switched to an already-cached hero:bg:* (e.g. unparked synchronously), crossfade it over heldHeroBg now.
            if (heroBgSwitched && heldHeroBg != null && nextHeroBgKey != null && entries.TryGetValue(nextHeroBgKey, out var newHero)
                && newHero.Loaded == true && !newHero.ResourcePending && newHero.View is ImageView newHeroImg)
            {
                StartHeroCrossfade(newHero, newHeroImg);
            }

            // If we had to cancel a running batch during this paint, resume any unrelated still-moving entries.
            if (batchCancelledThisPaint && prevAnimEntries.Count > 0)
            {
                for (var i = 0; i < prevAnimEntries.Count; i++)
                {
                    var entry = prevAnimEntries[i];
                    if (entry.Parked || entry.View == null || entry.AnimPaintId == paintSerial)
                        continue;
                    if (entry.Exiting)
                    {
                        if (entry == heldHeroBg)
                            continue;
                        var remExit = (int)(entry.FinishAtMs - now);
                        if (screenChanged || ReducedMotion || remExit <= 16)
                        {
                            if (entries.TryGetValue(entry.Key, out var cur) && cur == entry)
                            {
                                entry.Exiting = false;
                                entries.Remove(entry.Key);
                                Park(entry.Key, entry);
                                counters.Removed++;
                            }
                        }
                        else
                        {
                            var b = EnsureBatch(remExit);
                            b.AnimateTo(entry.View, "Opacity", 0f, 0, remExit, FadeOutCurve);
                            if (entry.CornerOverlay != null)
                                b.AnimateTo(entry.CornerOverlay, "Opacity", 0f, 0, remExit, FadeOutCurve);
                            entry.AnimAlpha = true;
                            RecordAnimated(entry);
                            exitingEntries.Add(entry);
                        }
                        continue;
                    }
                    if (!entry.AnimPos && !entry.AnimSize && !entry.AnimAlpha)
                        continue;
                    var remaining = (int)(entry.FinishAtMs - now);
                    if (ReducedMotion || remaining <= 16)
                    {
                        if (entry.AnimPos) SetPos(entry.View, entry.TargetX, entry.TargetY);
                        if (entry.AnimSize) SetSize(entry.View, entry.TargetW, entry.TargetH);
                        ApplyCropTarget(entry);
                        if (entry.AnimAlpha) entry.View.Opacity = entry.TargetAlpha;
                        if (entry.CornerOverlay != null)
                        {
                            if (entry.AnimPos) SetPos(entry.CornerOverlay, entry.TargetX, entry.TargetY);
                            if (entry.AnimSize) SetSize(entry.CornerOverlay, entry.TargetW, entry.TargetH);
                            if (entry.AnimAlpha) entry.CornerOverlay.Opacity = entry.TargetAlpha;
                        }
                        entry.AnimPos = entry.AnimSize = entry.AnimAlpha = false;
                        entry.FinishAtMs = 0;
                        if (entry.TargetAlpha <= 0.001f)
                            SetVisible(entry, false);
                    }
                    else
                    {
                        var b = EnsureBatch(remaining);
                        if (entry.AnimPos) AnimPos(b, entry.View, entry.TargetX, entry.TargetY, remaining);
                        if (entry.AnimSize) AnimSize(b, entry.View, entry.TargetW, entry.TargetH, remaining);
                        ApplyCropTarget(entry, b, remaining);
                        if (entry.AnimAlpha)
                        {
                            var fadeCurve = entry.TargetAlpha <= 0.001f ? FadeOutCurve : FadeInCurve;
                            b.AnimateTo(entry.View, "Opacity", entry.TargetAlpha, 0, remaining, fadeCurve);
                            if (entry.TargetAlpha <= 0.001f)
                                hideOnBatchEnd.Add(entry);
                        }
                        if (entry.CornerOverlay != null && entry.Loaded == true && !entry.ResourcePending
                            && entry.Node?.CornerMask != null && entry.Node.EffectiveRadius > 0)
                        {
                            if (entry.AnimPos) AnimPos(b, entry.CornerOverlay, entry.TargetX, entry.TargetY, remaining);
                            if (entry.AnimSize) AnimSize(b, entry.CornerOverlay, entry.TargetW, entry.TargetH, remaining);
                            if (entry.AnimAlpha)
                            {
                                var fadeCurve = entry.TargetAlpha <= 0.001f ? FadeOutCurve : FadeInCurve;
                                b.AnimateTo(entry.CornerOverlay, "Opacity", entry.TargetAlpha, 0, remaining, fadeCurve);
                            }
                        }
                        RecordAnimated(entry);
                    }
                }
                prevAnimEntries.Clear();
            }

            if (batchHasNewAnim)
            {
                batchGeneration++;
                batchAnim.Duration = Math.Max(1, batchDuration);
                // Double-buffer pendingPark/pendingHide lists (zero .ToArray() allocations).
                var tmpPark = pendingParkList;
                pendingParkList = exitingEntries;
                exitingEntries = tmpPark;
                exitingEntries.Clear();

                var tmpHide = pendingHideList;
                pendingHideList = hideOnBatchEnd;
                hideOnBatchEnd = tmpHide;
                hideOnBatchEnd.Clear();

                batchRunning = true;
                batchFinishAtMs = now + batchDuration;
                batchAnim.Play();
            }

            FlushDeferredHeroLoad();
        }

        private void CancelAllBatchForDispose()
        {
            batchRunning = false;
            batchFinishAtMs = 0;
            batchGeneration++;
            activeAnimEntries.Clear();
            prevAnimEntries.Clear();
            exitingEntries.Clear();
            pendingParkList.Clear();
            hideOnBatchEnd.Clear();
            pendingHideList.Clear();
            try { batchAnim.Stop(Animation.EndActions.Cancel); } catch (Exception) { }
            try { batchAnim.Clear(); } catch (Exception) { }
            batchDirty = false;
        }

        private static bool FullScreen(UiNode n) => n.X <= 0 && n.Y <= 0 && n.W >= UiFrame.Width && n.H >= UiFrame.Height;

        private static ViewRole RoleFor(UiNode node)
        {
            switch (node.Kind)
            {
                case UiNodeKind.Box:
                    return !TvUiDevFlags.PlainBoxes && node.EffectiveRadius > 0 ? ViewRole.RoundedBox : ViewRole.Box;
                case UiNodeKind.Gradient:
                    return ViewRole.Gradient;
                case UiNodeKind.Image:
                    return ViewRole.Image;
                default:
                    return ViewRole.Text;
            }
        }

        private void Place(UiNode node, HashSet<string> seen, List<string> order, bool screenChanged, long now)
        {
            if (node.Key == null || !seen.Add(node.Key))
                return;
            if (node.Kind == UiNodeKind.Gradient && TvUiDevFlags.SkipGradients)
                return;

            var role = RoleFor(node);
            order.Add(node.Key);
            var isNew = false;

            if (!entries.TryGetValue(node.Key, out var entry) || entry.Role != role
                || (role == ViewRole.Image && NuiPicture.Replace(entry.ImageUrl, node.ImageUrl)))
            {
                if (entry != null)
                {
                    if ((entry.AnimPos || entry.AnimSize || entry.AnimAlpha) && batchRunning && !batchCancelledThisPaint)
                        CancelRunningBatchForPaint();
                    DestroyView(entry);
                    entries.Remove(node.Key);
                }
                entry = Unpark(node.Key, role, node.ImageUrl);
                if (entry == null)
                {
                    entry = new Entry { Key = node.Key, Role = role, View = CreateView(role) };
                    // NUI views start visible. Match the managed flag before attaching an
                    // empty image, otherwise it can sample a neighbour's texture on Mali.
                    if (role == ViewRole.Image) entry.View.Hide();
                    HookResourceReady(entry);
                    StageAdd(entry.View);
                    counters.Created++;
                }
                entries[node.Key] = entry;
                isNew = true;
            }
            else if (entry.Exiting)
            {
                entry.Exiting = false;
                entry.Fresh = true;   // exiting entries left lastOrder; ensure Restack places it cleanly
            }

            // Trailer opacity callbacks repaint the same frame. Only the cover nodes are cloned
            // with a new alpha. Leave the rest of the page and its animations alone.
            if (!isNew && !screenChanged && !entry.Fresh && ReferenceEquals(entry.Applied, node))
                return;
            Update(entry, node, isNew, screenChanged, now);
        }

        private void PlaceHole(UiNode trailer, HashSet<string> seen, List<string> order)
        {
            if (!seen.Add(HoleKey))
                return;
            order.Add(HoleKey);
            if (!entries.TryGetValue(HoleKey, out var entry))
            {
                var hole = MakeBaseView(trailer.X, trailer.Y, trailer.W, trailer.H);
                AttachTransparentHoleRenderer(hole);
                StageAdd(hole);
                entry = new Entry
                {
                    Key = HoleKey, Role = ViewRole.Hole, View = hole, Visible = true,
                    TargetX = trailer.X, TargetY = trailer.Y, TargetW = trailer.W, TargetH = trailer.H,
                };
                entries[HoleKey] = entry;
                counters.Created++;
            }
            else
            {
                if (Math.Abs(entry.TargetX - trailer.X) > 0.5f || Math.Abs(entry.TargetY - trailer.Y) > 0.5f)
                {
                    SetPos(entry.View, trailer.X, trailer.Y);
                    entry.TargetX = trailer.X; entry.TargetY = trailer.Y;
                }
                if (Math.Abs(entry.TargetW - trailer.W) > 0.5f || Math.Abs(entry.TargetH - trailer.H) > 0.5f)
                {
                    SetSize(entry.View, trailer.W, trailer.H);
                    entry.TargetW = trailer.W; entry.TargetH = trailer.H;
                }
                SetVisible(entry, true);
            }
        }

        private static Geometry holeGeometry;
        private static Shader holeShader;

        /// Attaches a BlendMode=OFF OpenGL ES quad shader writing vec4(0,0,0,0), which replaces the framebuffer
        /// pixels (COPY op) so the hardware video plane underneath shows through at the card trailer rect.
        private void AttachTransparentHoleRenderer(View view)
        {
            try
            {
                if (holeGeometry == null)
                {
                    using (var format = new PropertyMap())
                    using (var typeVal = new PropertyValue((int)PropertyType.Vector2))
                    {
                        format.Add("aPosition", typeVal);
                        var buffer = new PropertyBuffer(format);
                        var verts = new float[] { -0.5f, -0.5f, 0.5f, -0.5f, -0.5f, 0.5f, 0.5f, 0.5f };
                        var handle = GCHandle.Alloc(verts, GCHandleType.Pinned);
                        try { buffer.SetData(handle.AddrOfPinnedObject(), 4); }
                        finally { handle.Free(); }
                        holeGeometry = new Geometry();
                        holeGeometry.AddVertexBuffer(buffer);
                        holeGeometry.SetType(Geometry.Type.TRIANGLE_STRIP);
                    }
                }
                if (holeShader == null)
                {
                    const string vert =
                        "attribute mediump vec2 aPosition;\n" +
                        "uniform mediump mat4 uMvpMatrix;\n" +
                        "uniform mediump vec3 uSize;\n" +
                        "void main() {\n" +
                        "  gl_Position = uMvpMatrix * vec4(aPosition * uSize.xy, 0.0, 1.0);\n" +
                        "}\n";
                    const string frag =
                        "void main() {\n" +
                        "  gl_FragColor = vec4(0.0, 0.0, 0.0, 0.0);\n" +
                        "}\n";
                    holeShader = new Shader(vert, frag, Shader.Hint.Value.OUTPUT_IS_TRANSPARENT);
                }
                using (var renderer = new Renderer(holeGeometry, holeShader) { BlendMode = 0 })   // BlendMode.Off = COPY
                    view.AddRenderer(renderer);
            }
            catch (Exception error)
            {
                Ru7100Probe.Program.Trace("nui: hole renderer fallback: " + error.Message);
                view.BackgroundColor = colorTransparent;
            }
        }

        private static View CreateView(ViewRole role)
        {
            View v;
            switch (role)
            {
                case ViewRole.Image:
                    v = new ImageView();
                    break;
                case ViewRole.Text:
                    v = new TextLabel
                    {
                        MatchSystemLanguageDirection = false,
                        EnableMarkup = false,
                    };
                    break;
                default:
                    v = new View();
                    break;
            }
            v.ParentOrigin = ParentOrigin.TopLeft;
            v.PivotPoint = PivotPoint.TopLeft;
            v.PositionUsesPivotPoint = true;
            return v;
        }

        private static View MakeBaseView(int x, int y, int w, int h)
        {
            var v = new View
            {
                ParentOrigin = ParentOrigin.TopLeft,
                PivotPoint = PivotPoint.TopLeft,
                PositionUsesPivotPoint = true,
            };
            SetPos(v, x, y);
            SetSize(v, w, h);
            return v;
        }

        private static void SetPos(View v, float x, float y)
        {
            using (var p = new Position(x, y, 0))
                v.Position = p;
        }

        private static void SetSize(View v, float w, float h)
        {
            using (var s = new Size(w, h, 0))
                v.Size = s;
        }

        private static void AnimPos(Animation a, View v, float x, float y, int ms)
        {
            using (var p = new Position(x, y, 0))
                a.AnimateTo(v, "Position", p, 0, ms, MoveCurve);
        }

        private static void AnimSize(Animation a, View v, float w, float h, int ms)
        {
            using (var s = new Size(w, h, 0))
                a.AnimateTo(v, "Size", s, 0, ms, MoveCurve);
        }

        // The crop height follows height/width, not a linear blend of the two endpoint
        // crops. Sample that ratio once and let DALi run it on the same curve as Size.
        private static void AnimatePosterCrop(Animation batch, Entry entry, UiNode from, UiNode to, int ms)
        {
            using (var frames = new KeyFrames())
            {
                for (var i = 0; i <= 8; i++)
                {
                    var t = i / 8f;
                    var w = (int)Math.Round(from.W + (to.W - from.W) * t);
                    var h = (int)Math.Round(from.H + (to.H - from.H) * t);
                    ComputeCoverArea(entry.ImageW, entry.ImageH, w, h, to.CropX,
                        from.CropY + (to.CropY - from.CropY) * t, out var x, out var y, out var cw, out var ch);
                    using (var area = new Vector4(x, y, cw, ch))
                        frames.Add(t, area);
                }
                batch.AnimateBetween(entry.View, "PixelArea", frames, 0, ms, Animation.Interpolation.Linear, MoveCurve);
            }
            entry.AnimCrop = true;
        }

        private static void ApplyCropTarget(Entry entry, Animation resume = null, int ms = 0)
        {
            if (!entry.AnimCrop) return;
            using (var area = new Vector4(entry.AreaX, entry.AreaY, entry.AreaW, entry.AreaH))
            {
                if (resume != null)
                    resume.AnimateTo(entry.View, "PixelArea", area, 0, ms, MoveCurve);
                else
                {
                    ((ImageView)entry.View).PixelArea = area;
                    entry.AnimCrop = false;
                }
            }
        }

        private void SetCornerOverlayVisible(Entry entry, bool visible)
        {
            if (entry.CornerOverlay == null || entry.CornerOverlayVisible == visible)
                return;
            entry.CornerOverlayVisible = visible;
            if (visible)
                entry.CornerOverlay.Show();
            else
                entry.CornerOverlay.Hide();
        }

        private void SetVisible(Entry entry, bool visible)
        {
            if (entry.Visible != visible)
            {
                entry.Visible = visible;
                if (visible)
                    entry.View.Show();
                else
                    entry.View.Hide();
            }
            if (entry.CornerOverlay != null)
            {
                var showOverlay = visible && entry.Loaded == true && !entry.ResourcePending
                    && entry.Node?.CornerMask != null && entry.Node.EffectiveRadius > 0;
                SetCornerOverlayVisible(entry, showOverlay);
            }
        }

        private void Update(Entry entry, UiNode node, bool isNew, bool screenChanged, long now)
        {
            var last = entry.Applied;
            var first = last == null;
            entry.Node = node;
            // Clear occlusion if a fallback box (like a popped card's :ph panel) grew or changed fill.
            if (entry.Occluded && !first && (last.W != node.W || last.H != node.H || last.Fill != node.Fill))
                entry.Occluded = false;

            // 1. Update visual content (instant, never animated).
            var contentChanged = false;
            var revealReady = false;
            switch (entry.Role)
            {
                case ViewRole.Box:
                    if (first || last.Fill != node.Fill)
                    {
                        entry.View.BackgroundColor = ParseColor(node.Fill);
                        contentChanged = true;
                    }
                    break;

                case ViewRole.RoundedBox:
                    {
                        var r = node.EffectiveRadius;
                        if (first || last.Fill != node.Fill || last.EffectiveRadius != r)
                        {
                            var c = ParseCachedColor(node.Fill);
                            if (c.A <= 0.001f)
                            {
                                entry.View.BackgroundColor = colorTransparent;
                                entry.LocalPath = null;
                            }
                            else
                            {
                                var path = assets.RoundedRect(r);
                                entry.View.Background = GetRoundedBoxMap(path, r, node.Fill, c);
                                entry.LocalPath = path;
                            }
                            contentChanged = true;
                        }
                    }
                    break;

                case ViewRole.Gradient:
                    if (first || last.Fill != node.Fill || last.Color != node.Color || last.Vertical != node.Vertical)
                    {
                        ApplyGradient(entry.View, node);
                        contentChanged = true;
                    }
                    break;

                case ViewRole.Image:
                    contentChanged = UpdateImage(entry, node, first, last, out revealReady);
                    break;

                case ViewRole.Text:
                    contentChanged = UpdateText(entry, node, first, last);
                    break;
            }

            // 2. Geometry & opacity transitions — batched into ONE DALi GPU Animation per Paint().
            var tx = (float)node.X;
            var ty = (float)node.Y;
            var tw = (float)Math.Max(0, node.W);
            var th = (float)Math.Max(0, node.H);
            var targetAlpha = (float)Clamp01(node.Opacity);

            if (entry.Role == ViewRole.Image && node.Contain && entry.ImageW > 0 && entry.ImageH > 0)
            {
                var fit = ImageTrim.Fit(node.X, node.Y, node.W, node.H, entry.ImageW, entry.ImageH, entry.Opaque, node.AnchorBottom, node.AnchorRight);
                tx = fit.X; ty = fit.Y; tw = Math.Max(0, fit.W); th = Math.Max(0, fit.H);
            }
            else if (entry.Role == ViewRole.Text && !UiRichText.Has(node) && node.Fill != null && entry.ImageW > 0 && entry.ImageH > 0)
            {
                tw = Math.Min(node.W, entry.ImageW);
                th = Math.Min(node.H, entry.ImageH);
                tx = node.Align == UiAlign.Center ? node.X + (node.W - tw) / 2f
                    : node.Align == UiAlign.End ? node.X + node.W - tw
                    : node.X;
                ty = node.Y + Math.Max(0, node.H - th);
            }

            if (isNew || first || screenChanged)
            {
                var enter = screenChanged ? UiEnter.SlideLeft : node.Enter;
                var duration = ReducedMotion ? 0 : screenChanged ? ScreenTransitionMs : node.EnterMs;
                float sx = tx, sy = ty, sw = tw, sh = th, sa = 0f;
                switch (enter)
                {
                    case UiEnter.None:
                        sa = targetAlpha;
                        duration = 0;
                        break;
                    case UiEnter.SlideUp:
                        sy = ty + 30f;
                        break;
                    case UiEnter.SlideLeft:
                        sx = tx + ScreenSlidePx;
                        break;
                    case UiEnter.Grow:
                        sx = tx + tw * 0.04f;
                        sy = ty + th * 0.04f;
                        sw = tw * 0.92f;
                        sh = th * 0.92f;
                        break;
                }

                // Skip animating invisible nodes (e.g. unfocused Opacity=0 captions or occluded fallbacks).
                // Keep ResourcePending remote images shown at Opacity=0 so DALi always decodes & fires ResourceReady.
                var visible = !entry.Occluded && ShouldBeVisible(entry, node, targetAlpha);
                if (!visible)
                {
                    SetPos(entry.View, tx, ty);
                    SetSize(entry.View, tw, th);
                    entry.View.Opacity = entry.ResourcePending ? 0f : targetAlpha;
                    if (!entry.ResourcePending)
                        SetVisible(entry, false);
                    entry.TargetX = tx; entry.TargetY = ty; entry.TargetW = tw; entry.TargetH = th; entry.TargetAlpha = targetAlpha;
                    entry.AnimPos = entry.AnimSize = entry.AnimAlpha = false;
                    entry.FinishAtMs = 0;
                    if (entry.CornerOverlay != null)
                    {
                        SetPos(entry.CornerOverlay, tx, ty);
                        SetSize(entry.CornerOverlay, tw, th);
                        entry.CornerOverlay.Opacity = targetAlpha;
                    }
                }
                else
                {
                    var posDiff = sx != tx || sy != ty;
                    var sizeDiff = entry.Role != ViewRole.Text && (sw != tw || sh != th);
                    var alphaDiff = Math.Abs(sa - targetAlpha) > 0.001f && !(entry.Key == activeHeroBgKey && !screenChanged);

                    entry.TargetX = tx; entry.TargetY = ty; entry.TargetW = tw; entry.TargetH = th; entry.TargetAlpha = targetAlpha;
                    if (duration > 0 && (posDiff || sizeDiff || alphaDiff))
                    {
                        // TextLabel size is never animated (avoids 60Hz HarfBuzz re-layout): set final size once.
                        var initW = entry.Role == ViewRole.Text ? tw : sw;
                        var initH = entry.Role == ViewRole.Text ? th : sh;
                        SetPos(entry.View, sx, sy);
                        SetSize(entry.View, initW, initH);
                        entry.View.Opacity = sa;
                        SetVisible(entry, true);

                        var b = EnsureBatch(duration);
                        if (posDiff) AnimPos(b, entry.View, tx, ty, duration);
                        if (sizeDiff) AnimSize(b, entry.View, tw, th, duration);
                        if (alphaDiff) b.AnimateTo(entry.View, "Opacity", targetAlpha, 0, duration, sa < targetAlpha ? FadeInCurve : FadeOutCurve);
                        entry.AnimPos = posDiff;
                        entry.AnimSize = sizeDiff;
                        entry.AnimAlpha = alphaDiff;
                        entry.FinishAtMs = now + duration;
                        RecordAnimated(entry);
                        counters.Animated++;
                        if (entry.CornerOverlay != null)
                        {
                            SetPos(entry.CornerOverlay, sx, sy);
                            SetSize(entry.CornerOverlay, sw, sh);
                            entry.CornerOverlay.Opacity = sa;
                            if (posDiff) AnimPos(b, entry.CornerOverlay, tx, ty, duration);
                            if (sizeDiff) AnimSize(b, entry.CornerOverlay, tw, th, duration);
                            if (alphaDiff) b.AnimateTo(entry.CornerOverlay, "Opacity", targetAlpha, 0, duration, sa < targetAlpha ? FadeInCurve : FadeOutCurve);
                        }
                    }
                    else
                    {
                        // Single native write when duration == 0 / UiEnter.None (no redundant set).
                        SetPos(entry.View, tx, ty);
                        SetSize(entry.View, tw, th);
                        entry.View.Opacity = targetAlpha;
                        SetVisible(entry, true);
                        entry.AnimPos = entry.AnimSize = entry.AnimAlpha = false;
                        entry.FinishAtMs = 0;
                        if (entry.CornerOverlay != null)
                        {
                            SetPos(entry.CornerOverlay, tx, ty);
                            SetSize(entry.CornerOverlay, tw, th);
                            entry.CornerOverlay.Opacity = targetAlpha;
                        }
                    }
                }
            }
            else
            {
                var posChanged = Math.Abs(entry.TargetX - tx) > 0.5f || Math.Abs(entry.TargetY - ty) > 0.5f;
                var sizeChanged = Math.Abs(entry.TargetW - tw) > 0.5f || Math.Abs(entry.TargetH - th) > 0.5f;
                var alphaChanged = Math.Abs(entry.TargetAlpha - targetAlpha) > 0.002f;
                var anyChange = posChanged || sizeChanged || alphaChanged;

                var wantsVisible = !entry.Occluded && ShouldBeVisible(entry, node, targetAlpha);
                var visibilityChanged = !entry.ResourcePending && wantsVisible != entry.Visible;
                if (anyChange || visibilityChanged)
                {
                    var duration = ReducedMotion ? 0 : node.MoveMs;

                    if (entry.ResourcePending)
                    {
                        // Decoding in progress: keep shown at Opacity=0 so DALi completes upload, update geometry only.
                        if ((entry.AnimPos || entry.AnimSize || entry.AnimAlpha) && batchRunning && !batchCancelledThisPaint)
                            CancelRunningBatchForPaint();
                        if (posChanged) SetPos(entry.View, tx, ty);
                        if (sizeChanged) SetSize(entry.View, tw, th);
                        entry.View.Opacity = 0f;
                        entry.TargetX = tx; entry.TargetY = ty; entry.TargetW = tw; entry.TargetH = th; entry.TargetAlpha = targetAlpha;
                        entry.AnimPos = entry.AnimSize = entry.AnimAlpha = false;
                        entry.FinishAtMs = 0;
                        entry.AnimPaintId = paintSerial;
                    }
                    else if (!wantsVisible && !entry.Visible && !TracksRowMotion(node))
                    {
                        // Already hidden and stays hidden (e.g. occluded :ph/:alt or Opacity=0 caption): jump cleanly with zero GPU animation.
                        if ((entry.AnimPos || entry.AnimSize || entry.AnimAlpha) && batchRunning && !batchCancelledThisPaint)
                            CancelRunningBatchForPaint();
                        if (posChanged) SetPos(entry.View, tx, ty);
                        if (sizeChanged) SetSize(entry.View, tw, th);
                        if (alphaChanged) entry.View.Opacity = targetAlpha;
                        // The corner overlay jumps with its image: otherwise it is shown later at the stale place (a reveal
                        // without a move does not touch its geometry) or glides from there while the image glides from here.
                        if (entry.CornerOverlay != null)
                        {
                            if (posChanged) SetPos(entry.CornerOverlay, tx, ty);
                            if (sizeChanged) SetSize(entry.CornerOverlay, tw, th);
                            if (alphaChanged) entry.CornerOverlay.Opacity = targetAlpha;
                        }
                        entry.TargetX = tx; entry.TargetY = ty; entry.TargetW = tw; entry.TargetH = th; entry.TargetAlpha = targetAlpha;
                        entry.AnimPos = entry.AnimSize = entry.AnimAlpha = false;
                        entry.FinishAtMs = 0;
                        entry.AnimPaintId = paintSerial;
                    }
                    else if (duration > 0)
                    {
                        var inBatch = batchRunning || batchCancelledThisPaint;
                        var wasAnimating = entry.FinishAtMs > now && inBatch;
                        var expiredAnim = entry.FinishAtMs <= now && inBatch && (entry.AnimPos || entry.AnimSize || entry.AnimAlpha);
                        var animPos = posChanged || (wasAnimating && entry.AnimPos);
                        var animSize = entry.Role != ViewRole.Text && (sizeChanged || (wasAnimating && entry.AnimSize));
                        var animAlpha = (alphaChanged || (wasAnimating && entry.AnimAlpha)) && !(entry.Key == activeHeroBgKey && heroFadeRunning);

                        if (wantsVisible)
                            SetVisible(entry, true);
                        else if (targetAlpha <= 0.001f && animAlpha)
                            hideOnBatchEnd.Add(entry);
                        else
                            SetVisible(entry, false);

                        if (entry.Role == ViewRole.Text && sizeChanged)
                            SetSize(entry.View, tw, th);

                        if (animPos || animSize || animAlpha)
                        {
                            var b = EnsureBatch(duration);
                            if (expiredAnim)
                            {
                                if (entry.AnimPos && !animPos) { SetPos(entry.View, tx, ty); if (entry.CornerOverlay != null) SetPos(entry.CornerOverlay, tx, ty); }
                                if (entry.AnimSize && !animSize) { SetSize(entry.View, tw, th); if (entry.CornerOverlay != null) SetSize(entry.CornerOverlay, tw, th); }
                                if (entry.AnimAlpha && !animAlpha && !(entry.Key == activeHeroBgKey && heroFadeRunning)) { entry.View.Opacity = targetAlpha; if (entry.CornerOverlay != null) entry.CornerOverlay.Opacity = targetAlpha; }
                            }
                            var fadeCurve = targetAlpha >= entry.TargetAlpha ? FadeInCurve : FadeOutCurve;
                            if (animPos) AnimPos(b, entry.View, tx, ty, duration);
                            if (animSize) AnimSize(b, entry.View, tw, th, duration);
                            if (animSize && entry.AnimCrop && !sizeChanged)
                                ApplyCropTarget(entry, b, duration);
                            if (animAlpha) b.AnimateTo(entry.View, "Opacity", targetAlpha, 0, duration, fadeCurve);
                            if (entry.CornerOverlay != null && entry.Loaded == true && !entry.ResourcePending && node.CornerMask != null && node.EffectiveRadius > 0)
                            {
                                if (animPos) AnimPos(b, entry.CornerOverlay, tx, ty, duration);
                                if (animSize) AnimSize(b, entry.CornerOverlay, tw, th, duration);
                                if (animAlpha) b.AnimateTo(entry.CornerOverlay, "Opacity", targetAlpha, 0, duration, fadeCurve);
                            }
                            entry.AnimPos = animPos;
                            entry.AnimSize = animSize;
                            entry.AnimAlpha = animAlpha;
                            entry.FinishAtMs = now + duration;
                            RecordAnimated(entry);
                            counters.Animated++;
                        }
                        else
                        {
                            if (expiredAnim)
                            {
                                if (batchRunning && !batchCancelledThisPaint)
                                    CancelRunningBatchForPaint();
                                if (entry.AnimPos) { SetPos(entry.View, tx, ty); if (entry.CornerOverlay != null) SetPos(entry.CornerOverlay, tx, ty); }
                                if (entry.AnimSize) { SetSize(entry.View, tw, th); if (entry.CornerOverlay != null) SetSize(entry.CornerOverlay, tw, th); }
                                if (entry.AnimAlpha && !(entry.Key == activeHeroBgKey && heroFadeRunning)) { entry.View.Opacity = targetAlpha; if (entry.CornerOverlay != null) entry.CornerOverlay.Opacity = targetAlpha; }
                            }
                            entry.AnimPos = entry.AnimSize = entry.AnimAlpha = false;
                            entry.FinishAtMs = 0;
                            entry.AnimPaintId = paintSerial;
                        }
                        entry.TargetX = tx; entry.TargetY = ty; entry.TargetW = tw; entry.TargetH = th; entry.TargetAlpha = targetAlpha;
                        counters.Updated++;
                    }
                    else
                    {
                        var wasAnimating = (entry.AnimPos || entry.AnimSize || entry.AnimAlpha) && (batchRunning || batchCancelledThisPaint);
                        if (wasAnimating && batchRunning && !batchCancelledThisPaint)
                            CancelRunningBatchForPaint();
                        if (posChanged || (wasAnimating && entry.AnimPos)) SetPos(entry.View, tx, ty);
                        if (sizeChanged || (wasAnimating && entry.AnimSize)) SetSize(entry.View, tw, th);
                        if (alphaChanged || (wasAnimating && entry.AnimAlpha)) entry.View.Opacity = targetAlpha;
                        if (entry.CornerOverlay != null)
                        {
                            if (posChanged || (wasAnimating && entry.AnimPos)) SetPos(entry.CornerOverlay, tx, ty);
                            if (sizeChanged || (wasAnimating && entry.AnimSize)) SetSize(entry.CornerOverlay, tw, th);
                            if (alphaChanged || (wasAnimating && entry.AnimAlpha)) entry.CornerOverlay.Opacity = targetAlpha;
                        }
                        entry.TargetX = tx; entry.TargetY = ty; entry.TargetW = tw; entry.TargetH = th; entry.TargetAlpha = targetAlpha;
                        entry.AnimPos = entry.AnimSize = entry.AnimAlpha = false;
                        entry.FinishAtMs = 0;
                        entry.AnimPaintId = paintSerial;
                        SetVisible(entry, wantsVisible);
                        counters.Updated++;
                    }
                }
                else if (contentChanged)
                {
                    counters.Updated++;
                }
            }

            if (revealReady)
            {
                FinishResourcePending(entry);
                if (!entry.Parked && !entry.Exiting && entry.View is ImageView readyImg)
                    RevealReadyImage(entry, readyImg);
            }
            // Occlude :ph and :alt under already-loaded :art/:poster entries (e.g. right after Unpark or pop-card shrink).
            else if (entry.Role == ViewRole.Image && entry.Loaded == true && !entry.ResourcePending && entry.Visible
                && (isNew || first || (last != null && (last.W != node.W || last.H != node.H))))
            {
                HideOccludedFallbacks(entry.Key);
            }

            if (entry.Role == ViewRole.Image && !node.Contain && !node.Stretch && entry.Loaded == true && entry.ImageW > 0 && entry.ImageH > 0)
            {
                if (first || last.W != node.W || last.H != node.H || last.CropX != node.CropX || last.CropY != node.CropY)
                {
                    ComputeCoverArea(entry.ImageW, entry.ImageH, node.W, node.H, node.CropX, node.CropY, out var px, out var py, out var vw, out var vh);
                    if (!entry.HasPixelArea
                        || Math.Abs(entry.AreaX - px) > 0.001f || Math.Abs(entry.AreaY - py) > 0.001f
                        || Math.Abs(entry.AreaW - vw) > 0.001f || Math.Abs(entry.AreaH - vh) > 0.001f)
                    {
                        entry.HasPixelArea = true;
                        entry.AreaX = px; entry.AreaY = py; entry.AreaW = vw; entry.AreaH = vh;
                        if (!first && entry.AnimSize && entry.AnimPaintId == paintSerial
                            && node.Key.EndsWith(":poster", StringComparison.Ordinal) && node.MoveMs > 0
                            && (last.W > last.H) != (node.W > node.H))
                        {
                            if (entry.AnimCrop)
                                ApplyCropTarget(entry, batchAnim, node.MoveMs);
                            else
                                AnimatePosterCrop(batchAnim, entry, last, node, node.MoveMs);
                        }
                        else
                        {
                            using (var area = new Vector4(px, py, vw, vh))
                                ((ImageView)entry.View).PixelArea = area;
                            entry.AnimCrop = false;
                        }
                    }
                }
            }

            if (entry.AnimCrop && !entry.AnimSize)
                ApplyCropTarget(entry);
            entry.Applied = node;
        }

        // A hidden ring or row heading can gain focus halfway through a scroll. Its origin
        // must be the live card position, not the previous key's final destination.
        private static bool TracksRowMotion(UiNode node) =>
            node.Key.StartsWith("row:", StringComparison.Ordinal) &&
            (node.Key.EndsWith(":ring", StringComparison.Ordinal) || node.Key.EndsWith(":title", StringComparison.Ordinal));

        private bool ShouldBeVisible(Entry entry, UiNode node, float targetAlpha)
        {
            if (targetAlpha <= 0.001f)
                return false;
            if (entry.Role == ViewRole.RoundedBox && ParseCachedColor(node.Fill).A <= 0.001f)
                return false;
            if (entry.Role == ViewRole.Image && (entry.Loaded != true || entry.ResourcePending) && NuiPicture.Remote(node.ImageUrl))
                return false;
            return true;
        }

        private PropertyMap GetOrCacheVisualMap(VisualKey key, Func<PropertyMap> build)
        {
            if (visualMapCache.TryGetValue(key, out var cached))
                return cached;
            if (visualMapCache.Count >= 256)
            {
                foreach (var old in visualMapCache.Values)
                    try { old.Dispose(); } catch (Exception) { }
                visualMapCache.Clear();
            }
            var map = build();
            visualMapCache[key] = map;
            return map;
        }

        private PropertyMap GetRoundedBoxMap(string path, int r, string fillHex, CachedColor c)
        {
            var key = new VisualKey(1, r, 0, path, fillHex);
            return GetOrCacheVisualMap(key, () =>
            {
                using (var border = new Rectangle(r, r, r, r))
                {
                    var nv = new NPatchVisual
                    {
                        URL = path,
                        Border = border,
                        MixColor = c.Native,
                        Opacity = c.A,
                    };
                    return nv.OutputVisualMap;
                }
            });
        }

        private PropertyMap GetCornerOverlayMap(int r, string cornerMask)
        {
            var key = new VisualKey(2, r, 0, null, cornerMask);
            return GetOrCacheVisualMap(key, () =>
            {
                var mc = ParseCachedColor(cornerMask);
                using (var border = new Rectangle(r, r, r, r))
                {
                    var nv = new NPatchVisual
                    {
                        URL = assets.CornerFrame(r),
                        Border = border,
                        BorderOnly = true,
                        MixColor = mc.Native,
                        Opacity = mc.A,
                    };
                    return nv.OutputVisualMap;
                }
            });
        }

        private PropertyMap GetShadowMap(int sr, int ss, string fillHex)
        {
            var key = new VisualKey(3, sr, ss, null, fillHex);
            return GetOrCacheVisualMap(key, () =>
            {
                var path = assets.Shadow(sr, ss);
                var b = sr + ss;
                var hasFill = fillHex != null;
                var c = hasFill ? ParseCachedColor(fillHex) : new CachedColor { R = 1f, G = 1f, B = 1f, A = 1f, Native = colorWhite };
                using (var border = new Rectangle(b, b, b, b))
                {
                    var nv = new NPatchVisual
                    {
                        URL = path,
                        Border = border,
                        MixColor = c.Native,
                        Opacity = c.A,
                    };
                    return nv.OutputVisualMap;
                }
            });
        }

        private PropertyMap GetGlyphMap(string glyph, string fillHex)
        {
            var key = new VisualKey(4, 0, 0, glyph, fillHex);
            return GetOrCacheVisualMap(key, () =>
            {
                var path = assets.Glyph(glyph);
                var hasFill = fillHex != null;
                var c = hasFill ? ParseCachedColor(fillHex) : new CachedColor { R = 1f, G = 1f, B = 1f, A = 1f, Native = colorWhite };
                var vis = new ImageVisual
                {
                    URL = path,
                    Atlasing = false,
                    SynchronousLoading = true,
                    LoadPolicy = LoadPolicyType.Immediate,
                    MixColor = c.Native,
                    Opacity = c.A,
                };
                return vis.OutputVisualMap;
            });
        }

        /// Stretched 1x256 / 256x1 alpha ramp PNG (Atlasing=false, SynchronousLoading=true): seamless fade to 0 alpha
        /// at box edges (avoids the faint edge seam DALi's GradientVisual produces on Tizen 5.0 TVs).
        private void ApplyGradient(View view, UiNode node)
        {
            var key = new VisualKey(5, node.Vertical ? 1 : 0, 0, node.Fill, node.Color);
            view.Background = GetOrCacheVisualMap(key, () =>
            {
                var from = ParseCachedColor(node.Fill);
                var to = ParseCachedColor(node.Color);
                var descending = from.A > to.A;
                var rgb = from.A >= to.A ? from : to;
                var maxAlpha = Math.Max(from.A, to.A);
                using (var mix = new Color(rgb.R, rgb.G, rgb.B, maxAlpha))
                {
                    var vis = new ImageVisual
                    {
                        URL = assets.Ramp(node.Vertical, descending),
                        Atlasing = false,
                        SynchronousLoading = true,
                        LoadPolicy = LoadPolicyType.Immediate,
                        MixColor = mix,
                        Opacity = maxAlpha,
                    };
                    return vis.OutputVisualMap;
                }
            });
        }

        private PropertyMap GetStrokeMap(string strokeHex)
        {
            if (strokeMapCache.TryGetValue(strokeHex, out var cached))
                return cached;
            if (strokeMapCache.Count >= 32)
            {
                foreach (var old in strokeMapCache.Values)
                    try { old.Dispose(); } catch (Exception) { }
                strokeMapCache.Clear();
            }
            var outline = new PropertyMap();
            using (var vc = new PropertyValue(ParseColor(strokeHex)))
                outline.Add("color", vc);
            using (var vw = new PropertyValue(4.0f))
                outline.Add("width", vw);
            strokeMapCache[strokeHex] = outline;
            return outline;
        }

        private bool UpdateImage(Entry entry, UiNode node, bool first, UiNode last, out bool revealReady)
        {
            revealReady = false;
            var img = (ImageView)entry.View;
            var sourceChanged = first || entry.ImageUrl != node.ImageUrl;
            var tintChanged = first || last.Fill != node.Fill;

            if (sourceChanged || (tintChanged && (UiGlyphs.IsGlyph(node.ImageUrl, out _) || UiGlyphs.IsShadow(node.ImageUrl, out _, out _))))
            {
                FinishResourcePending(entry);
                entry.AwaitingTexture = false;
                entry.ImageUrl = node.ImageUrl;

                if (UiGlyphs.IsGlyph(node.ImageUrl, out var glyph))
                {
                    entry.LocalPath = assets.Glyph(glyph);
                    img.ImageMap = GetGlyphMap(glyph, node.Fill);
                    entry.Loaded = true;
                }
                else if (UiGlyphs.IsShadow(node.ImageUrl, out var sr, out var ss))
                {
                    entry.LocalPath = assets.Shadow(sr, ss);
                    img.ImageMap = GetShadowMap(sr, ss, node.Fill);
                    entry.Loaded = true;
                }
                else if (node.ImageUrl != null && node.ImageUrl.StartsWith("file://", StringComparison.Ordinal))
                {
                    entry.ImageW = entry.ImageH = 0;
                    entry.Opaque = null;
                    entry.HasPixelArea = entry.AnimCrop = false;
                    var path = node.ImageUrl.Substring(7);
                    entry.LocalPath = path;
                    ApplyLocalImage(entry, img, path, node, waitResourceReady: false);
                    entry.Loaded = true;
                }
                else
                {
                    entry.ImageW = entry.ImageH = 0;
                    entry.Opaque = null;
                    entry.HasPixelArea = entry.AnimCrop = false;
                    entry.Loaded = null;
                    SetVisible(entry, false);

                    // During rapid navigation, defer 1080p hero:bg:* downloads/GPU uploads until focus rests
                    // (heldHeroBg remains displayed underneath with zero blank flash).
                    if (node.Key != null && node.Key.StartsWith("hero:bg:", StringComparison.Ordinal)
                        && IsRapidNavigating != null && IsRapidNavigating())
                    {
                        deferredHeroEntry = entry;
                        deferredHeroNode = node;
                        deferredHeroUrl = node.ImageUrl;
                    }
                    else
                    {
                        if (deferredHeroEntry == entry)
                        {
                            deferredHeroEntry = null;
                            deferredHeroNode = null;
                            deferredHeroUrl = null;
                        }
                        revealReady = LoadRemoteImage(entry, img, node, node.ImageUrl, deferReveal: true);
                    }
                }
            }

            // Single hollow 9-patch corner overlay for rounded card images (1 object instead of 4).
            var r = !TvUiDevFlags.SkipGradients && !TvUiDevFlags.PlainBoxes && node.CornerMask != null ? node.EffectiveRadius : 0;
            if (r > 0)
            {
                if (entry.CornerOverlay == null)
                {
                    entry.CornerOverlay = MakeBaseView(node.X, node.Y, node.W, node.H);
                    entry.CornerOverlay.Hide();
                    entry.CornerOverlayVisible = false;
                    StageAdd(entry.CornerOverlay);
                    entry.OverlayFresh = true;
                }
                if (entry.CornerRadius != r || entry.CornerColor != node.CornerMask)
                {
                    entry.CornerRadius = r;
                    entry.CornerColor = node.CornerMask;
                    entry.CornerOverlay.Background = GetCornerOverlayMap(r, node.CornerMask);
                }
                SetCornerOverlayVisible(entry, entry.Loaded == true && !entry.ResourcePending && entry.Visible);
            }
            else if (entry.CornerOverlay != null)
            {
                SetCornerOverlayVisible(entry, false);
            }

            return sourceChanged || tintChanged;
        }

        private void HookResourceReady(Entry entry)
        {
            if (entry.Role != ViewRole.Image || !(entry.View is ImageView img))
                return;
            EventHandler<ImageView.ResourceReadyEventArgs> handler = (s, e) =>
            {
                // A timeout releases the launch counter, but a late texture can still become ready.
                if (!entry.AwaitingTexture || lifetime.IsCancellationRequested || entry.Parked || entry.Exiting)
                    return;
                // NEVER show an ImageView whose texture did not reach Ready (showing an unready ImageView on
                // Tizen 5.0 Mali samples whatever texture was last bound on GL unit 0!).
                if (img.LoadingStatus != ImageView.LoadingStatusType.Ready)
                {
                    SetVisible(entry, false);
                    return;
                }
                FinishResourcePending(entry);
                RevealReadyImage(entry, img);
            };
            entry.ResourceReadyHandler = handler;
            img.ResourceReady += handler;
        }

        private void RevealReadyImage(Entry entry, ImageView img)
        {
            // Only a Ready texture may be shown or reused from the parked views. A cache hit
            // means the file is local, not that DALi has finished uploading it.
            entry.AwaitingTexture = false;
            entry.Loaded = true;
            var current = entry.Node;
            if (current == null || entry.TargetAlpha <= 0.001f)
            {
                SetVisible(entry, false);
                return;
            }
            if (entry.Key == activeHeroBgKey && heldHeroBg != null && heldHeroBg.Key != entry.Key)
            {
                StartHeroCrossfade(entry, img);
                return;
            }
            img.Opacity = entry.TargetAlpha;
            SetVisible(entry, true);
            if (entry.CornerOverlay != null && current.CornerMask != null && current.EffectiveRadius > 0)
            {
                SetPos(entry.CornerOverlay, entry.TargetX, entry.TargetY);
                SetSize(entry.CornerOverlay, entry.TargetW, entry.TargetH);
                entry.CornerOverlay.Opacity = entry.TargetAlpha;
                SetCornerOverlayVisible(entry, true);
            }
            HideOccludedFallbacks(entry.Key);
        }

        private void FinishResourcePending(Entry entry)
        {
            if (!entry.ResourcePending)
                return;
            entry.ResourcePending = false;
            entry.ResourceDeadlineMs = 0;
            if (entry.CountedPending)
            {
                entry.CountedPending = false;
                Interlocked.Decrement(ref pendingImages);
            }
        }

        private void ApplyLocalImage(Entry entry, ImageView img, string path, UiNode node, bool waitResourceReady, bool countPending = false)
        {
            var dims = waitResourceReady ? (W: entry.ImageW, H: entry.ImageH) : ReadDimensions(path);
            entry.ImageW = dims.W;
            entry.ImageH = dims.H;

            if (waitResourceReady && !entry.ResourcePending)
            {
                entry.ResourcePending = true;
                entry.ResourceDeadlineMs = clock.ElapsedMilliseconds + ResourceTimeoutMs;
                pendingResourceEntries.Add(entry);
                if (countPending)
                {
                    entry.CountedPending = true;
                    Interlocked.Increment(ref pendingImages);
                }
                entry.AwaitingTexture = true;
                // Keep the ImageView attached & shown at Opacity=0 while DALi decodes (hidden ImageViews on
                // Tizen 5.0 can defer texture upload and never fire ResourceReady).
                img.Opacity = 0f;
                if (!entry.Visible)
                {
                    entry.Visible = true;
                    img.Show();
                }
                SetCornerOverlayVisible(entry, false);
            }

            // Compute aspect-preserving decode resolution with ShrinkToFit so DALi never crops Contain logos
            // (ScaleToFill cropped wide logos down to their middle letter!) or double-crops Cover images.
            int decW = Math.Max(1, node.W);
            int decH = Math.Max(1, node.H);
            if (node.Contain)
            {
                decW = Math.Max(1, (int)Math.Round(entry.TargetW > 0 ? entry.TargetW : node.W));
                decH = Math.Max(1, (int)Math.Round(entry.TargetH > 0 ? entry.TargetH : node.H));
            }
            else if (!node.Stretch && dims.W > 0 && dims.H > 0)
            {
                var scale = Math.Min(1.0, Math.Max((double)node.W / dims.W, (double)node.H / dims.H));
                decW = Math.Max(1, (int)Math.Round(dims.W * scale));
                decH = Math.Max(1, (int)Math.Round(dims.H * scale));
            }

            var visual = new ImageVisual
            {
                URL = path,
                Atlasing = false,
                LoadPolicy = LoadPolicyType.Immediate,
                SynchronousLoading = !waitResourceReady,
                FittingMode = FittingModeType.ShrinkToFit,
                SamplingMode = SamplingModeType.BoxThenLinear,
                DesiredWidth = decW,
                DesiredHeight = decH,
            };
            Vector4 area = null;
            try
            {
                if (!node.Contain && !node.Stretch && dims.W > 0 && dims.H > 0)
                {
                    ComputeCoverArea(dims.W, dims.H, node.W, node.H, node.CropX, node.CropY, out var px, out var py, out var vw, out var vh);
                    area = new Vector4(px, py, vw, vh);
                    visual.PixelArea = area;
                    entry.HasPixelArea = true;
                    entry.AreaX = px; entry.AreaY = py; entry.AreaW = vw; entry.AreaH = vh;
                }
                else
                {
                    entry.HasPixelArea = entry.AnimCrop = false;
                }
                using (var map = visual.OutputVisualMap)
                    img.ImageMap = map;
            }
            finally
            {
                area?.Dispose();
            }
            counters.ImagesApplied++;
        }

        private static bool OnScreen(UiNode n) => n != null && n.Opacity > 0 && n.X < UiFrame.Width && n.X + n.W > 0 && n.Y < UiFrame.Height && n.Y + n.H > 0;

        private bool LoadRemoteImage(Entry entry, ImageView img, UiNode node, string url, bool deferReveal = false)
        {
            if (string.IsNullOrEmpty(url))
                return false;
            var trackPending = OnScreen(node);
            // First use of a disk-cached poster still requires reading its image header. Only take
            // the main-loop shortcut if both the path and dimensions are already in memory.
            if (!node.Contain && posters.TryGetCached(url, out var cachedPath, out var cachedBytes)
                && imageSizes.TryGetValue(cachedPath, out var cachedSize))
            {
                if (lifetime.IsCancellationRequested || entry.ImageUrl != url || entry.View == null)
                    return false;
                entry.LocalPath = cachedPath;
                entry.Opaque = null;
                entry.ImageW = cachedSize.W;
                entry.ImageH = cachedSize.H;
                ApplyLocalImage(entry, img, cachedPath, entry.Node ?? node, waitResourceReady: true, countPending: trackPending);
                TvUiDiagnostics.ImageLoaded(entry.Key, cachedPath, entry.ImageW, entry.ImageH, cachedBytes);
                if (!entry.Parked && img.LoadingStatus == ImageView.LoadingStatusType.Ready)
                {
                    if (deferReveal)
                        return true;
                    FinishResourcePending(entry);
                    RevealReadyImage(entry, img);
                }
                return false;
            }
            if (trackPending)
                Interlocked.Increment(ref pendingImages);
            posters.GetAsync(url, lifetime.Token).ContinueWith(done =>
            {
                var ignored = done.Exception;   // always observe faulted 404/network downloads
                var posted = false;
                try
                {
                    if (done.Status != TaskStatus.RanToCompletion || done.Result == null || entry.ImageUrl != url)
                        return;
                    var path = done.Result;
                    PixelRect? opaque = null;
                    if (node.Contain)
                    {
                        // Reuse the row's trimmed PNG, so transparent margins cannot spill
                        // across the progress bar and a preview needs no full-size decode.
                        var cardLogo = node.Key.Contains(":card-logo:") || (node.W <= ImageTrim.CardLogoW && node.H <= ImageTrim.CardLogoH);
                        var fitted = cardLogo ? FittedLogo(path) : null;
                        if (fitted != null)
                            path = fitted;
                        else
                            opaque = ImageTrim.OpaqueBounds(path);
                    }
                    var dims = ReadDimensions(path);
                    long bytes = -1;
                    try { bytes = new FileInfo(path).Length; } catch (Exception) { }
                    posted = true;
                    post(() =>
                    {
                        if (lifetime.IsCancellationRequested || entry.ImageUrl != url || entry.View == null)
                        {
                            if (trackPending) Interlocked.Decrement(ref pendingImages);
                            return;
                        }
                        entry.LocalPath = path;
                        entry.ImageW = dims.W;
                        entry.ImageH = dims.H;
                        entry.Opaque = opaque;
                        var current = entry.Node ?? node;
                        if (current.Contain && dims.W > 0 && dims.H > 0)
                        {
                            var fit = ImageTrim.Fit(current.X, current.Y, current.W, current.H, dims.W, dims.H, opaque, current.AnchorBottom, current.AnchorRight);
                            entry.TargetX = fit.X; entry.TargetY = fit.Y; entry.TargetW = Math.Max(0, fit.W); entry.TargetH = Math.Max(0, fit.H);
                            SetPos(img, entry.TargetX, entry.TargetY);
                            SetSize(img, entry.TargetW, entry.TargetH);
                        }
                        // Keep pendingImages non-zero until DALi's async loader finishes decoding (ResourceReady),
                        // so the launch intro waits until visible Home textures are actually ready on the GPU.
                        try
                        {
                            ApplyLocalImage(entry, img, path, current, waitResourceReady: true, countPending: trackPending);
                        }
                        finally
                        {
                            if (trackPending) Interlocked.Decrement(ref pendingImages);
                        }
                        // Show immediately if DALi already had the texture cached (Ready synchronously).
                        if (!entry.Parked && img.LoadingStatus == ImageView.LoadingStatusType.Ready)
                        {
                            FinishResourcePending(entry);
                            RevealReadyImage(entry, img);
                        }
                        TvUiDiagnostics.ImageLoaded(entry.Key, path, dims.W, dims.H, bytes);
                    });
                }
                catch (Exception)
                {
                }
                finally
                {
                    if (!posted)
                    {
                        if (trackPending)
                            Interlocked.Decrement(ref pendingImages);
                        if (entry.Key.StartsWith("hero:bg:", StringComparison.Ordinal))
                            post(() =>
                            {
                                if (activeHeroBgKey == entry.Key && entry.ImageUrl == url && entry.View != null)
                                    RetireHeldHeroBg();
                            });
                    }
                }
            }, TaskScheduler.Default);
            return false;
        }

        private void HideOccludedFallbacks(string key)
        {
            string prefix = null;
            if (key.EndsWith(":art", StringComparison.Ordinal))
                prefix = key.Substring(0, key.Length - 4);
            else if (key.EndsWith(":poster", StringComparison.Ordinal))
                prefix = key.Substring(0, key.Length - 7);
            if (prefix == null || !entries.TryGetValue(key, out var art))
                return;
            if (entries.TryGetValue(prefix + ":alt", out var alt))
            {
                alt.Occluded = true;
                SetVisible(alt, false);
            }
            // Only hide :ph when the art fully covers it — a popped card's :ph is taller than :art (it IS the bottom panel!).
            if (entries.TryGetValue(prefix + ":ph", out var ph)
                && !ph.AnimSize && !art.AnimSize
                && Math.Abs(ph.TargetW - art.TargetW) <= 2 && Math.Abs(ph.TargetH - art.TargetH) <= 2)
            {
                ph.Occluded = true;
                SetVisible(ph, false);
            }
        }

        private string FittedLogo(string path)
        {
            if (fittedLogos.TryGetValue(path, out var existing))
            {
                var known = existing.Value;
                if (known == null || File.Exists(known))
                    return known;
                fittedLogos.TryRemove(path, out _);
            }
            if (fittedLogos.Count > 2000)
                fittedLogos.Clear();
            var created = new Lazy<string>(() => ComputeFittedLogo(path), LazyThreadSafetyMode.ExecutionAndPublication);
            var winner = fittedLogos.GetOrAdd(path, created);
            return winner.Value;
        }

        private string ComputeFittedLogo(string path)
        {
            var fitted = ImageTrim.FittedCopy(path);
            if (fitted != null)
            {
                long bytes = 0;
                try { bytes = new FileInfo(fitted).Length; } catch (Exception) { }
                posters.AttachDerived(path, fitted, bytes);
            }
            return fitted;
        }

        private PropertyMap GetSubtitleOutlineMap(int fontSize)
        {
            if (subtitleOutlineCache.TryGetValue(fontSize, out var cached))
                return cached;
            if (subtitleOutlineCache.Count >= 16)
            {
                foreach (var old in subtitleOutlineCache.Values)
                    try { old.Dispose(); } catch (Exception) { }
                subtitleOutlineCache.Clear();
            }
            var outline = new PropertyMap();
            using (var vc = new PropertyValue(colorBlack))
                outline.Add("color", vc);
            using (var vw = new PropertyValue((float)Math.Max(2.0, Math.Min(4.5, fontSize * 0.065))))
                outline.Add("width", vw);
            subtitleOutlineCache[fontSize] = outline;
            return outline;
        }

        private bool UpdateText(Entry entry, UiNode node, bool first, UiNode last)
        {
            var isRich = UiRichText.Has(node);
            // Backed plain text (the subtitle cue) also depends on its box: the line clamp below and the backing pill's measured
            // size (entry.ImageW/ImageH) are computed for node.W x node.H. Plain wrapped text (a poster's :alt title growing
            // with focus) is left alone: re-setting it on every focus move costs the held-key path.
            var sameBox = first || isRich || node.Fill == null || (last.W == node.W && last.H == node.H);
            var textChanged = first || last.Text != node.Text || last.Rtl != node.Rtl || last.Wrap != node.Wrap
                || last.TextDir != node.TextDir || !sameBox || (node.Fill != null && last.FontSize != node.FontSize);
            var same = !first && !textChanged && last.FontSize == node.FontSize && last.Color == node.Color
                && last.Bold == node.Bold && last.Align == node.Align && last.Wrap == node.Wrap
                && last.Outline == node.Outline && last.Stroke == node.Stroke && last.Fill == node.Fill
                && last.LineHeight.Equals(node.LineHeight) && UiTextRun.SameRuns(last.Runs, node.Runs);
            if (same)
                return false;

            var label = (TextLabel)entry.View;
            if (isRich)
            {
                ApplyRichText(entry, label, node);
                counters.TextSet++;
                return true;
            }

            if (entry.WasRichText)
            {
                entry.WasRichText = false;
                label.EnableMarkup = false;
                label.Underline = emptyMap;
                label.LineSpacing = 0f;
                first = true;   // re-apply every plain-text property cleanly on a label reused from a styled subtitle
                textChanged = true;
            }

            if (first || last.FontSize != node.FontSize)
                label.PixelSize = node.FontSize;
            if (first || last.Color != node.Color)
                label.TextColor = ParseColor(node.Color);
            if (first || last.Wrap != node.Wrap || last.Fill != node.Fill)
            {
                label.MultiLine = node.Wrap;
                if (node.Wrap)
                    label.LineWrapMode = LineWrapMode.Word;
                label.VerticalAlignment = node.Fill != null || !node.Wrap ? VerticalAlignment.Center : VerticalAlignment.Top;
            }
            if (first || last.Wrap != node.Wrap || last.Stroke != node.Stroke)
                label.Ellipsis = !node.Wrap && node.Stroke == null;

            if (first || last.Align != node.Align || last.Rtl != node.Rtl)
            {
                switch (node.Align)
                {
                    case UiAlign.Center:
                        label.HorizontalAlignment = HorizontalAlignment.Center;
                        break;
                    case UiAlign.End:
                        label.HorizontalAlignment = node.Rtl ? HorizontalAlignment.Begin : HorizontalAlignment.End;
                        break;
                    default:
                        label.HorizontalAlignment = node.Rtl ? HorizontalAlignment.End : HorizontalAlignment.Begin;
                        break;
                }
            }

            if (first || last.Bold != node.Bold)
                label.FontStyle = node.Bold ? boldStyle : regularStyle;

            if ((first && node.Fill != null) || (!first && last.Fill != node.Fill))
            {
                if (node.Fill == null)
                {
                    label.Background = emptyMap;
                    label.BackgroundColor = colorTransparent;
                }
                else
                {
                    var bg = ParseCachedColor(node.Fill);
                    if (bg.A <= 0.001f)
                    {
                        label.Background = emptyMap;
                        label.BackgroundColor = colorTransparent;
                    }
                    else
                    {
                        const int r = 10;
                        label.Background = GetRoundedBoxMap(assets.RoundedRect(r), r, node.Fill, bg);
                    }
                }
            }

            if (first || last.Outline != node.Outline || last.Stroke != node.Stroke || (node.Outline && last.FontSize != node.FontSize))
            {
                if (node.Stroke != null)
                {
                    label.Outline = GetStrokeMap(node.Stroke);
                    label.Shadow = emptyMap;
                }
                else if (node.Outline)
                {
                    label.Outline = GetSubtitleOutlineMap(node.FontSize);
                    label.Shadow = subtitleShadow;
                }
                else if (!first)
                {
                    label.Outline = emptyMap;
                    label.Shadow = emptyMap;
                }
            }

            if (textChanged || (!first && last.Fill != node.Fill))
            {
                var text = (node.Text ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
                if (node.Wrap && text.IndexOf('\n') < 0)
                    text = UiFormat.ClampLines(text, node.W, node.FontSize, UiFormat.LinesIn(node.H, node.FontSize));
                if (node.Rtl && text.Length > 0)
                {
                    if (text.IndexOf('\n') < 0)
                        text = "\u200F" + text + "\u200F";
                    else
                        text = string.Join("\n", text.Split('\n').Select(line => UiFormat.IsRtl(line) ? "\u200F" + line + "\u200F" : line));
                }
                if (textChanged)
                {
                    label.Text = text;
                    counters.TextSet++;
                }
                // Tightly hug text when a background box is set (subtitles), instead of filling the full 1280px container.
                if (node.Fill != null && !string.IsNullOrEmpty(text))
                {
                    const int padX = 28, padY = 12;
                    int natW = 0, natH = 0;
                    try
                    {
                        var nat = label.NaturalSize2D;
                        if (nat != null && nat.Width > 0)
                            natW = nat.Width;
                        var maxInnerW = Math.Max(1, node.W - padX);
                        var innerW = natW > 0 ? Math.Min(maxInnerW, natW + 8) : maxInnerW;
                        var hForW = (int)Math.Ceiling(label.GetHeightForWidth(innerW));
                        if (hForW > 0)
                            natH = hForW;
                    }
                    catch (Exception) { }
                    if (natW <= 0)
                        natW = text.Split('\n').Max(l => UiScale.TextW(l, node.FontSize));
                    if (natH <= 0)
                        natH = text.Split('\n').Length * UiFormat.LineH(node.FontSize);
                    entry.ImageW = Math.Min(node.W, Math.Max(1, natW + padX));
                    entry.ImageH = Math.Min(node.H, Math.Max(1, natH + padY));
                }
                else
                {
                    entry.ImageW = entry.ImageH = 0;
                }
            }
            return true;
        }

        /// Styled (ASS) subtitle line: per-run colour, size, bold, italic, underline and strikethrough via DALi markup,
        /// with base size, outline, shadow, opaque box (BorderStyle 3) and exact authored geometry on the TextLabel.
        private void ApplyRichText(Entry entry, TextLabel label, UiNode node)
        {
            var runs = node.Runs;
            var firstRun = runs[0];
            var baseSize = UiRichText.BaseSize(node);

            label.PixelSize = baseSize;
            var ptsPerPx = 0.75;
            try
            {
                var pt = label.PointSize;
                if (pt > 0 && baseSize > 0)
                    ptsPerPx = pt / baseSize;
            }
            catch (Exception) { }

            label.TextColor = ParseColor(firstRun.Color ?? "#FFFFFFFF");
            label.MultiLine = node.Wrap;
            label.LineWrapMode = LineWrapMode.Word;
            label.VerticalAlignment = node.Wrap ? VerticalAlignment.Top : VerticalAlignment.Center;
            label.Ellipsis = false;   // rich text (styled subtitles) is never cut
            switch (node.Align)
            {
                case UiAlign.Center: label.HorizontalAlignment = HorizontalAlignment.Center; break;
                case UiAlign.End: label.HorizontalAlignment = HorizontalAlignment.End; break;
                default: label.HorizontalAlignment = HorizontalAlignment.Begin; break;
            }
            label.FontStyle = firstRun.Bold
                ? (firstRun.Italic ? boldItalicStyle : boldStyle)
                : (firstRun.Italic ? italicStyle : regularStyle);

            label.Background = emptyMap;
            label.BackgroundColor = node.Fill != null ? ParseColor(node.Fill) : colorTransparent;

            var outlineRun = NuiRichMarkup.PrimaryOutline(runs);
            if (outlineRun != null)
            {
                using (var outline = new PropertyMap())
                using (var vc = new PropertyValue(ParseColor(outlineRun.OutlineColor)))
                using (var vw = new PropertyValue((float)Math.Max(0.5, Math.Min(12.0, outlineRun.OutlineWidth))))
                {
                    outline.Add("color", vc);
                    outline.Add("width", vw);
                    label.Outline = outline;
                }
            }
            else
                label.Outline = emptyMap;

            var shadowRun = NuiRichMarkup.PrimaryShadow(runs);
            if (shadowRun != null)
            {
                var d = (float)Math.Max(0.5, Math.Min(24.0, shadowRun.ShadowDepth));
                using (var shadow = new PropertyMap())
                using (var vc = new PropertyValue(ParseColor(shadowRun.ShadowColor)))
                using (var off = new Vector2(d, d))
                using (var vo = new PropertyValue(off))
                {
                    shadow.Add("color", vc);
                    shadow.Add("offset", vo);
                    label.Shadow = shadow;
                }
            }
            else
                label.Shadow = emptyMap;

            if (NuiRichMarkup.AllUnderlined(runs))
            {
                using (var ul = new PropertyMap())
                using (var ve = new PropertyValue("true"))
                using (var vc = new PropertyValue(ParseColor(firstRun.Color ?? "#FFFFFFFF")))
                {
                    ul.Add("enable", ve);
                    ul.Add("color", vc);
                    label.Underline = ul;
                }
            }
            else
                label.Underline = emptyMap;

            // DALi's LineSpacing is extra space between lines in points beyond the font's natural (~1.2em) advance.
            var extraLinePts = node.LineHeight > 1.2 ? (float)((node.LineHeight - 1.2) * baseSize * ptsPerPx) : 0f;
            label.LineSpacing = extraLinePts;

            label.EnableMarkup = true;
            label.Text = NuiRichMarkup.Markup(node, ptsPerPx);
            entry.ImageW = entry.ImageH = 0;
            entry.WasRichText = true;
        }

        private static bool IsCardRoundedGradient(Entry e, string prefix) =>
            e != null && e.Role == ViewRole.Gradient && e.Node != null && e.Node.EffectiveRadius > 0
            && e.Key.Length > prefix.Length + 1 && e.Key.StartsWith(prefix, StringComparison.Ordinal) && e.Key[prefix.Length] == ':';

        private void StageAdd(View view)
        {
            stage.Add(view);
            stageOrder.Add(view);
        }

        private void StageRemove(View view)
        {
            stageOrder.Remove(view);
            try { stage.Remove(view); } catch (Exception) { }
        }

        /// Moves `view` immediately above `below` in stage's child list using C# mirror `stageOrder` + SiblingOrder
        /// (0 P/Invokes when already right above `below`, and only touches the single out-of-order view).
        private void RaiseViewAbove(View view, View below)
        {
            var curIdx = stageOrder.IndexOf(view);
            var belowIdx = stageOrder.IndexOf(below);
            if (curIdx < 0 || belowIdx < 0)
                return;
            var targetIdx = curIdx < belowIdx ? belowIdx : belowIdx + 1;
            if (curIdx == targetIdx)
                return;
            view.SiblingOrder = targetIdx;
            stageOrder.RemoveAt(curIdx);
            stageOrder.Insert(targetIdx, view);
        }

        /// Relative z-order sync: keeps background permanently at stage index 0, leaves hidden parked views in place
        /// (never detaching/reattaching ImageViews across parents), and repositions ONLY the handful of views whose
        /// relative order changed (typically 2–6 SiblingOrder writes per keypress instead of 150–250).
        /// Defers a card :art CornerOverlay past immediately-following rounded gradients (:tint, :ink, :scrim).
        private void Restack(List<string> order)
        {
            stackOrder.Begin(order.Count);
            for (var i = 0; i < order.Count; i++)
                stackOrder.Add(i, entries.TryGetValue(order[i], out var e) && !e.Fresh ? e.ZOrder : -1);
            var keep = stackOrder.Finish();
            View below = background;
            Entry deferredCorner = null;
            string deferredPrefix = null;
            bool deferredMoved = false;
            void FlushDeferredCorner()
            {
                if (deferredCorner == null)
                    return;
                if (deferredMoved || deferredCorner.OverlayFresh)
                {
                    RaiseViewAbove(deferredCorner.CornerOverlay, below);
                    deferredCorner.OverlayFresh = false;
                }
                below = deferredCorner.CornerOverlay;
                deferredCorner = null;
                deferredPrefix = null;
                deferredMoved = false;
            }
            for (var i = 0; i < order.Count; i++)
            {
                var key = order[i];
                if (!entries.TryGetValue(key, out var entry))
                    continue;
                if (deferredCorner != null && !IsCardRoundedGradient(entry, deferredPrefix))
                    FlushDeferredCorner();
                var moved = !keep[i];
                if (moved)
                {
                    RaiseViewAbove(entry.View, below);
                    counters.Restacked++;
                }
                entry.Fresh = false;
                entry.ZOrder = i;
                below = entry.View;
                if (deferredCorner != null && moved)
                    deferredMoved = true;
                if (entry.CornerOverlay != null)
                {
                    if (entry.Key.EndsWith(":art", StringComparison.Ordinal))
                    {
                        deferredCorner = entry;
                        deferredPrefix = entry.Key.Substring(0, entry.Key.Length - 4);
                        deferredMoved = moved;
                    }
                    else
                    {
                        if (moved || entry.OverlayFresh)
                        {
                            RaiseViewAbove(entry.CornerOverlay, below);
                            entry.OverlayFresh = false;
                        }
                        below = entry.CornerOverlay;
                    }
                }
            }
            FlushDeferredCorner();
            spareOrder = lastOrder;
            lastOrder = order;
        }

        // ---- parking ----

        private static bool IsPicture(Entry e) => e.Role == ViewRole.Image && NuiPicture.Remote(e.ImageUrl);

        private void Park(string key, Entry entry)
        {
            FinishResourcePending(entry);
            var picture = IsPicture(entry);
            if (key == HoleKey || picture && (entry.Loaded != true || (long)entry.ImageW * entry.ImageH > 400_000))
            {
                DestroyView(entry);
                return;
            }
            // Keep hidden on stage without changing SiblingOrder (DALi skips hidden views and never detaches
            // ImageViews across parents, avoiding Tizen 5.0 GL texture handle corruption AND baseZ restack storms).
            SetVisible(entry, false);
            entry.Parked = true;
            entry.Fresh = true;
            entry.Exiting = false;
            entry.AnimPos = entry.AnimSize = entry.AnimAlpha = false;
            ApplyCropTarget(entry);
            entry.FinishAtMs = 0;
            entry.ZOrder = -1;
            parked[key] = parkOrder.AddLast(new KeyValuePair<string, Entry>(key, entry));
            if (picture)
                parkedPictures++;
            while (parkOrder.Count > ParkLimit || parkedPictures > ParkedPictureLimit)
            {
                var victim = parkOrder.First;
                if (parkOrder.Count <= ParkLimit)
                    while (victim != null && !IsPicture(victim.Value.Value))
                        victim = victim.Next;
                if (victim == null)
                    break;
                DropParked(victim);
            }
        }

        private Entry Unpark(string key, ViewRole role, string url)
        {
            if (!parked.TryGetValue(key, out var node))
                return null;
            var entry = node.Value.Value;
            if (IsPicture(entry))
                parkedPictures--;
            parkOrder.Remove(node);
            parked.Remove(key);
            entry.Parked = false;
            entry.Occluded = false;
            if (entry.Role != role || (role == ViewRole.Image && NuiPicture.Replace(entry.ImageUrl, url))
                || (IsPicture(entry) && ((ImageView)entry.View).LoadingStatus != ImageView.LoadingStatusType.Ready))
            {
                DestroyView(entry);
                return null;
            }
            return entry;
        }

        private void ReleaseParkedPictures()
        {
            for (var node = parkOrder.First; node != null;)
            {
                var next = node.Next;
                if (IsPicture(node.Value.Value))
                    DropParked(node);
                node = next;
            }
        }

        private void DropParked(LinkedListNode<KeyValuePair<string, Entry>> node)
        {
            parkOrder.Remove(node);
            parked.Remove(node.Value.Key);
            if (IsPicture(node.Value.Value))
                parkedPictures--;
            DestroyView(node.Value.Value);
        }

        private void DestroyView(Entry entry, bool immediateDispose = false)
        {
            entry.AwaitingTexture = false;
            FinishResourcePending(entry);
            if (entry == heroFadeTarget)
                StopHeroCrossfade();
            if (deferredHeroEntry == entry)
            {
                deferredHeroEntry = null;
                deferredHeroNode = null;
                deferredHeroUrl = null;
            }
            var readyAt = clock.ElapsedMilliseconds + DeferredDisposeDelayMs;
            if (entry.CornerOverlay != null)
            {
                var ov = entry.CornerOverlay;
                entry.CornerOverlay = null;
                entry.CornerOverlayVisible = false;
                StageRemove(ov);
                if (immediateDispose)
                    try { ov.Dispose(); } catch (Exception) { }
                else
                    disposeQueue.Enqueue((ov, readyAt));
            }
            if (entry.View != null)
            {
                var v = entry.View;
                if (entry.ResourceReadyHandler != null && v is ImageView img)
                {
                    try { img.ResourceReady -= entry.ResourceReadyHandler; } catch (Exception) { }
                    entry.ResourceReadyHandler = null;
                }
                if (v is ImageView) v.Hide();
                entry.View = null;
                StageRemove(v);
                if (immediateDispose)
                    try { v.Dispose(); } catch (Exception) { }
                else
                    disposeQueue.Enqueue((v, readyAt));
            }
        }

        // ---- helpers ----

        private static void ComputeCoverArea(int iw, int ih, int bw, int bh, double cropX, double cropY, out float px, out float py, out float vw, out float vh)
        {
            if (iw <= 0 || ih <= 0 || bw <= 0 || bh <= 0)
            {
                px = 0f; py = 0f; vw = 1f; vh = 1f;
                return;
            }
            double imgAspect = (double)iw / ih, boxAspect = (double)bw / bh;
            double w = 1, h = 1, x = 0, y = 0;
            if (imgAspect > boxAspect)
            {
                w = boxAspect / imgAspect;
                x = (1 - w) * cropX;
            }
            else if (boxAspect > imgAspect)
            {
                h = imgAspect / boxAspect;
                y = (1 - h) * cropY;
            }
            px = (float)x; py = (float)y; vw = (float)w; vh = (float)h;
        }

        private (int W, int H) ReadDimensions(string path)
        {
            if (imageSizes.TryGetValue(path, out var known))
                return known;
            var dims = ProbeDimensions(path);
            if (dims.W > 0 && dims.H > 0)
            {
                if (imageSizes.Count > 2000)
                    imageSizes.Clear();
                imageSizes[path] = dims;
            }
            return dims;
        }

        private static (int W, int H) ProbeDimensions(string path)
        {
            try
            {
                using (var fs = File.OpenRead(path))
                {
                    var head = new byte[24];
                    var n = fs.Read(head, 0, head.Length);
                    if (n >= 24 && head[0] == 0x89 && head[1] == 0x50 && head[2] == 0x4E && head[3] == 0x47)
                    {
                        var w = (head[16] << 24) | (head[17] << 16) | (head[18] << 8) | head[19];
                        var h = (head[20] << 24) | (head[21] << 16) | (head[22] << 8) | head[23];
                        return (w, h);
                    }
                    if (n >= 2 && head[0] == 0xFF && head[1] == 0xD8)
                    {
                        fs.Position = 2;
                        var b = new byte[9];
                        while (fs.Position < fs.Length)
                        {
                            int m = fs.ReadByte();
                            if (m != 0xFF) continue;
                            while (m == 0xFF) m = fs.ReadByte();
                            if (m < 0 || m == 0xD9 || m == 0xDA) break;
                            if (m == 0xD8 || (m >= 0xD0 && m <= 0xD7) || m == 0x01) continue;
                            if (fs.Read(b, 0, 2) < 2) break;
                            var segLen = (b[0] << 8) | b[1];
                            if (segLen < 2) break;
                            if ((m >= 0xC0 && m <= 0xC3) || (m >= 0xC5 && m <= 0xC7) || (m >= 0xC9 && m <= 0xCB) || (m >= 0xCD && m <= 0xCF))
                            {
                                if (fs.Read(b, 0, 5) == 5)
                                    return ((b[3] << 8) | b[4], (b[1] << 8) | b[2]);
                                break;
                            }
                            fs.Seek(segLen - 2, SeekOrigin.Current);
                        }
                    }
                }
            }
            catch (Exception) { }
            return (0, 0);
        }

        private CachedColor ParseCachedColor(string hex)
        {
            if (string.IsNullOrEmpty(hex))
                return new CachedColor { Native = colorTransparent };
            if (colorCache.TryGetValue(hex, out var cached))
                return cached;
            if (hex[0] != '#' || hex.Length < 7)
                return new CachedColor { Native = colorTransparent };
            float Part(int at) => (Hex(hex[at]) * 16 + Hex(hex[at + 1])) / 255f;
            var r = Part(1);
            var g = Part(3);
            var b = Part(5);
            var a = hex.Length >= 9 ? Part(7) : 1f;
            var c = new CachedColor { R = r, G = g, B = b, A = a, Native = new Color(r, g, b, a) };
            if (colorCache.Count >= 512)
            {
                foreach (var old in colorCache.Values)
                    try { old.Native.Dispose(); } catch (Exception) { }
                colorCache.Clear();
            }
            colorCache[hex] = c;
            return c;
        }

        internal Color ParseColor(string hex) => ParseCachedColor(hex).Native;

        private static int Hex(char c) =>
            c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : c >= 'A' && c <= 'F' ? c - 'A' + 10 : 0;

        private static double Clamp01(double value) => value < 0 ? 0 : value > 1 ? 1 : value;

        public object Dump(int limit = 200)
        {
            var list = new List<object>();
            for (var i = 0; i < lastOrder.Count && list.Count < limit; i++)
            {
                var key = lastOrder[i];
                if (!entries.TryGetValue(key, out var e))
                    continue;
                // Read native geometry only on an explicit diagnostic dump. A cancelled
                // transition can leave the managed target different from the displayed view.
                using (var pos = e.View.Position)
                using (var size = e.View.Size)
                using (var crop = e.HasPixelArea && key.EndsWith(":poster", StringComparison.Ordinal) ? ((ImageView)e.View).PixelArea : null)
                list.Add(new
                {
                    nativeZ = e.View.SiblingOrder,
                    expectedZ = stageOrder.IndexOf(e.View),
                    cropH = crop?.W,
                    liveX = (int)Math.Round(pos.X), liveY = (int)Math.Round(pos.Y),
                    liveW = (int)Math.Round(size.Width), liveH = (int)Math.Round(size.Height),
                    z = e.ZOrder,
                    key,
                    role = e.Role.ToString(),
                    x = (int)Math.Round(e.TargetX),
                    y = (int)Math.Round(e.TargetY),
                    w = (int)Math.Round(e.TargetW),
                    h = (int)Math.Round(e.TargetH),
                    alpha = Math.Round(e.TargetAlpha, 2),
                    liveAlpha = Math.Round(e.View.Opacity, 2),
                    visible = e.Visible,
                    loaded = e.Loaded,
                    // Use the cache filename only, never a source URL or an access token.
                    picture = IsPicture(e) ? System.IO.Path.GetFileName(e.LocalPath) : null,
                    status = e.View is ImageView iv ? iv.LoadingStatus.ToString() : null,
                    img = e.ImageW > 0 ? e.ImageW + "x" + e.ImageH : null,
                });
            }
            return new
            {
                renderer = "Tizen.NUI",
                objects = lastOrder.Count,
                animating = IsAnimating,
                parked = parkOrder.Count,
                window = new { w = window.WindowSize.Width, h = window.WindowSize.Height },
                nodes = list
            };
        }

        public void Dispose()
        {
            CancelAllBatchForDispose();
            try
            {
                if (heroFadeRunning) heroFadeAnim.Stop(Animation.EndActions.Cancel);
                heroFadeAnim.Clear();
            }
            catch (Exception) { }
            heroFadeRunning = false;
            heroFadeTarget = null;
            heroFadeAnim.Finished -= OnHeroFadeFinished;
            batchAnim.Finished -= OnBatchFinished;
            trailers.Hide();
            lifetime.Cancel();

            pendingResourceEntries.Clear();
            foreach (var entry in entries.Values.ToList())
                DestroyView(entry, immediateDispose: true);
            entries.Clear();
            while (parkOrder.First != null)
            {
                var node = parkOrder.First;
                parkOrder.Remove(node);
                parked.Remove(node.Value.Key);
                DestroyView(node.Value.Value, immediateDispose: true);
            }
            parkedPictures = 0;
            while (disposeQueue.Count > 0)
            {
                try { disposeQueue.Dequeue().View.Dispose(); } catch (Exception) { }
            }

            try { if (barA != null) { background.Remove(barA); barA.Dispose(); barA = null; } } catch (Exception) { }
            try { if (barB != null) { background.Remove(barB); barB.Dispose(); barB = null; } } catch (Exception) { }
            try { StageRemove(background); background.Dispose(); } catch (Exception) { }
            try { window.Remove(stage); stage.Dispose(); } catch (Exception) { }
            try { batchAnim.Dispose(); } catch (Exception) { }
            try { heroFadeAnim.Dispose(); } catch (Exception) { }

            foreach (var m in visualMapCache.Values)
                try { m.Dispose(); } catch (Exception) { }
            visualMapCache.Clear();
            foreach (var m in strokeMapCache.Values)
                try { m.Dispose(); } catch (Exception) { }
            strokeMapCache.Clear();
            foreach (var m in subtitleOutlineCache.Values)
                try { m.Dispose(); } catch (Exception) { }
            subtitleOutlineCache.Clear();
            foreach (var c in colorCache.Values)
                try { c.Native.Dispose(); } catch (Exception) { }
            colorCache.Clear();

            try { boldStyle.Dispose(); } catch (Exception) { }
            try { regularStyle.Dispose(); } catch (Exception) { }
            try { italicStyle.Dispose(); } catch (Exception) { }
            try { boldItalicStyle.Dispose(); } catch (Exception) { }
            try { subtitleOutline.Dispose(); } catch (Exception) { }
            try { subtitleShadow.Dispose(); } catch (Exception) { }
            try { emptyMap.Dispose(); } catch (Exception) { }
            try { colorTransparent.Dispose(); } catch (Exception) { }
            try { colorWhite.Dispose(); } catch (Exception) { }
            try { colorBlack.Dispose(); } catch (Exception) { }
            lifetime.Dispose();
        }
    }
}
#endif
