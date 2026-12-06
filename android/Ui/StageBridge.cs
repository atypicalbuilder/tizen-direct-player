using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Org.Dudi.Direct.UI;
using Ru7100.Core.Ui;

namespace Ru7100.Droid.Ui
{
    /// Packs target frames for the Java stage (android/Java/MotionStage.java): one ApplyTarget call per layout change
    /// with plain arrays (keys as int ids, so no strings cross per frame), then one BindContent call for the nodes
    /// whose content signature changed. Main thread only. The arrays are reused; JNI copies them back after each call,
    /// which for int/long/float/double arrays allocates nothing on the managed side.
    internal sealed class StageBridge
    {
        // MotionStage constants (kept in step with the Java class).
        public const int KindBox = 0, KindText = 1, KindImage = 2, KindTrailer = 3, KindGradient = 4, KindGlyph = 5, KindShadow = 6;
        private const int MotionInts = 8, ContentInts = 10, ContentFloats = 2;
        private const int FlagFill = 1, FlagStroke = 2, FlagBold = 4, FlagWrap = 8, FlagOutline = 16, FlagContain = 32,
            FlagAnchorBottom = 64, FlagAnchorRight = 128, FlagVertical = 256, FlagRtl = 512, FlagClamp = 1024, FlagFrameRtl = 2048,
            FlagRuns = 4096;
        // Rich text runs (MotionStage.bindRuns): per run text length, font size, colour, outline colour, shadow colour and
        // flags; outline width, shadow depth and blur.
        private const int RunInts = 6, RunFloats = 4;
        private const int RunBold = 1, RunItalic = 2, RunUnderline = 4, RunStrike = 8;
        private const int FrameBackground = 1, FrameRtlFlag = 2, FrameReducedMotion = 4;

        private readonly MotionStage stage;
        /// Ids handed out since the last sweep before the next one runs (Sweep).
        public const int SweepAfterNewIds = 1024;

        private readonly Dictionary<string, int> ids = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly List<string> names = new List<string>();   // null: freed
        private readonly Stack<int> freeIds = new Stack<int>();
        private int newSinceSweep;
        private int screenId = -1;
        private int[] liveBuffer = new int[0];
        private bool[] keep = new bool[0];
        private int[] freedBuffer = new int[0];
        private readonly List<int> newIds = new List<int>();
        private readonly StringBuilder newNames = new StringBuilder();
        private readonly HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<int, UiNode> byKey = new Dictionary<int, UiNode>();

        /// The deduplicated nodes of the last target, in the order sent (index = node index in the stage).
        public readonly List<UiNode> Nodes = new List<UiNode>();
        private readonly List<int> nodeKinds = new List<int>();
        private readonly List<string> shownText = new List<string>();
        private readonly List<bool> clamps = new List<bool>();

        private int[] keys = new int[256], kinds = new int[256], motion = new int[256 * MotionInts], need = new int[256];
        private double[] opacity = new double[256];
        private long[] hashes = new long[256];
        private int[] contentInts = new int[64 * ContentInts];
        private float[] contentFloats = new float[64 * ContentFloats];
        private long[] contentHashes = new long[64];
        private readonly StringBuilder contentStrings = new StringBuilder();
        private int[] runHeads = new int[16], runInts = new int[32 * RunInts];
        private float[] runFloats = new float[32 * RunFloats];
        private readonly StringBuilder runTexts = new StringBuilder();

        public bool FrameRtl { get; private set; }
        public int TextBinds { get; private set; }

        public StageBridge(MotionStage stage) { this.stage = stage; }

        public int KeyId(string key)
        {
            if (key == null)
                return -1;
            if (ids.TryGetValue(key, out var id))
                return id;
            if (freeIds.Count > 0)
            {
                id = freeIds.Pop();
                names[id] = key;
            }
            else
            {
                id = names.Count;
                names.Add(key);
            }
            ids[key] = id;
            newSinceSweep++;
            newIds.Add(id);
            if (newNames.Length > 0) newNames.Append('\0');
            newNames.Append(key);
            return id;
        }

        /// The id of a known key, without handing out a new one (-1: unknown).
        public int FindKeyId(string key) => key != null && ids.TryGetValue(key, out var id) ? id : -1;

        public string KeyName(int id) => id >= 0 && id < names.Count ? names[id] : null;

        /// Ids in use: handed out and not freed.
        public int LiveIds => names.Count - freeIds.Count;

        public bool SweepDue => newSinceSweep >= SweepAfterNewIds;

        /// Frees the ids of keys that left (cards scrolled past, search results replaced), so the id tables on both
        /// sides of the bridge stay as large as what is on screen rather than everything ever shown. Keeps every id
        /// of the last target, its screen key, the stage's live set (exiting tracks, the watched trailer and the
        /// video's anchor) and `pinned`. Main thread, right after Apply. `freed` receives the ids freed.
        public void Sweep(int pinned, List<int> freed)
        {
            freed.Clear();
            newSinceSweep = 0;
            var live = stage.LiveKeys(liveBuffer);
            if (live < 0)
            {
                liveBuffer = new int[-live + 64];
                live = stage.LiveKeys(liveBuffer);
                if (live < 0)
                    return;
            }
            if (keep.Length < names.Count)
                keep = new bool[Math.Max(names.Count, keep.Length * 2)];
            else
                Array.Clear(keep, 0, names.Count);
            for (var i = 0; i < live; i++)
                Mark(liveBuffer[i]);
            foreach (var id in byKey.Keys)
                Mark(id);
            Mark(screenId);
            Mark(pinned);
            for (var id = 0; id < names.Count; id++)
            {
                var name = names[id];
                if (name == null || keep[id])
                    continue;
                ids.Remove(name);
                names[id] = null;
                freeIds.Push(id);
                freed.Add(id);
            }
            if (freed.Count == 0)
                return;
            if (freedBuffer.Length < freed.Count)
                freedBuffer = new int[Math.Max(freed.Count, freedBuffer.Length * 2)];
            for (var i = 0; i < freed.Count; i++)
                freedBuffer[i] = freed[i];
            stage.ForgetKeys(freedBuffer, freed.Count);
        }

        private void Mark(int id)
        {
            if (id >= 0 && id < names.Count)
                keep[id] = true;
        }

        /// The target node for a key id in the last frame (null: not in it, e.g. exiting).
        public UiNode TargetOf(int keyId) => byKey.TryGetValue(keyId, out var node) ? node : null;

        public static int KindOf(UiNode n)
        {
            switch (n.Kind)
            {
                case UiNodeKind.Box: return KindBox;
                case UiNodeKind.Text: return KindText;
                case UiNodeKind.Trailer: return KindTrailer;
                case UiNodeKind.Gradient: return KindGradient;
                default:
                    if (UiGlyphs.IsGlyph(n.ImageUrl, out _)) return KindGlyph;
                    if (UiGlyphs.IsShadow(n.ImageUrl, out _, out _)) return KindShadow;
                    return KindImage;
            }
        }

        /// Retargets the stage. Returns how many nodes need content (their indices are in Need).
        public int Apply(UiFrame frame, bool reducedMotion, out int trailerIndex)
        {
            Nodes.Clear();
            nodeKinds.Clear();
            shownText.Clear();
            clamps.Clear();
            seen.Clear();
            byKey.Clear();
            trailerIndex = -1;
            FrameRtl = frame.Rtl;
            foreach (var node in frame.Nodes)
            {
                // Null keys never draw and the first of a duplicated key wins (as UiAnimator and the TV painter).
                if (node.Key == null || !seen.Add(node.Key))
                    continue;
                if (node.Kind == UiNodeKind.Trailer && trailerIndex < 0)
                    trailerIndex = Nodes.Count;
                Nodes.Add(node);
            }
            var count = Nodes.Count;
            Ensure(count);
            for (var i = 0; i < count; i++)
            {
                var n = Nodes[i];
                var kind = KindOf(n);
                nodeKinds.Add(kind);
                var id = KeyId(n.Key);
                keys[i] = id;
                byKey[id] = n;
                kinds[i] = kind;
                var at = i * MotionInts;
                motion[at] = n.X;
                motion[at + 1] = n.Y;
                motion[at + 2] = n.W;
                motion[at + 3] = n.H;
                motion[at + 4] = (int)n.Enter;
                motion[at + 5] = n.MoveMs;
                motion[at + 6] = n.EnterMs;
                motion[at + 7] = n.ExitMs;
                opacity[i] = n.Opacity;
                string shown = null;
                var clamp = false;
                if (kind == KindText)
                {
                    // What the TV shows: wrapped text cut to the lines that fit with "…" (UiFormat.ClampLines), except
                    // explicit line breaks and outlined subtitles, which are never cut (the preview's rule for those).
                    // Rich text is never cut (UiRichText); its plain Text only names it in diagnostics.
                    shown = n.Text ?? "";
                    var rich = UiRichText.Has(n);
                    if (n.Wrap && !n.Outline && !rich && shown.IndexOf('\n') < 0)
                        shown = UiFormat.ClampLines(shown, n.W, n.FontSize, UiFormat.LinesIn(n.H, n.FontSize));
                    clamp = n.Wrap && n.Fill == null && !n.Outline && !rich;
                }
                shownText.Add(shown);
                clamps.Add(clamp);
                hashes[i] = Signature(n, kind, shown, clamp);
            }
            FlushKeys();
            var screen = KeyId(frame.ScreenKey ?? "");
            screenId = screen;
            FlushKeys();
            var background = Argb(frame.Background, out var hasBackground);
            var flags = (hasBackground ? FrameBackground : 0) | (frame.Rtl ? FrameRtlFlag : 0) | (reducedMotion ? FrameReducedMotion : 0);
            var trailerId = trailerIndex >= 0 ? keys[trailerIndex] : -1;
            return stage.ApplyTarget(count, keys, kinds, motion, opacity, hashes, screen, background, flags, trailerId, need);
        }

        public int NeedAt(int i) => need[i];

        /// Binds the content of the first `count` needed nodes. `bound` receives the node indices bound.
        public void Bind(int count, List<int> bound)
        {
            bound.Clear();
            if (count <= 0)
                return;
            if (contentHashes.Length < count)
            {
                var size = Math.Max(count, contentHashes.Length * 2);
                contentInts = new int[size * ContentInts];
                contentFloats = new float[size * ContentFloats];
                contentHashes = new long[size];
            }
            contentStrings.Clear();
            runTexts.Clear();
            int richNodes = 0, runCount = 0;
            for (var r = 0; r < count; r++)
            {
                var i = need[r];
                var n = Nodes[i];
                var kind = nodeKinds[i];
                var rich = kind == KindText && UiRichText.Has(n);
                var at = r * ContentInts;
                var fill = Argb(n.Fill, out var hasFill);
                var color = Argb(n.Color, out var hasColor);
                if (!hasColor && kind == KindText)
                    color = unchecked((int)0xFFFFFFFF);   // as the TV's textblock: no colour is white
                var stroke = Argb(n.Stroke, out var hasStroke);
                var flags = (hasFill ? FlagFill : 0) | (hasStroke ? FlagStroke : 0) | (n.Bold ? FlagBold : 0) | (n.Wrap ? FlagWrap : 0)
                    | (n.Outline ? FlagOutline : 0) | (n.Contain ? FlagContain : 0) | (n.AnchorBottom ? FlagAnchorBottom : 0)
                    | (n.AnchorRight ? FlagAnchorRight : 0) | (n.Vertical ? FlagVertical : 0) | (n.Rtl ? FlagRtl : 0)
                    | (clamps[i] ? FlagClamp : 0) | (rich ? FlagRuns : 0);
                contentInts[at] = keys[i];
                contentInts[at + 1] = kind;
                contentInts[at + 2] = fill;
                contentInts[at + 3] = color;
                contentInts[at + 4] = stroke;
                contentInts[at + 5] = flags;
                contentInts[at + 6] = rich ? UiRichText.BaseSize(n) : n.FontSize;
                contentInts[at + 7] = (int)n.Align;
                contentInts[at + 8] = n.Radius;
                contentInts[at + 9] = (int)n.TextDir;
                contentFloats[r * ContentFloats] = (float)n.CropX;
                contentFloats[r * ContentFloats + 1] = (float)n.CropY;
                contentHashes[r] = hashes[i];
                if (r > 0)
                    contentStrings.Append('\0');
                string text;
                switch (kind)
                {
                    case KindText:
                        text = shownText[i];
                        TextBinds++;
                        break;
                    case KindGlyph:
                        UiGlyphs.IsGlyph(n.ImageUrl, out text);
                        break;
                    case KindImage:
                    case KindShadow:
                        text = n.ImageUrl ?? "";
                        break;
                    default:
                        text = "";
                        break;
                }
                contentStrings.Append((text ?? "").Replace('\0', ' '));
                if (rich)
                    PackRuns(keys[i], n.Runs, n.LineHeight, ref richNodes, ref runCount);
                bound.Add(i);
            }
            stage.BindContent(count, contentInts, contentFloats, contentHashes, contentStrings.ToString());
            if (richNodes > 0)
                stage.BindRuns(richNodes, runHeads, runInts, runFloats, runTexts.ToString());
        }

        /// Appends one rich node's runs to the run buffers (bound right after the content, in the same turn).
        private void PackRuns(int key, IReadOnlyList<UiTextRun> runs, double lineHeight, ref int richNodes, ref int runCount)
        {
            if (runHeads.Length < (richNodes + 1) * 2)
                Array.Resize(ref runHeads, Math.Max((richNodes + 1) * 2, runHeads.Length * 2));
            var total = runCount + runs.Count;
            if (runInts.Length < total * RunInts)
            {
                var size = Math.Max(total, runInts.Length / RunInts * 2);
                Array.Resize(ref runInts, size * RunInts);
                Array.Resize(ref runFloats, size * RunFloats);
            }
            runHeads[richNodes * 2] = key;
            runHeads[richNodes * 2 + 1] = runs.Count;
            richNodes++;
            for (var k = 0; k < runs.Count; k++)
            {
                var run = runs[k];
                var text = run.Text ?? "";
                if (text.IndexOf('\r') >= 0)
                    text = text.Replace("\r\n", "\n");
                var outline = UiRichText.HasOutline(run);
                var shadow = UiRichText.HasShadow(run);
                var color = Argb(run.Color, out var hasColor);
                var at = runCount * RunInts;
                runInts[at] = text.Length;
                runInts[at + 1] = run.FontSize;
                runInts[at + 2] = hasColor ? color : unchecked((int)0xFFFFFFFF);   // as the TV's textblock: no colour is white
                runInts[at + 3] = outline ? Argb(run.OutlineColor, out _) : 0;
                runInts[at + 4] = shadow ? Argb(run.ShadowColor, out _) : 0;
                runInts[at + 5] = (run.Bold ? RunBold : 0) | (run.Italic ? RunItalic : 0) | (run.Underline ? RunUnderline : 0) | (run.Strike ? RunStrike : 0);
                var fat = runCount * RunFloats;
                runFloats[fat] = outline ? (float)run.OutlineWidth : 0;
                runFloats[fat + 1] = shadow ? (float)run.ShadowDepth : 0;
                runFloats[fat + 2] = (float)Math.Max(0, run.Blur);
                runFloats[fat + 3] = (float)Math.Max(0, lineHeight);   // the node's line advance (0 = 1.45), on every run
                runTexts.Append(text);
                runCount++;
            }
        }

        public int KindAt(int i) => nodeKinds[i];

        /// Key id of node i of the last target.
        public int KeyAt(int i) => keys[i];

        private void FlushKeys()
        {
            if (newIds.Count == 0)
                return;
            stage.RegisterKeys(newIds.ToArray(), newNames.ToString());
            newIds.Clear();
            newNames.Clear();
        }

        private void Ensure(int count)
        {
            if (keys.Length >= count)
                return;
            var size = Math.Max(count, keys.Length * 2);
            keys = new int[size];
            kinds = new int[size];
            motion = new int[size * MotionInts];
            need = new int[size];
            opacity = new double[size];
            hashes = new long[size];
        }

        // ---- content signature (64-bit FNV-1a over every field a view draws from; never 0) ----

        private static long Signature(UiNode n, int kind, string shown, bool clamp)
        {
            var h = 14695981039346656037UL;
            Mix(ref h, kind);
            switch (kind)
            {
                case KindText:
                    Mix(ref h, shown);
                    Mix(ref h, n.FontSize);
                    Mix(ref h, n.Color);
                    Mix(ref h, n.Fill);
                    Mix(ref h, n.Stroke);
                    Mix(ref h, (n.Bold ? 1 : 0) | (n.Wrap ? 2 : 0) | (n.Outline ? 4 : 0) | (n.Rtl ? 8 : 0) | (clamp ? 16 : 0));
                    Mix(ref h, (int)n.Align);
                    Mix(ref h, (int)n.TextDir);
                    if (UiRichText.Has(n))
                    {
                        MixRuns(ref h, n.Runs);
                        Mix(ref h, (int)Math.Round(n.LineHeight * 1000));
                    }
                    break;
                case KindImage:
                    Mix(ref h, n.ImageUrl);
                    Mix(ref h, n.Fill);
                    Mix(ref h, (n.Contain ? 1 : 0) | (n.AnchorBottom ? 2 : 0) | (n.AnchorRight ? 4 : 0));
                    Mix(ref h, BitConverter.DoubleToInt64Bits(n.CropX));
                    Mix(ref h, BitConverter.DoubleToInt64Bits(n.CropY));
                    Mix(ref h, n.Radius);
                    break;
                case KindGlyph:
                case KindShadow:
                    Mix(ref h, n.ImageUrl);
                    Mix(ref h, n.Fill);
                    break;
                case KindGradient:
                    Mix(ref h, n.Fill);
                    Mix(ref h, n.Color);
                    Mix(ref h, n.Vertical ? 1 : 0);
                    Mix(ref h, n.Radius);
                    break;
                case KindTrailer:
                    Mix(ref h, n.Radius);
                    break;
                default:
                    Mix(ref h, n.Fill);
                    Mix(ref h, n.Stroke);
                    Mix(ref h, n.Radius);
                    break;
            }
            var value = (long)h;
            return value == 0 ? 1 : value;
        }

        /// Every field a rich text node draws from (indexed loop: no enumerator per frame).
        private static void MixRuns(ref ulong h, IReadOnlyList<UiTextRun> runs)
        {
            Mix(ref h, runs.Count);
            for (var i = 0; i < runs.Count; i++)
            {
                var r = runs[i];
                Mix(ref h, r.Text);
                Mix(ref h, r.FontSize);
                Mix(ref h, r.Color);
                Mix(ref h, (r.Bold ? 1 : 0) | (r.Italic ? 2 : 0) | (r.Underline ? 4 : 0) | (r.Strike ? 8 : 0));
                Mix(ref h, r.OutlineColor);
                Mix(ref h, BitConverter.DoubleToInt64Bits(r.OutlineWidth));
                Mix(ref h, r.ShadowColor);
                Mix(ref h, BitConverter.DoubleToInt64Bits(r.ShadowDepth));
                Mix(ref h, BitConverter.DoubleToInt64Bits(r.Blur));
            }
        }

        private static void Mix(ref ulong h, long value)
        {
            for (var i = 0; i < 8; i++)
            {
                h ^= (byte)(value >> (i * 8));
                h *= 1099511628211UL;
            }
        }

        private static void Mix(ref ulong h, string value)
        {
            if (value == null)
            {
                Mix(ref h, -1L);
                return;
            }
            Mix(ref h, value.Length);
            foreach (var c in value)
            {
                h ^= c;
                h *= 1099511628211UL;
            }
        }

        /// "#RRGGBB" or "#RRGGBBAA" as straight ARGB (Android paints take straight alpha). Anything else: transparent.
        public static int Argb(string hex, out bool ok)
        {
            ok = false;
            if (string.IsNullOrEmpty(hex) || hex[0] != '#' || (hex.Length != 7 && hex.Length != 9))
                return 0;
            if (!uint.TryParse(hex.Substring(1, 6), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
                return 0;
            uint a = 255;
            if (hex.Length == 9 && !uint.TryParse(hex.Substring(7, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out a))
                return 0;
            ok = true;
            return unchecked((int)((a << 24) | rgb));
        }
    }
}
