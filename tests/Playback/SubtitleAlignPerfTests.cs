using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Ru7100.Core.Playback;
using Xunit;
using Xunit.Abstractions;

namespace Ru7100.Tests.Playback
{
    /// SubtitleAligner's flat-array vote and forward-walking nearest search give exactly the answers of the dictionary
    /// and binary-search version they replaced (kept below as the oracle), and a 2000-cue pair aligns quickly.
    public class SubtitleAlignPerfTests
    {
        private readonly ITestOutputHelper output;
        public SubtitleAlignPerfTests(ITestOutputHelper output) { this.output = output; }

        /// A reference timeline and a target made from it: another release's subtitle (scale, shift, jitter, lines
        /// dropped and added), or an unrelated one.
        private static (long[] Target, long[] Reference) Timelines(int seed, int cues, double scale, long shift, bool unrelated = false)
        {
            var random = new Random(seed);
            var reference = new List<long>();
            long at = 5000 + random.Next(20000);
            for (var i = 0; i < cues; i++)
            {
                at += 800 + random.Next(4200);
                reference.Add(at);
            }
            var target = new List<long>();
            if (unrelated)
            {
                long t = random.Next(30000);
                for (var i = 0; i < cues; i++) { t += 900 + random.Next(4000); target.Add(t); }
            }
            else
            {
                foreach (var r in reference)
                {
                    if (random.NextDouble() < 0.12) continue;   // a line the other release split or merged
                    var x = (long)Math.Round((r - shift) / scale) + random.Next(-120, 121);
                    if (x >= 0) target.Add(x);
                    if (random.NextDouble() < 0.05) target.Add(x + 700 + random.Next(900));
                }
            }
            return (target.OrderBy(x => x).ToArray(), reference.ToArray());
        }

        public static IEnumerable<object[]> Cases()
        {
            var seed = 1;
            foreach (var cues in new[] { 80, 400, 2000 })
                foreach (var (scale, shift) in new[] { (1.0, 0L), (1.0, 7300L), (1.0, -42000L), (25 / (24000 / 1001.0), 1200L), ((24000 / 1001.0) / 25, -3000L), (24 / (24000 / 1001.0), 0L), (25 / 24.0, 15000L) })
                    yield return new object[] { seed++, cues, scale, shift, false };
            foreach (var cues in new[] { 80, 2000 })
                yield return new object[] { seed++, cues, 1.0, 0L, true };
        }

        [Theory]
        [MemberData(nameof(Cases))]
        public void SameAnswerAsBefore(int seed, int cues, double scale, long shift, bool unrelated)
        {
            var (target, reference) = Timelines(seed, cues, scale, shift, unrelated);
            var expected = OldSubtitleAligner.Align(target, reference);
            var actual = SubtitleAligner.Align(target, reference);
            Assert.Equal(expected.ToString(), actual.ToString());
            Assert.Equal(expected.Accepted, actual.Accepted);
            Assert.Equal(expected.Timing.Scale, actual.Timing.Scale);
            Assert.Equal(expected.Timing.OffsetMs, actual.Timing.OffsetMs);
            Assert.Equal(expected.Score, actual.Score);
            Assert.Equal(expected.Noise, actual.Noise);
            Assert.Equal(expected.RunnerUp, actual.RunnerUp);
            if (!unrelated && cues >= 400)
                Assert.True(actual.Accepted, actual.ToString());
        }

        [Fact]
        public void TwoThousandCuesAlignQuickly()
        {
            var (target, reference) = Timelines(99, 2000, 25 / (24000 / 1001.0), 4000);
            SubtitleAligner.Align(target, reference);   // warm up
            OldSubtitleAligner.Align(target, reference);
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            var watch = Stopwatch.StartNew();
            var result = SubtitleAligner.Align(target, reference);
            var now = watch.ElapsedMilliseconds;
            var nowBytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
            allocated = GC.GetAllocatedBytesForCurrentThread();
            watch.Restart();
            OldSubtitleAligner.Align(target, reference);
            var before = watch.ElapsedMilliseconds;
            var beforeBytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
            output.WriteLine($"2000 cues: {now} ms, {nowBytes / 1024} KiB (was {before} ms, {beforeBytes / 1024} KiB): {result}");
            Assert.True(result.Accepted, result.ToString());
            Assert.True(nowBytes * 4 < beforeBytes, $"{nowBytes} bytes, was {beforeBytes}");
            Assert.True(now < 2000, now + " ms");   // a loose bound: the TV's CPU is several times slower than a Mac
        }
    }

    // The aligner as it was before the flat-array vote (core/Playback/SubtitleAlign.cs at 729bbd9), as the oracle.
    internal static class OldSubtitleAligner
    {
        internal static readonly (double From, double To)[] FrameRates =
        {
            (25, 24000 / 1001.0), (24000 / 1001.0, 25), (24, 24000 / 1001.0), (24000 / 1001.0, 24), (25, 24), (24, 25),
            (30000 / 1001.0, 25), (25, 30000 / 1001.0),
        };

        private const long MaxShiftMs = 10 * 60 * 1000;
        private const long BinMs = 250;
        private const long ToleranceMs = 300;
        public const double MinScore = 0.30;
        public const int MinCues = 60;

        public static AlignResult Align(IReadOnlyList<long> target, IReadOnlyList<long> reference)
        {
            var t = (target ?? Array.Empty<long>()).Where(x => x >= 0).OrderBy(x => x).ToArray();
            var r = (reference ?? Array.Empty<long>()).Where(x => x >= 0).OrderBy(x => x).ToArray();
            if (t.Length < MinCues || r.Length < MinCues)
                return new AlignResult { Reason = "too few cues" };
            var denominator = Math.Min(t.Length, r.Length);
            var ratios = new[] { 1.0 }.Concat(FrameRates.Select(f => f.From / f.To)).ToArray();
            var candidates = new List<(double Scale, long Offset, int Matches)>();
            foreach (var ratio in ratios)
            {
                var offset = Vote(t, r, ratio);
                if (offset == null) continue;
                var (best, matches) = Refine(t, r, ratio, offset.Value);
                var (scale, fitted) = Fit(t, r, ratio, best);
                var fittedMatches = Count(t, r, scale, fitted);
                if (fittedMatches >= matches)
                    candidates.Add((scale, fitted, fittedMatches));
                else
                    candidates.Add((ratio, best, matches));
            }
            if (candidates.Count == 0)
                return new AlignResult { Reason = "no overlap" };
            var top = candidates.OrderByDescending(c => c.Matches).First();
            var score = top.Matches / (double)denominator;
            var runnerUp = candidates.Where(c => Math.Abs(c.Scale / top.Scale - 1) > 0.005).Select(c => c.Matches / (double)denominator).DefaultIfEmpty(0).Max();
            var noise = new[] { -45000L, -20000L, 20000L, 45000L }.Max(d => Count(t, r, top.Scale, top.Offset + d)) / (double)denominator;
            var result = new AlignResult
            {
                Timing = new SubtitleTiming { Scale = top.Scale, OffsetMs = top.Offset, Source = "reference" },
                Score = score, Noise = noise, RunnerUp = runnerUp,
            };
            if (score < MinScore) result.Reason = "weak match";
            else if (score < 2.5 * noise) result.Reason = "not above chance";
            else if (score < runnerUp + 0.12) result.Reason = "speed ambiguous";
            else if (!HoldsThroughout(t, r, top.Scale, top.Offset)) result.Reason = "differs in part of the episode";
            else result.Accepted = true;
            if (!result.Accepted)
                result.Timing = SubtitleTiming.Identity;
            return result;
        }

        /// The most common (reference − ratio × target) difference within ±10 min, by 250 ms bins (with neighbours).
        private static long? Vote(long[] t, long[] r, double ratio)
        {
            var bins = new Dictionary<long, int>();
            var lo = 0;
            foreach (var x in t)
            {
                var at = ratio * x;
                while (lo < r.Length && r[lo] < at - MaxShiftMs) lo++;
                for (var j = lo; j < r.Length && r[j] <= at + MaxShiftMs; j++)
                {
                    var bin = (long)Math.Floor((r[j] - at) / BinMs);
                    bins.TryGetValue(bin, out var n);
                    bins[bin] = n + 1;
                }
            }
            if (bins.Count == 0) return null;
            int Around(long b) => (bins.TryGetValue(b - 1, out var a) ? a : 0) + bins[b] + (bins.TryGetValue(b + 1, out var c) ? c : 0);
            var peak = bins.Keys.OrderByDescending(Around).ThenBy(b => Math.Abs(b)).First();
            return peak * BinMs + BinMs / 2;
        }

        private static (long Offset, int Matches) Refine(long[] t, long[] r, double scale, long around)
        {
            long best = around;
            var most = -1;
            for (var d = -600L; d <= 600; d += 25)
            {
                var n = Count(t, r, scale, around + d);
                if (n > most || n == most && Math.Abs(d) < Math.Abs(best - around)) { most = n; best = around + d; }
            }
            return (best, most);
        }

        /// Least-squares line through the coinciding pairs; the speed stays near the ratio it started from.
        private static (double Scale, long Offset) Fit(long[] t, long[] r, double scale, long offset)
        {
            double n = 0, sx = 0, sy = 0, sxx = 0, sxy = 0;
            foreach (var x in t)
            {
                var y = Nearest(r, scale * x + offset);
                if (y == null || Math.Abs(y.Value - (scale * x + offset)) > ToleranceMs) continue;
                n++; sx += x; sy += y.Value; sxx += (double)x * x; sxy += (double)x * y.Value;
            }
            if (n < MinCues) return (scale, offset);
            var den = n * sxx - sx * sx;
            if (Math.Abs(den) < 1e-6) return (scale, offset);
            var a = (n * sxy - sx * sy) / den;
            var b = (sy - a * sx) / n;
            if (Math.Abs(a / scale - 1) > 0.003) return (scale, offset);
            return (a, (long)Math.Round(b));
        }

        private static int Count(long[] t, long[] r, double scale, long offset)
        {
            var n = 0;
            foreach (var x in t)
            {
                var at = scale * x + offset;
                var y = Nearest(r, at);
                if (y != null && Math.Abs(y.Value - at) <= ToleranceMs) n++;
            }
            return n;
        }

        /// Each third of the target's span must match at least half as well as the whole.
        private static bool HoldsThroughout(long[] t, long[] r, double scale, long offset)
        {
            var overall = Count(t, r, scale, offset) / (double)t.Length;
            var first = t[0];
            var span = t[t.Length - 1] - first;
            for (var part = 0; part < 3; part++)
            {
                var from = first + span * part / 3;
                var to = first + span * (part + 1) / 3;
                var slice = t.Where(x => x >= from && (part == 2 ? x <= to : x < to)).ToArray();
                if (slice.Length < 10) continue;
                if (Count(slice, r, scale, offset) / (double)slice.Length < 0.5 * overall) return false;
            }
            return true;
        }

        private static long? Nearest(long[] sorted, double at)
        {
            if (sorted.Length == 0) return null;
            int lo = 0, hi = sorted.Length - 1;
            while (lo < hi)
            {
                var mid = (lo + hi) / 2;
                if (sorted[mid] < at) lo = mid + 1; else hi = mid;
            }
            var best = sorted[lo];
            if (lo > 0 && Math.Abs(sorted[lo - 1] - at) < Math.Abs(best - at)) best = sorted[lo - 1];
            return best;
        }
    }
}
