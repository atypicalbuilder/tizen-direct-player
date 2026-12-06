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

        private sealed class Entry
        {
            public string Key;
            public View View;
            public ViewRole Role;
            public UiNode Applied;
            public UiNode Node;
            public bool Fresh = true;
            public bool Parked;
            public bool Exiting;
            public bool Visible;
            public bool Occluded;
            public bool ResourcePending;
            public bool CountedPending;
            public int LoadGeneration;
            public string ImageUrl;
            public string LocalPath;
            public bool? Loaded;
            public int ImageW, ImageH;
            public PixelRect? Opaque;
            /// Target geometry/opacity currently animated toward (or settled at).
            public float TargetX, TargetY, TargetW, TargetH, TargetAlpha = 1f;
            /// Which properties are currently mid-flight in batchAnim (so an interruption resumes them cleanly).
            public bool AnimPos, AnimSize, AnimAlpha;
            /// Monotonic ms when this entry's current GPU animation completes (<= now means settled).
            public long FinishAtMs;
            /// Optional 1-object hollow 9-patch corner overlay for rounded images.
            public View CornerOverlay;
            public int CornerRadius;
            public string CornerColor;
            public int SiblingOrder = -1;
            public int OverlaySiblingOrder = -1;
            /// True when this TextLabel last rendered rich markup (UiNode.Runs), so reusing it as plain text resets markup/underline/spacing.
            public bool WasRichText;
        }

        private const string HoleKey = "\u0001video-hole";
        private const int ParkLimit = 180;
        private const int ParkedPictureLimit = 36;
        private const int ScreenTransitionMs = UiAnimator.ScreenTransitionMs;
        private const int ScreenSlidePx = UiAnimator.ScreenSlidePx;

        private readonly Window window;
        private readonly View stage;
        private readonly View background;
        private readonly PosterCache posters;
        private readonly UiAssets assets;
        private readonly ITrailerPlayer trailers;
        private readonly Ru7100Probe.TizenPlayerBackend mainPlayer;
        /// Letterbox bars for the player screen (children of the background view, so always under every node).
        private View barA, barB;
        private string lastLetterbox;
        private readonly Action<Action> post;
        private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        private readonly Stopwatch clock = Stopwatch.StartNew();

        private readonly Dictionary<string, Entry> entries = new Dictionary<string, Entry>();
        private readonly Dictionary<string, LinkedListNode<KeyValuePair<string, Entry>>> parked = new Dictionary<string, LinkedListNode<KeyValuePair<string, Entry>>>();
        private readonly LinkedList<KeyValuePair<string, Entry>> parkOrder = new LinkedList<KeyValuePair<string, Entry>>();
        private readonly HashSet<string> seenKeys = new HashSet<string>();
        private readonly List<string> departed = new List<string>();
        private readonly HashSet<string> coveredKeys = new HashSet<string>();
        private readonly List<Entry> exitingEntries = new List<Entry>();
        private readonly List<Entry> hideOnBatchEnd = new List<Entry>();
        private readonly ConcurrentDictionary<string, string> fittedLogos = new ConcurrentDictionary<string, string>();
        private readonly ConcurrentDictionary<string, (int W, int H)> imageSizes = new ConcurrentDictionary<string, (int W, int H)>();
        private readonly Dictionary<string, Color> colorCache = new Dictionary<string, Color>(64);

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

        /// Single reusable GPU animation driving all currently-moving views in lockstep (never disposed in Finished).
        private readonly Animation batchAnim;
        private bool batchRunning;
        private long batchFinishAtMs;
        private int batchGeneration;
        private Entry[] pendingPark;
        private Entry[] pendingHide;

        /// Dedicated reusable GPU animation for smooth hero:bg crossfades (keeps outgoing backdrop solid underneath
        /// until the incoming 1080p backdrop finishes decoding, then dissolves cleanly on top with zero blank flash).
        private readonly Animation heroFadeAnim;
        private bool heroFadeRunning;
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

            boldStyle = new PropertyMap();
            boldStyle.Add("weight", new PropertyValue("bold"));
            boldStyle.Add("slant", new PropertyValue("normal"));
            regularStyle = new PropertyMap();
            regularStyle.Add("weight", new PropertyValue("regular"));
            regularStyle.Add("slant", new PropertyValue("normal"));
            italicStyle = new PropertyMap();
            italicStyle.Add("weight", new PropertyValue("regular"));
            italicStyle.Add("slant", new PropertyValue("italic"));
            boldItalicStyle = new PropertyMap();
            boldItalicStyle.Add("weight", new PropertyValue("bold"));
            boldItalicStyle.Add("slant", new PropertyValue("italic"));
            subtitleOutline = new PropertyMap();
            subtitleOutline.Add("color", new PropertyValue(new Color(0f, 0f, 0f, 1f)));
            subtitleOutline.Add("width", new PropertyValue(2.5f));
            subtitleShadow = new PropertyMap();
            subtitleShadow.Add("color", new PropertyValue(new Color(0f, 0f, 0f, 0.85f)));
            subtitleShadow.Add("offset", new PropertyValue(new Vector2(0f, 3f)));
            subtitleShadow.Add("blurRadius", new PropertyValue(6f));
            emptyMap = new PropertyMap();

            stage = MakeBaseView(0, 0, UiFrame.Width, UiFrame.Height);
            stage.Name = "stage";
            window.Add(stage);

            background = MakeBaseView(0, 0, UiFrame.Width, UiFrame.Height);
            background.Name = "background";
            background.BackgroundColor = ParseColor(UiTheme.Background);
            AddToStage(background);

            batchAnim = new Animation(1);
            batchAnim.Finished += OnBatchFinished;

            heroFadeAnim = new Animation(1);
            heroFadeAnim.Finished += OnHeroFadeFinished;
        }

        /// Places the two letterbox bars for the playing video and returns a key for the layout, or null when the
        /// picture's size is unknown (then nothing is painted, so the video is never covered).
        private string Letterbox()
        {
            int w, h;
            if (mainPlayer == null || !mainPlayer.TryGetPictureSize(out w, out h))
                return null;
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
                return "@full";
            }
            if (barA == null)
            {
                barA = MakeBaseView(0, 0, 1, 1);
                barA.Name = "letterbox-a";
                barA.BackgroundColor = new Color(0f, 0f, 0f, 1f);
                background.Add(barA);
                barB = MakeBaseView(0, 0, 1, 1);
                barB.Name = "letterbox-b";
                barB.BackgroundColor = new Color(0f, 0f, 0f, 1f);
                background.Add(barB);
            }
            var key = "@bars:" + aw + "x" + ah + "," + bw + "x" + bh + "@" + bx + "," + by;
            if (key != lastLetterbox)
            {
                lastLetterbox = key;
                barA.Position = new Position(ax, ay, 0);
                barA.Size = new Size(aw, ah, 0);
                barB.Position = new Position(bx, by, 0);
                barB.Size = new Size(bw, bh, 0);
                Ru7100Probe.Program.Trace("nui: letterbox " + w + "x" + h + " -> " + key);
            }
            barA.Show();
            barB.Show();
            return key;
        }

        private void HideLetterbox()
        {
            barA?.Hide();
            barB?.Hide();
        }

        private void OnHeroFadeFinished(object sender, EventArgs e)
        {
            if (!heroFadeRunning)
                return;
            heroFadeRunning = false;
            RetireHeldHeroBg();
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
            try
            {
                if (heroFadeRunning)
                {
                    heroFadeRunning = false;
                    heroFadeAnim.Stop(Animation.EndActions.Cancel);
                }
                heroFadeAnim.Clear();
            }
            catch (Exception) { }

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
            heroFadeRunning = true;
            heroFadeAnim.Play();
        }

        public bool ReducedMotion { get; set; }
        public int ObjectCount => entries.Count;
        public int PendingImages => Volatile.Read(ref pendingImages);
        public bool IsAnimating => batchRunning && clock.ElapsedMilliseconds < batchFinishAtMs;

        private void OnBatchFinished(object sender, EventArgs e)
        {
            if (!batchRunning)
                return;
            batchRunning = false;
            batchFinishAtMs = 0;
            foreach (var entry in entries.Values)
            {
                entry.AnimPos = entry.AnimSize = entry.AnimAlpha = false;
                entry.FinishAtMs = 0;
            }
            var toHide = pendingHide;
            var toPark = pendingPark;
            pendingHide = null;
            pendingPark = null;
            if (toHide != null)
            {
                foreach (var entry in toHide)
                    if (entry.TargetAlpha <= 0.001f && !entry.Parked)
                        SetVisible(entry, false);
            }
            if (toPark != null)
            {
                foreach (var entry in toPark)
                {
                    if (entry.Exiting && entries.TryGetValue(entry.Key, out var current) && current == entry)
                    {
                        entry.Exiting = false;
                        entries.Remove(entry.Key);
                        Park(entry.Key, entry);
                        counters.Removed++;
                    }
                }
            }
        }

        public Counters TakeCounters()
        {
            var taken = counters;
            counters = default(Counters);
            return taken;
        }

        public void Paint(UiFrame frame)
        {
            if (frame == null)
                return;

            var now = clock.ElapsedMilliseconds;
            var screenChanged = lastScreenKey != null && frame.ScreenKey != lastScreenKey;
            lastScreenKey = frame.ScreenKey;

            // Cancel any in-flight batch (at live GPU values while still running, or final targets if elapsed),
            // so retargeted views continue seamlessly and expired batches never freeze mid-fade.
            var interrupted = CancelActiveBatch(now);

            var trailerAt = frame.Nodes.FindIndex(n => n.Kind == UiNodeKind.Trailer);
            if (trailerAt >= 0 && TvUiDevFlags.NoCardHole && !FullScreen(frame.Nodes[trailerAt]))
                trailerAt = -1;
            var video = trailers as Ru7100Probe.Trailer.IVideoHoleSource;
            var holeOpen = video != null && video.ShowingVideo;
            var cover = holeOpen ? Clamp01(video.CoverOpacity) : 1.0;
            var cardHole = holeOpen && !(video.HoleX <= 0 && video.HoleY <= 0 && video.HoleW >= UiFrame.Width && video.HoleH >= UiFrame.Height);

            if (!holeOpen || cardHole && trailerAt < 0)
                coveredKeys.Clear();
            else if (trailerAt >= 0)
            {
                coveredKeys.Clear();
                for (var at = 0; at < trailerAt; at++)
                {
                    var n = frame.Nodes[at];
                    if (n.Key == null)
                        continue;
                    var touches = n.X < video.HoleX + video.HoleW && video.HoleX < n.X + n.W && n.Y < video.HoleY + video.HoleH && video.HoleY < n.Y + n.H;
                    var inside = n.X >= video.HoleX - 2 && n.Y >= video.HoleY - 2 && n.X + n.W <= video.HoleX + video.HoleW + 2 && n.Y + n.H <= video.HoleY + video.HoleH + 2;
                    if (cardHole ? inside : touches)
                        coveredKeys.Add(n.Key);
                }
            }

            var needTransparentWindow = holeOpen && (!cardHole || trailerAt >= 0);
            // Player screen: the window is transparent so the video plane shows, but the video plane leaves its
            // letterbox bars see-through too, and under our alpha window that shows the TV's launcher. Paint the bars
            // black ourselves, under every node, around the picture as LetterBox mode places it.
            var letterbox = frame.Background == null && !holeOpen ? Letterbox() : null;
            var bgState = !holeOpen ? (frame.Background ?? "") + (letterbox ?? "") : cardHole ? (frame.Background ?? "") + (trailerAt >= 0 ? "@card" : "@card-closing") : (frame.Background ?? "") + "@" + Math.Round(cover, 2);
            if (bgState != lastBackground)
            {
                lastBackground = bgState;
                if (letterbox != null)
                {
                    background.BackgroundColor = new Color(0f, 0f, 0f, 0f);
                    background.Show();
                    window.BackgroundColor = new Color(0f, 0f, 0f, 0f);
                }
                else if (frame.Background == null || holeOpen && !cardHole && cover <= 0.005)
                {
                    HideLetterbox();
                    background.Hide();
                    window.BackgroundColor = new Color(0f, 0f, 0f, 0f);
                }
                else
                {
                    HideLetterbox();
                    var c = ParseColor(frame.Background);
                    var a = cardHole ? 1f : (float)cover;
                    background.BackgroundColor = new Color(c.R, c.G, c.B, c.A * a);
                    background.Show();
                    window.BackgroundColor = needTransparentWindow ? new Color(0f, 0f, 0f, 0f) : new Color(c.R, c.G, c.B, 1f);
                }
            }

            if (frame.Background == null && parkedPictures > 0)
                ReleaseParkedPictures();

            counters.Nodes = frame.Nodes.Count;
            var seen = seenKeys;
            seen.Clear();
            var order = spareOrder;
            order.Clear();
            exitingEntries.Clear();
            hideOnBatchEnd.Clear();

            // Reuse the single DALi Animation instance — zero native Animation alloc/dispose per frame.
            var hasAnimation = false;
            var batchDuration = 0;
            Animation EnsureBatch(int neededMs)
            {
                hasAnimation = true;
                if (neededMs > batchDuration)
                    batchDuration = neededMs;
                return batchAnim;
            }

            // Track the active hero:bg:* key so an outgoing hero backdrop can stay solid underneath while the
            // incoming one downloads/decodes, then crossfade cleanly (zero disappearing/blank-ink flash).
            string nextHeroBgKey = null;
            for (var at = 0; at < frame.Nodes.Count; at++)
            {
                var k = frame.Nodes[at].Key;
                if (k != null && k.StartsWith("hero:bg:", StringComparison.Ordinal))
                {
                    nextHeroBgKey = k;
                    break;
                }
            }
            var heroBgSwitched = nextHeroBgKey != activeHeroBgKey;
            activeHeroBgKey = nextHeroBgKey;
            if (screenChanged || nextHeroBgKey == null)
                RetireHeldHeroBg();

            UiNode trailer = null;
            var deferred = cardHole && trailerAt >= 0 ? new List<UiNode>() : null;

            for (var at = 0; at < frame.Nodes.Count; at++)
            {
                var node = frame.Nodes[at];
                if (node.Kind == UiNodeKind.Trailer)
                {
                    if (at != trailerAt)
                        continue;
                    trailer = node;
                    if (deferred != null)
                    {
                        PlaceHole(node, seen, order);
                        foreach (var under in deferred)
                            Place(under, seen, order, screenChanged, interrupted, now, EnsureBatch);
                        deferred = null;
                    }
                    continue;
                }
                if (holeOpen && node.Key != null && (trailerAt < 0 || at < trailerAt) && coveredKeys.Contains(node.Key))
                {
                    if (cover <= 0.005 && !cardHole)
                        continue;
                    node = node.Clone();
                    node.Opacity *= cover;
                    if (deferred != null)
                    {
                        deferred.Add(node);
                        continue;
                    }
                }
                Place(node, seen, order, screenChanged, interrupted, now, EnsureBatch);
            }

            if (entries.Count > seen.Count)
            {
                departed.Clear();
                foreach (var kv in entries)
                    if (!seen.Contains(kv.Key))
                        departed.Add(kv.Key);
                foreach (var stale in departed)
                {
                    if (!entries.TryGetValue(stale, out var entry))
                        continue;   // an earlier RetireHeldHeroBg() in this loop may already have removed it
                    // Keep the previous loaded hero:bg:* solid underneath until the incoming hero:bg:* is Ready & crossfaded.
                    if (!screenChanged && nextHeroBgKey != null && stale.StartsWith("hero:bg:", StringComparison.Ordinal))
                    {
                        if (entry == heldHeroBg)
                            continue;   // still held underneath until incoming crossfade completes
                        if (entry.Visible && entry.Loaded == true && !entry.ResourcePending)
                        {
                            RetireHeldHeroBg();
                            heldHeroBg = entry;
                            entry.Exiting = true;
                            entry.View.Opacity = 1f;
                            SetVisible(entry, true);
                            continue;
                        }
                        // Unready departing hero:bg:* (swiped past before it loaded): park immediately, keep existing heldHeroBg.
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
                            entries.Remove(stale);
                            Park(stale, entry);
                            counters.Removed++;
                        }
                        else
                        {
                            var b = EnsureBatch(remaining);
                            b.AnimateTo(entry.View, "Opacity", 0f, 0, remaining, FadeOutCurve);
                            if (entry.CornerOverlay != null)
                                b.AnimateTo(entry.CornerOverlay, "Opacity", 0f, 0, remaining, FadeOutCurve);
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
                        var b = EnsureBatch(exitMs);
                        b.AnimateTo(entry.View, "Opacity", 0f, 0, exitMs, FadeOutCurve);
                        if (entry.CornerOverlay != null)
                            b.AnimateTo(entry.CornerOverlay, "Opacity", 0f, 0, exitMs, FadeOutCurve);
                        exitingEntries.Add(entry);
                    }
                    else
                    {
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
                        order.Insert(idx, heldHeroBg.Key);
                    else
                        RetireHeldHeroBg();
                }
            }

            RestackDense(order);

            // If we switched to an already-cached hero:bg:* (e.g. unparked synchronously), crossfade it over heldHeroBg now.
            if (heroBgSwitched && heldHeroBg != null && nextHeroBgKey != null && entries.TryGetValue(nextHeroBgKey, out var newHero)
                && newHero.Loaded == true && !newHero.ResourcePending && newHero.View is ImageView newHeroImg)
            {
                StartHeroCrossfade(newHero, newHeroImg);
            }

            if (hasAnimation)
            {
                batchGeneration++;
                batchAnim.Duration = Math.Max(1, batchDuration);
                pendingPark = exitingEntries.Count > 0 ? exitingEntries.ToArray() : null;
                pendingHide = hideOnBatchEnd.Count > 0 ? hideOnBatchEnd.ToArray() : null;
                batchRunning = true;
                batchFinishAtMs = now + batchDuration;
                batchAnim.Play();
            }
        }

        private bool CancelActiveBatch(long now)
        {
            var wasRunning = batchRunning;
            var expired = wasRunning && now >= batchFinishAtMs;
            batchRunning = false;
            batchFinishAtMs = 0;
            pendingPark = null;
            pendingHide = null;
            if (wasRunning)
            {
                try { batchAnim.Stop(expired ? Animation.EndActions.StopFinal : Animation.EndActions.Cancel); } catch (Exception) { }
            }
            try { batchAnim.Clear(); } catch (Exception) { }
            return wasRunning;
        }

        private static bool FullScreen(UiNode n) => n.X <= 0 && n.Y <= 0 && n.W >= UiFrame.Width && n.H >= UiFrame.Height;

        private ViewRole RoleFor(UiNode node)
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

        private void Place(UiNode node, HashSet<string> seen, List<string> order, bool screenChanged, bool interrupted, long now, Func<int, Animation> ensureBatch)
        {
            if (node.Key == null || !seen.Add(node.Key))
                return;
            if (node.Kind == UiNodeKind.Gradient && TvUiDevFlags.SkipGradients)
                return;

            var role = RoleFor(node);
            order.Add(node.Key);
            var isNew = false;

            if (!entries.TryGetValue(node.Key, out var entry) || entry.Role != role)
            {
                if (entry != null)
                {
                    DestroyView(entry);
                    entries.Remove(node.Key);
                }
                entry = Unpark(node.Key, role);
                if (entry == null)
                {
                    entry = new Entry { Key = node.Key, Role = role, View = CreateView(role) };
                    HookResourceReady(entry);
                    AddToStage(entry.View);
                    counters.Created++;
                }
                entries[node.Key] = entry;
                isNew = true;
            }
            else if (entry.Exiting)
            {
                entry.Exiting = false;
            }

            Update(entry, node, isNew, screenChanged, interrupted, now, ensureBatch);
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
                AddToStage(hole);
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
                    entry.View.Position = new Position(trailer.X, trailer.Y, 0);
                    entry.TargetX = trailer.X; entry.TargetY = trailer.Y;
                }
                if (Math.Abs(entry.TargetW - trailer.W) > 0.5f || Math.Abs(entry.TargetH - trailer.H) > 0.5f)
                {
                    entry.View.Size = new Size(trailer.W, trailer.H, 0);
                    entry.TargetW = trailer.W; entry.TargetH = trailer.H;
                }
                SetVisible(entry, true);
            }
        }

        private static Geometry holeGeometry;
        private static Shader holeShader;

        /// Attaches a BlendMode=OFF OpenGL ES quad shader writing vec4(0,0,0,0), which replaces the framebuffer
        /// pixels (COPY op) so the hardware video plane underneath shows through at the card trailer rect.
        private static void AttachTransparentHoleRenderer(View view)
        {
            try
            {
                if (holeGeometry == null)
                {
                    var format = new PropertyMap();
                    format.Add("aPosition", new PropertyValue((int)PropertyType.Vector2));
                    var buffer = new PropertyBuffer(format);
                    var verts = new float[] { -0.5f, -0.5f, 0.5f, -0.5f, -0.5f, 0.5f, 0.5f, 0.5f };
                    var handle = GCHandle.Alloc(verts, GCHandleType.Pinned);
                    try { buffer.SetData(handle.AddrOfPinnedObject(), 4); }
                    finally { handle.Free(); }
                    holeGeometry = new Geometry();
                    holeGeometry.AddVertexBuffer(buffer);
                    holeGeometry.SetType(Geometry.Type.TRIANGLE_STRIP);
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
                var renderer = new Renderer(holeGeometry, holeShader) { BlendMode = 0 };   // BlendMode.Off = COPY
                view.AddRenderer(renderer);
            }
            catch (Exception error)
            {
                Ru7100Probe.Program.Trace("nui: hole renderer fallback: " + error.Message);
                view.BackgroundColor = new Color(0f, 0f, 0f, 0f);
            }
        }

        private View CreateView(ViewRole role)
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

        private static View MakeBaseView(int x, int y, int w, int h) => new View
        {
            ParentOrigin = ParentOrigin.TopLeft,
            PivotPoint = PivotPoint.TopLeft,
            PositionUsesPivotPoint = true,
            Position = new Position(x, y, 0),
            Size = new Size(w, h, 0),
        };

        private void SetVisible(Entry entry, bool visible)
        {
            if (entry.Visible == visible)
                return;
            entry.Visible = visible;
            if (visible)
                entry.View.Show();
            else
                entry.View.Hide();
            if (entry.CornerOverlay != null)
            {
                if (visible && entry.Loaded == true && entry.Node?.CornerMask != null && entry.Node.EffectiveRadius > 0)
                    entry.CornerOverlay.Show();
                else
                    entry.CornerOverlay.Hide();
            }
        }

        private void Update(Entry entry, UiNode node, bool isNew, bool screenChanged, bool interrupted, long now, Func<int, Animation> ensureBatch)
        {
            var last = entry.Applied;
            var first = last == null;
            entry.Node = node;
            // Clear occlusion if a fallback box (like a popped card's :ph panel) grew or changed fill.
            if (entry.Occluded && !first && (last.W != node.W || last.H != node.H || last.Fill != node.Fill))
                entry.Occluded = false;

            // 1. Update visual content (instant, never animated).
            var contentChanged = false;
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
                        var path = assets.RoundedRect(r);
                        if (first || last.Fill != node.Fill || last.EffectiveRadius != r || entry.LocalPath != path)
                        {
                            var c = ParseColor(node.Fill);
                            if (c.A <= 0.001f)
                            {
                                entry.View.BackgroundColor = new Color(0f, 0f, 0f, 0f);
                            }
                            else
                            {
                                var nv = new NPatchVisual
                                {
                                    URL = path,
                                    Border = new Rectangle(r, r, r, r),
                                    MixColor = c,
                                    Opacity = c.A,
                                };
                                entry.View.Background = nv.OutputVisualMap;
                            }
                            entry.LocalPath = path;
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
                    contentChanged = UpdateImage(entry, node, first, last);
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
                var fit = ImageTrim.Fit(node.X, node.Y, node.W, node.H, entry.ImageW, entry.ImageH, entry.Opaque, node.AnchorBottom);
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
                    entry.View.Position = new Position(tx, ty, 0);
                    entry.View.Size = new Size(tw, th, 0);
                    entry.View.Opacity = entry.ResourcePending ? 0f : targetAlpha;
                    if (!entry.ResourcePending)
                        SetVisible(entry, false);
                    entry.TargetX = tx; entry.TargetY = ty; entry.TargetW = tw; entry.TargetH = th; entry.TargetAlpha = targetAlpha;
                    entry.AnimPos = entry.AnimSize = entry.AnimAlpha = false;
                    entry.FinishAtMs = 0;
                    if (entry.CornerOverlay != null)
                    {
                        entry.CornerOverlay.Position = new Position(tx, ty, 0);
                        entry.CornerOverlay.Size = new Size(tw, th, 0);
                        entry.CornerOverlay.Opacity = targetAlpha;
                    }
                }
                else
                {
                    entry.View.Position = new Position(sx, sy, 0);
                    entry.View.Size = new Size(sw, sh, 0);
                    entry.View.Opacity = sa;
                    SetVisible(entry, true);
                    entry.TargetX = tx; entry.TargetY = ty; entry.TargetW = tw; entry.TargetH = th; entry.TargetAlpha = targetAlpha;

                    var posDiff = sx != tx || sy != ty;
                    var sizeDiff = entry.Role != ViewRole.Text && (sw != tw || sh != th);
                    var alphaDiff = Math.Abs(sa - targetAlpha) > 0.001f && !(entry.Key == activeHeroBgKey && !screenChanged);
                    if (entry.Role == ViewRole.Text && (sw != tw || sh != th))
                        entry.View.Size = new Size(tw, th, 0);
                    if (duration > 0 && (posDiff || sizeDiff || alphaDiff))
                    {
                        var b = ensureBatch(duration);
                        if (posDiff) b.AnimateTo(entry.View, "Position", new Position(tx, ty, 0), 0, duration, MoveCurve);
                        if (sizeDiff) b.AnimateTo(entry.View, "Size", new Size(tw, th, 0), 0, duration, MoveCurve);
                        if (alphaDiff) b.AnimateTo(entry.View, "Opacity", targetAlpha, 0, duration, sa < targetAlpha ? FadeInCurve : FadeOutCurve);
                        entry.AnimPos = posDiff;
                        entry.AnimSize = sizeDiff;
                        entry.AnimAlpha = alphaDiff;
                        entry.FinishAtMs = now + duration;
                        counters.Animated++;
                        if (entry.CornerOverlay != null)
                        {
                            entry.CornerOverlay.Position = new Position(sx, sy, 0);
                            entry.CornerOverlay.Size = new Size(sw, sh, 0);
                            entry.CornerOverlay.Opacity = sa;
                            if (posDiff) b.AnimateTo(entry.CornerOverlay, "Position", new Position(tx, ty, 0), 0, duration, MoveCurve);
                            if (sizeDiff) b.AnimateTo(entry.CornerOverlay, "Size", new Size(tw, th, 0), 0, duration, MoveCurve);
                            if (alphaDiff) b.AnimateTo(entry.CornerOverlay, "Opacity", targetAlpha, 0, duration, sa < targetAlpha ? FadeInCurve : FadeOutCurve);
                        }
                    }
                    else
                    {
                        entry.View.Position = new Position(tx, ty, 0);
                        entry.View.Size = new Size(tw, th, 0);
                        entry.View.Opacity = targetAlpha;
                        entry.AnimPos = entry.AnimSize = entry.AnimAlpha = false;
                        entry.FinishAtMs = 0;
                        if (entry.CornerOverlay != null)
                        {
                            entry.CornerOverlay.Position = new Position(tx, ty, 0);
                            entry.CornerOverlay.Size = new Size(tw, th, 0);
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
                // Resume any property that was still mid-flight when CancelActiveBatch() ran — and if its deadline
                // already passed before OnBatchFinished fired (e.g. render thread stalled during AVPlay teardown),
                // snap it to its target so EndActions.Cancel never leaves bands, scrims or card panels frozen mid-fade.
                var resumePos = interrupted && entry.AnimPos && entry.FinishAtMs > now;
                var resumeSize = interrupted && entry.AnimSize && entry.FinishAtMs > now;
                var resumeAlpha = interrupted && entry.AnimAlpha && entry.FinishAtMs > now;
                var expiredPos = interrupted && entry.AnimPos && entry.FinishAtMs <= now;
                var expiredSize = interrupted && entry.AnimSize && entry.FinishAtMs <= now;
                var expiredAlpha = interrupted && entry.AnimAlpha && entry.FinishAtMs <= now;
                var anyChange = posChanged || sizeChanged || alphaChanged;
                var anyResume = resumePos || resumeSize || resumeAlpha;
                var anyExpired = expiredPos || expiredSize || expiredAlpha;

                var wantsVisibleNow = !entry.Occluded && ShouldBeVisible(entry, node, targetAlpha);
                var visibilityChanged = !entry.ResourcePending && wantsVisibleNow != entry.Visible;
                if (anyChange || anyResume || anyExpired || visibilityChanged)
                {
                    var wantsVisible = wantsVisibleNow;
                    var duration = ReducedMotion || (!anyChange && !anyResume) ? 0 : anyChange ? node.MoveMs : (int)Math.Max(16, entry.FinishAtMs - now);

                    if (entry.ResourcePending)
                    {
                        // Decoding in progress: keep shown at Opacity=0 so DALi completes upload, update geometry only.
                        if (posChanged || resumePos || expiredPos) entry.View.Position = new Position(tx, ty, 0);
                        if (sizeChanged || resumeSize || expiredSize) entry.View.Size = new Size(tw, th, 0);
                        entry.View.Opacity = 0f;
                        entry.TargetX = tx; entry.TargetY = ty; entry.TargetW = tw; entry.TargetH = th; entry.TargetAlpha = targetAlpha;
                        entry.AnimPos = entry.AnimSize = entry.AnimAlpha = false;
                        entry.FinishAtMs = 0;
                    }
                    else if (!wantsVisible && !entry.Visible)
                    {
                        // Already hidden and stays hidden (e.g. occluded :ph/:alt or Opacity=0 caption): jump cleanly with zero GPU animation.
                        if (posChanged || resumePos || expiredPos) entry.View.Position = new Position(tx, ty, 0);
                        if (sizeChanged || resumeSize || expiredSize) entry.View.Size = new Size(tw, th, 0);
                        if (alphaChanged || resumeAlpha || expiredAlpha) entry.View.Opacity = targetAlpha;
                        // The corner overlay jumps with its image: otherwise it is shown later at the stale place (a reveal
                        // without a move does not touch its geometry) or glides from there while the image glides from here.
                        if (entry.CornerOverlay != null)
                        {
                            if (posChanged || resumePos || expiredPos) entry.CornerOverlay.Position = new Position(tx, ty, 0);
                            if (sizeChanged || resumeSize || expiredSize) entry.CornerOverlay.Size = new Size(tw, th, 0);
                            if (alphaChanged || resumeAlpha || expiredAlpha) entry.CornerOverlay.Opacity = targetAlpha;
                        }
                        entry.TargetX = tx; entry.TargetY = ty; entry.TargetW = tw; entry.TargetH = th; entry.TargetAlpha = targetAlpha;
                        entry.AnimPos = entry.AnimSize = entry.AnimAlpha = false;
                        entry.FinishAtMs = 0;
                    }
                    else if (duration > 0)
                    {
                        var animPos = posChanged || resumePos;
                        var animSize = entry.Role != ViewRole.Text && (sizeChanged || resumeSize);
                        var animAlpha = (alphaChanged || resumeAlpha) && !(entry.Key == activeHeroBgKey && heroFadeRunning);
                        if (entry.Role == ViewRole.Text && (sizeChanged || resumeSize || expiredSize))
                            entry.View.Size = new Size(tw, th, 0);
                        if (expiredPos && !animPos) entry.View.Position = new Position(tx, ty, 0);
                        if (expiredSize && !animSize && entry.Role != ViewRole.Text) entry.View.Size = new Size(tw, th, 0);
                        if (expiredAlpha && !animAlpha && !(entry.Key == activeHeroBgKey && heroFadeRunning)) entry.View.Opacity = targetAlpha;
                        if (entry.CornerOverlay != null)
                        {
                            if (expiredPos && !animPos) entry.CornerOverlay.Position = new Position(tx, ty, 0);
                            if (expiredSize && !animSize) entry.CornerOverlay.Size = new Size(tw, th, 0);
                            if (expiredAlpha && !animAlpha) entry.CornerOverlay.Opacity = targetAlpha;
                        }

                        if (animPos || animSize || animAlpha)
                        {
                            if (wantsVisible)
                                SetVisible(entry, true);
                            else if (targetAlpha <= 0.001f)
                                hideOnBatchEnd.Add(entry);

                            var b = ensureBatch(duration);
                            var fadeCurve = targetAlpha >= entry.TargetAlpha ? FadeInCurve : FadeOutCurve;
                            if (animPos) b.AnimateTo(entry.View, "Position", new Position(tx, ty, 0), 0, duration, MoveCurve);
                            if (animSize) b.AnimateTo(entry.View, "Size", new Size(tw, th, 0), 0, duration, MoveCurve);
                            if (animAlpha) b.AnimateTo(entry.View, "Opacity", targetAlpha, 0, duration, fadeCurve);
                            if (entry.CornerOverlay != null && entry.Loaded == true && !entry.ResourcePending && node.CornerMask != null && node.EffectiveRadius > 0)
                            {
                                if (animPos) b.AnimateTo(entry.CornerOverlay, "Position", new Position(tx, ty, 0), 0, duration, MoveCurve);
                                if (animSize) b.AnimateTo(entry.CornerOverlay, "Size", new Size(tw, th, 0), 0, duration, MoveCurve);
                                if (animAlpha) b.AnimateTo(entry.CornerOverlay, "Opacity", targetAlpha, 0, duration, fadeCurve);
                            }
                            entry.AnimPos = animPos;
                            entry.AnimSize = animSize;
                            entry.AnimAlpha = animAlpha;
                            entry.FinishAtMs = now + duration;
                            counters.Animated++;
                        }
                        else
                        {
                            SetVisible(entry, wantsVisible);
                            entry.AnimPos = entry.AnimSize = entry.AnimAlpha = false;
                            entry.FinishAtMs = 0;
                        }
                        entry.TargetX = tx; entry.TargetY = ty; entry.TargetW = tw; entry.TargetH = th; entry.TargetAlpha = targetAlpha;
                        counters.Updated++;
                    }
                    else
                    {
                        if (posChanged || resumePos || expiredPos) entry.View.Position = new Position(tx, ty, 0);
                        if (sizeChanged || resumeSize || expiredSize) entry.View.Size = new Size(tw, th, 0);
                        if ((alphaChanged || resumeAlpha || expiredAlpha) && !(entry.Key == activeHeroBgKey && heroFadeRunning))
                            entry.View.Opacity = targetAlpha;
                        if (entry.CornerOverlay != null)
                        {
                            if (posChanged || resumePos || expiredPos) entry.CornerOverlay.Position = new Position(tx, ty, 0);
                            if (sizeChanged || resumeSize || expiredSize) entry.CornerOverlay.Size = new Size(tw, th, 0);
                            if (alphaChanged || resumeAlpha || expiredAlpha) entry.CornerOverlay.Opacity = targetAlpha;
                        }
                        entry.TargetX = tx; entry.TargetY = ty; entry.TargetW = tw; entry.TargetH = th; entry.TargetAlpha = targetAlpha;
                        entry.AnimPos = entry.AnimSize = entry.AnimAlpha = false;
                        entry.FinishAtMs = 0;
                        SetVisible(entry, wantsVisible);
                        counters.Updated++;
                    }
                }
                else if (contentChanged)
                {
                    counters.Updated++;
                }
            }

            if (entry.Role == ViewRole.Image && !node.Contain && !node.Stretch && entry.Loaded == true && entry.ImageW > 0 && entry.ImageH > 0)
            {
                if (first || last.W != node.W || last.H != node.H || last.CropX != node.CropX || last.CropY != node.CropY)
                    ((ImageView)entry.View).PixelArea = CoverPixelArea(entry.ImageW, entry.ImageH, node.W, node.H, node.CropX, node.CropY);
            }

            entry.Applied = node;
        }

        private bool ShouldBeVisible(Entry entry, UiNode node, float targetAlpha)
        {
            if (targetAlpha <= 0.001f)
                return false;
            if (entry.Role == ViewRole.RoundedBox && ParseColor(node.Fill).A <= 0.001f)
                return false;
            if (entry.Role == ViewRole.Image && IsRemoteImage(node.ImageUrl) && (entry.Loaded != true || entry.ResourcePending))
                return false;
            return true;
        }

        private static bool IsRemoteImage(string url) =>
            !string.IsNullOrEmpty(url) && !url.StartsWith("file://", StringComparison.Ordinal)
            && !UiGlyphs.IsGlyph(url, out _) && !UiGlyphs.IsShadow(url, out _, out _);

        /// Stretched 1x256 / 256x1 alpha ramp PNG (Atlasing=false, SynchronousLoading=true): seamless fade to 0 alpha
        /// at box edges (avoids the faint edge seam DALi's GradientVisual produces on Tizen 5.0 TVs).
        private void ApplyGradient(View view, UiNode node)
        {
            var from = ParseColor(node.Fill);
            var to = ParseColor(node.Color);
            var descending = from.A > to.A;
            var rgb = from.A >= to.A ? from : to;
            var maxAlpha = Math.Max(from.A, to.A);
            var vis = new ImageVisual
            {
                URL = assets.Ramp(node.Vertical, descending),
                Atlasing = false,
                SynchronousLoading = true,
                LoadPolicy = LoadPolicyType.Immediate,
                MixColor = new Color(rgb.R, rgb.G, rgb.B, maxAlpha),
                Opacity = maxAlpha,
            };
            view.Background = vis.OutputVisualMap;
        }

        private bool UpdateImage(Entry entry, UiNode node, bool first, UiNode last)
        {
            var img = (ImageView)entry.View;
            var sourceChanged = first || entry.ImageUrl != node.ImageUrl;
            var tintChanged = first || last.Fill != node.Fill;

            if (sourceChanged || (tintChanged && (UiGlyphs.IsGlyph(node.ImageUrl, out _) || UiGlyphs.IsShadow(node.ImageUrl, out _, out _))))
            {
                entry.ImageUrl = node.ImageUrl;

                if (UiGlyphs.IsGlyph(node.ImageUrl, out var glyph))
                {
                    var path = assets.Glyph(glyph);
                    entry.LocalPath = path;
                    var c = node.Fill != null ? ParseColor(node.Fill) : new Color(1f, 1f, 1f, 1f);
                    var vis = new ImageVisual
                    {
                        URL = path,
                        Atlasing = false,
                        SynchronousLoading = true,
                        LoadPolicy = LoadPolicyType.Immediate,
                        MixColor = c,
                        Opacity = c.A,
                    };
                    img.ImageMap = vis.OutputVisualMap;
                    entry.Loaded = true;
                }
                else if (UiGlyphs.IsShadow(node.ImageUrl, out var sr, out var ss))
                {
                    var path = assets.Shadow(sr, ss);
                    var b = sr + ss;
                    entry.LocalPath = path;
                    var c = node.Fill != null ? ParseColor(node.Fill) : new Color(1f, 1f, 1f, 1f);
                    var nv = new NPatchVisual
                    {
                        URL = path,
                        Border = new Rectangle(b, b, b, b),
                        MixColor = c,
                        Opacity = c.A,
                    };
                    img.ImageMap = nv.OutputVisualMap;
                    entry.Loaded = true;
                }
                else if (node.ImageUrl != null && node.ImageUrl.StartsWith("file://", StringComparison.Ordinal))
                {
                    entry.ImageW = entry.ImageH = 0;
                    entry.Opaque = null;
                    var path = node.ImageUrl.Substring(7);
                    entry.LocalPath = path;
                    ApplyLocalImage(entry, img, path, node, waitResourceReady: false);
                    entry.Loaded = true;
                }
                else
                {
                    FinishResourcePending(entry);
                    entry.ImageW = entry.ImageH = 0;
                    entry.Opaque = null;
                    entry.Loaded = null;
                    SetVisible(entry, false);
                    LoadRemoteImage(entry, img, node, node.ImageUrl);
                }
            }

            // Single hollow 9-patch corner overlay for rounded card images (1 object instead of 4).
            var r = !TvUiDevFlags.SkipGradients && !TvUiDevFlags.PlainBoxes && node.CornerMask != null ? node.EffectiveRadius : 0;
            if (r > 0)
            {
                if (entry.CornerOverlay == null)
                {
                    entry.CornerOverlay = MakeBaseView(node.X, node.Y, node.W, node.H);
                    AddToStage(entry.CornerOverlay);
                    entry.Fresh = true;
                }
                if (entry.CornerRadius != r || entry.CornerColor != node.CornerMask)
                {
                    entry.CornerRadius = r;
                    entry.CornerColor = node.CornerMask;
                    var mc = ParseColor(node.CornerMask);
                    var nv = new NPatchVisual
                    {
                        URL = assets.CornerFrame(r),
                        Border = new Rectangle(r, r, r, r),
                        BorderOnly = true,
                        MixColor = mc,
                        Opacity = mc.A,
                    };
                    entry.CornerOverlay.Background = nv.OutputVisualMap;
                }
                if (entry.Loaded == true && !entry.ResourcePending && entry.Visible)
                    entry.CornerOverlay.Show();
                else
                    entry.CornerOverlay.Hide();
            }
            else if (entry.CornerOverlay != null)
            {
                entry.CornerOverlay.Hide();
            }

            return sourceChanged || tintChanged;
        }

        private void HookResourceReady(Entry entry)
        {
            if (entry.Role != ViewRole.Image || !(entry.View is ImageView img))
                return;
            img.ResourceReady += (s, e) =>
            {
                if (!entry.ResourcePending)
                    return;
                FinishResourcePending(entry);
                if (lifetime.IsCancellationRequested || entry.Parked || entry.Exiting)
                    return;
                // NEVER show an ImageView whose texture did not reach Ready (showing an unready ImageView on
                // Tizen 5.0 Mali samples whatever texture was last bound on GL unit 0!).
                if (img.LoadingStatus != ImageView.LoadingStatusType.Ready)
                {
                    SetVisible(entry, false);
                    return;
                }
                RevealReadyImage(entry, img);
            };
        }

        private void RevealReadyImage(Entry entry, ImageView img)
        {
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
                entry.CornerOverlay.Position = new Position(entry.TargetX, entry.TargetY, 0);
                entry.CornerOverlay.Size = new Size(entry.TargetW, entry.TargetH, 0);
                entry.CornerOverlay.Opacity = entry.TargetAlpha;
                entry.CornerOverlay.Show();
            }
            HideOccludedFallbacks(entry.Key);
        }

        private void FinishResourcePending(Entry entry)
        {
            if (!entry.ResourcePending)
                return;
            entry.ResourcePending = false;
            if (entry.CountedPending)
            {
                entry.CountedPending = false;
                Interlocked.Decrement(ref pendingImages);
            }
        }

        private void ApplyLocalImage(Entry entry, ImageView img, string path, UiNode node, bool waitResourceReady, bool countPending = false)
        {
            var dims = ReadDimensions(path);
            entry.ImageW = dims.W;
            entry.ImageH = dims.H;

            if (waitResourceReady && !entry.ResourcePending)
            {
                entry.ResourcePending = true;
                if (countPending)
                {
                    entry.CountedPending = true;
                    Interlocked.Increment(ref pendingImages);
                }
                var gen = ++entry.LoadGeneration;
                // Keep the ImageView attached & shown at Opacity=0 while DALi decodes (hidden ImageViews on
                // Tizen 5.0 can defer texture upload and never fire ResourceReady).
                img.Opacity = 0f;
                if (!entry.Visible)
                {
                    entry.Visible = true;
                    img.Show();
                }
                if (entry.CornerOverlay != null)
                    entry.CornerOverlay.Hide();
                // Safety valve: release pendingImages so launch never stalls, but NEVER reveal an unready texture.
                Task.Delay(1200, lifetime.Token).ContinueWith(t =>
                {
                    if (t.IsCanceled) return;
                    post(() =>
                    {
                        if (entry.ResourcePending && entry.LoadGeneration == gen)
                        {
                            FinishResourcePending(entry);
                            if (!entry.Parked && !entry.Exiting && img.LoadingStatus == ImageView.LoadingStatusType.Ready)
                                RevealReadyImage(entry, img);
                            else
                                SetVisible(entry, false);
                        }
                    });
                }, TaskScheduler.Default);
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
            if (!node.Contain && !node.Stretch && dims.W > 0 && dims.H > 0)
                visual.PixelArea = CoverPixelArea(dims.W, dims.H, node.W, node.H, node.CropX, node.CropY);

            img.ImageMap = visual.OutputVisualMap;
            counters.ImagesApplied++;
        }

        private static bool OnScreen(UiNode n) => n != null && n.Opacity > 0 && n.X < UiFrame.Width && n.X + n.W > 0 && n.Y < UiFrame.Height && n.Y + n.H > 0;

        private void LoadRemoteImage(Entry entry, ImageView img, UiNode node, string url)
        {
            if (string.IsNullOrEmpty(url))
                return;
            var trackPending = OnScreen(node);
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
                        var fitted = node.W <= ImageTrim.CardLogoW && node.H <= ImageTrim.CardLogoH ? FittedLogo(path) : null;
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
                        if (lifetime.IsCancellationRequested || entry.ImageUrl != url)
                        {
                            if (trackPending) Interlocked.Decrement(ref pendingImages);
                            return;
                        }
                        entry.LocalPath = path;
                        entry.ImageW = dims.W;
                        entry.ImageH = dims.H;
                        entry.Opaque = opaque;
                        entry.Loaded = true;
                        var current = entry.Node ?? node;
                        if (current.Contain && dims.W > 0 && dims.H > 0)
                        {
                            var fit = ImageTrim.Fit(current.X, current.Y, current.W, current.H, dims.W, dims.H, opaque, current.AnchorBottom);
                            entry.TargetX = fit.X; entry.TargetY = fit.Y; entry.TargetW = Math.Max(0, fit.W); entry.TargetH = Math.Max(0, fit.H);
                            img.Position = new Position(entry.TargetX, entry.TargetY, 0);
                            img.Size = new Size(entry.TargetW, entry.TargetH, 0);
                        }
                        // Keep pendingImages non-zero until DALi's async loader finishes decoding (ResourceReady),
                        // so the launch intro waits until visible Home textures are actually ready on the GPU.
                        var waitReady = !entry.Parked;
                        ApplyLocalImage(entry, img, path, current, waitResourceReady: waitReady, countPending: trackPending && waitReady);
                        if (trackPending) Interlocked.Decrement(ref pendingImages);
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
                        if (entry.Key == activeHeroBgKey)
                            post(RetireHeldHeroBg);
                    }
                }
            }, TaskScheduler.Default);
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
                && Math.Abs(ph.TargetW - art.TargetW) <= 2 && Math.Abs(ph.TargetH - art.TargetH) <= 2)
            {
                ph.Occluded = true;
                SetVisible(ph, false);
            }
        }

        private string FittedLogo(string path)
        {
            if (fittedLogos.TryGetValue(path, out var known) && (known == null || File.Exists(known)))
                return known;
            var fitted = ImageTrim.FittedCopy(path);
            if (fitted != null)
            {
                long bytes = 0;
                try { bytes = new FileInfo(fitted).Length; } catch (Exception) { }
                posters.AttachDerived(path, fitted, bytes);
            }
            if (fittedLogos.Count > 2000)
                fittedLogos.Clear();
            fittedLogos[path] = fitted;
            return fitted;
        }

        private bool UpdateText(Entry entry, UiNode node, bool first, UiNode last)
        {
            var isRich = UiRichText.Has(node);
            // Backed plain text (the subtitle cue) also depends on its box: the line clamp below and the backing pill's measured
            // size (entry.ImageW/ImageH) are computed for node.W x node.H. A cue that stays up while a side sheet opens
            // keeps its text but narrows from 1280 to ~520 px, so it must be clamped and measured again (it kept the
            // one-line pill of the wide box while its text re-wrapped onto three lines). Plain wrapped text (a poster's
            // :alt title growing with focus) is left alone: re-setting it on every focus move costs the held-key path.
            var sameBox = first || isRich || node.Fill == null || (last.W == node.W && last.H == node.H);
            var same = !first && sameBox && last.Text == node.Text && last.FontSize == node.FontSize && last.Color == node.Color
                && last.Bold == node.Bold && last.Align == node.Align && last.Wrap == node.Wrap
                && last.Outline == node.Outline && last.Stroke == node.Stroke && last.Rtl == node.Rtl
                && last.TextDir == node.TextDir && last.Fill == node.Fill && last.LineHeight.Equals(node.LineHeight)
                && UiTextRun.SameRuns(last.Runs, node.Runs);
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
            }

            if (first || last.FontSize != node.FontSize)
                label.PixelSize = node.FontSize;
            if (first || last.Color != node.Color)
                label.TextColor = ParseColor(node.Color);
            if (first || last.Wrap != node.Wrap || last.Fill != node.Fill)
            {
                label.MultiLine = node.Wrap;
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

            if (first || last.Fill != node.Fill)
            {
                var bg = node.Fill != null ? ParseColor(node.Fill) : new Color(0f, 0f, 0f, 0f);
                if (bg.A <= 0.001f)
                {
                    label.Background = emptyMap;
                    label.BackgroundColor = new Color(0f, 0f, 0f, 0f);
                }
                else
                {
                    const int r = 10;
                    var nv = new NPatchVisual
                    {
                        URL = assets.RoundedRect(r),
                        Border = new Rectangle(r, r, r, r),
                        MixColor = bg,
                        Opacity = bg.A,
                    };
                    label.Background = nv.OutputVisualMap;
                }
            }

            if (first || last.Outline != node.Outline || last.Stroke != node.Stroke || (node.Outline && last.FontSize != node.FontSize))
            {
                if (node.Stroke != null)
                {
                    var outline = new PropertyMap();
                    outline.Add("color", new PropertyValue(ParseColor(node.Stroke)));
                    outline.Add("width", new PropertyValue(4.0f));
                    label.Outline = outline;
                    label.Shadow = emptyMap;
                }
                else if (node.Outline)
                {
                    var outline = new PropertyMap();
                    outline.Add("color", new PropertyValue(new Color(0f, 0f, 0f, 1f)));
                    outline.Add("width", new PropertyValue((float)Math.Max(2.0, Math.Min(4.5, node.FontSize * 0.065))));
                    label.Outline = outline;
                    label.Shadow = subtitleShadow;
                }
                else if (!first)
                {
                    label.Outline = emptyMap;
                    label.Shadow = emptyMap;
                }
            }

            var text = (node.Text ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
            if (node.Wrap && text.IndexOf('\n') < 0)
                text = UiFormat.ClampLines(text, node.W, node.FontSize, UiFormat.LinesIn(node.H, node.FontSize));
            if (node.Rtl && text.Length > 0)
                text = string.Join("\n", text.Split('\n').Select(line => UiFormat.IsRtl(line) ? "\u200F" + line + "\u200F" : line));
            label.Text = text;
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
            counters.TextSet++;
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

            label.BackgroundColor = node.Fill != null ? ParseColor(node.Fill) : new Color(0f, 0f, 0f, 0f);

            var outlineRun = NuiRichMarkup.PrimaryOutline(runs);
            if (outlineRun != null)
            {
                var outline = new PropertyMap();
                outline.Add("color", new PropertyValue(ParseColor(outlineRun.OutlineColor)));
                outline.Add("width", new PropertyValue((float)Math.Max(0.5, Math.Min(12.0, outlineRun.OutlineWidth))));
                label.Outline = outline;
            }
            else
                label.Outline = emptyMap;

            var shadowRun = NuiRichMarkup.PrimaryShadow(runs);
            if (shadowRun != null)
            {
                var d = (float)Math.Max(0.5, Math.Min(24.0, shadowRun.ShadowDepth));
                var shadow = new PropertyMap();
                shadow.Add("color", new PropertyValue(ParseColor(shadowRun.ShadowColor)));
                shadow.Add("offset", new PropertyValue(new Vector2(d, d)));
                label.Shadow = shadow;
            }
            else
                label.Shadow = emptyMap;

            if (NuiRichMarkup.AllUnderlined(runs))
            {
                var ul = new PropertyMap();
                ul.Add("enable", new PropertyValue("true"));
                ul.Add("color", new PropertyValue(ParseColor(firstRun.Color ?? "#FFFFFFFF")));
                label.Underline = ul;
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

        private void AddToStage(View view) => stage.Add(view);
        private void RemoveFromStage(View view) { try { stage.Remove(view); } catch (Exception) { } }

        private static bool IsCardRoundedGradient(Entry e, string prefix) =>
            e != null && e.Role == ViewRole.Gradient && e.Node != null && e.Node.EffectiveRadius > 0
            && e.Key.Length > prefix.Length + 1 && e.Key.StartsWith(prefix, StringComparison.Ordinal) && e.Key[prefix.Length] == ':';

        /// Dense 0-based SiblingOrder assignment matching DALi's child-array index semantics:
        /// parked views stay hidden on stage at index 0, background sits above them, and active views sit in exact order above that.
        /// Defers a card :art CornerOverlay past immediately-following rounded gradients (:tint, :ink, :scrim).
        private int lastBaseOrder = -1;

        private void RestackDense(List<string> order)
        {
            var baseZ = parkOrder.Count;
            for (var p = parkOrder.First; p != null; p = p.Next)
                if (p.Value.Value.CornerOverlay != null)
                    baseZ++;

            var same = baseZ == lastBaseOrder && order.Count == lastOrder.Count;
            var diffAt = 0;
            if (same)
            {
                for (var i = 0; i < order.Count; i++)
                {
                    if (order[i] != lastOrder[i] || (entries.TryGetValue(order[i], out var e) && e.Fresh))
                    {
                        same = false;
                        diffAt = i;
                        break;
                    }
                }
            }
            else if (baseZ == lastBaseOrder)
            {
                var min = Math.Min(order.Count, lastOrder.Count);
                while (diffAt < min && order[diffAt] == lastOrder[diffAt] && !(entries.TryGetValue(order[diffAt], out var e) && e.Fresh))
                    diffAt++;
            }

            if (!same)
            {
                if (baseZ != lastBaseOrder)
                    background.SiblingOrder = baseZ;
                var z = baseZ + 1;
                Entry deferredCorner = null;
                string deferredPrefix = null;
                for (var i = 0; i < order.Count; i++)
                {
                    if (!entries.TryGetValue(order[i], out var entry))
                        continue;
                    if (deferredCorner != null && !IsCardRoundedGradient(entry, deferredPrefix))
                    {
                        if (deferredCorner.OverlaySiblingOrder != z || deferredCorner.Fresh || i >= diffAt)
                        {
                            deferredCorner.CornerOverlay.SiblingOrder = z;
                            deferredCorner.OverlaySiblingOrder = z;
                        }
                        z++;
                        deferredCorner = null;
                        deferredPrefix = null;
                    }
                    if (i >= diffAt || entry.Fresh || entry.SiblingOrder != z)
                    {
                        entry.View.SiblingOrder = z;
                        entry.SiblingOrder = z;
                        counters.Restacked++;
                    }
                    z++;
                    if (entry.CornerOverlay != null)
                    {
                        if (entry.Key.EndsWith(":art", StringComparison.Ordinal))
                        {
                            deferredCorner = entry;
                            deferredPrefix = entry.Key.Substring(0, entry.Key.Length - 4);
                        }
                        else
                        {
                            if (i >= diffAt || entry.Fresh || entry.OverlaySiblingOrder != z)
                            {
                                entry.CornerOverlay.SiblingOrder = z;
                                entry.OverlaySiblingOrder = z;
                            }
                            z++;
                        }
                    }
                    entry.Fresh = false;
                }
                if (deferredCorner != null)
                {
                    deferredCorner.CornerOverlay.SiblingOrder = z;
                    deferredCorner.OverlaySiblingOrder = z;
                }
                lastBaseOrder = baseZ;
            }

            spareOrder = lastOrder;
            lastOrder = order;
        }

        // ---- parking ----

        private static bool IsPicture(Entry e) => e.Role == ViewRole.Image && IsRemoteImage(e.ImageUrl);

        private void Park(string key, Entry entry)
        {
            FinishResourcePending(entry);
            var picture = IsPicture(entry);
            if (key == HoleKey || picture && (entry.Loaded != true || (long)entry.ImageW * entry.ImageH > 400_000))
            {
                DestroyView(entry);
                return;
            }
            // Keep hidden on stage at index 0 (never detach/reattach ImageViews across stage on Tizen 5.0 DALi).
            SetVisible(entry, false);
            entry.View.SiblingOrder = 0;
            if (entry.CornerOverlay != null)
                entry.CornerOverlay.SiblingOrder = 0;
            entry.Parked = true;
            entry.Fresh = true;
            entry.Exiting = false;
            entry.AnimPos = entry.AnimSize = entry.AnimAlpha = false;
            entry.FinishAtMs = 0;
            entry.SiblingOrder = 0;
            entry.OverlaySiblingOrder = 0;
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

        private Entry Unpark(string key, ViewRole role)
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
            if (entry.Role != role)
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

        private void DestroyView(Entry entry)
        {
            // Detach from stage only; let GC collect the managed wrapper after DALi's render thread finishes any in-flight frame.
            if (entry.CornerOverlay != null)
            {
                RemoveFromStage(entry.CornerOverlay);
                entry.CornerOverlay = null;
            }
            if (entry.View != null)
            {
                RemoveFromStage(entry.View);
            }
        }

        // ---- helpers ----

        private static Vector4 CoverPixelArea(int iw, int ih, int bw, int bh, double cropX, double cropY)
        {
            if (iw <= 0 || ih <= 0 || bw <= 0 || bh <= 0)
                return new Vector4(0f, 0f, 1f, 1f);
            double imgAspect = (double)iw / ih, boxAspect = (double)bw / bh;
            double vw = 1, vh = 1, px = 0, py = 0;
            if (imgAspect > boxAspect)
            {
                vw = boxAspect / imgAspect;
                px = (1 - vw) * cropX;
            }
            else if (boxAspect > imgAspect)
            {
                vh = imgAspect / boxAspect;
                py = (1 - vh) * cropY;
            }
            return new Vector4((float)px, (float)py, (float)vw, (float)vh);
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

        internal Color ParseColor(string hex)
        {
            if (string.IsNullOrEmpty(hex))
                return new Color(0f, 0f, 0f, 0f);
            if (colorCache.TryGetValue(hex, out var cached))
                return cached;
            if (hex[0] != '#' || hex.Length < 7)
                return new Color(0f, 0f, 0f, 0f);
            float Part(int at) => (Hex(hex[at]) * 16 + Hex(hex[at + 1])) / 255f;
            var a = hex.Length >= 9 ? Part(7) : 1f;
            var c = new Color(Part(1), Part(3), Part(5), a);
            if (colorCache.Count > 512)
                colorCache.Clear();
            colorCache[hex] = c;
            return c;
        }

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
                list.Add(new
                {
                    z = e.SiblingOrder,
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
            CancelActiveBatch(clock.ElapsedMilliseconds);
            try
            {
                if (heroFadeRunning) heroFadeAnim.Stop(Animation.EndActions.Cancel);
                heroFadeAnim.Clear();
            }
            catch (Exception) { }
            heroFadeRunning = false;
            heroFadeAnim.Finished -= OnHeroFadeFinished;
            batchAnim.Finished -= OnBatchFinished;
            trailers.Hide();
            lifetime.Cancel();
            foreach (var entry in entries.Values.ToList())
                DestroyView(entry);
            entries.Clear();
            while (parkOrder.First != null)
                DropParked(parkOrder.First);
            RemoveFromStage(background);
            window.Remove(stage);
        }
    }
}
#endif
