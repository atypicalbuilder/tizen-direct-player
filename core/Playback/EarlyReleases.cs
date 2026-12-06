using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Ru7100.Core.Playback
{
    /// Episodes that are out before the catalog's date. Cinemeta's dates can be wrong (Overgeared S1E10 was dated a week
    /// late while 31 sources already had it), so an episode dated in the near future counts as out once the source
    /// add-ons have it. Only the next few dated episodes are asked about, at most once per RecheckAfter each, and what
    /// was found lasts for the process. Everything that decides "is it out" (episode lists, Next episode, play by
    /// request, the phone's episode list) goes through IsReleased.
    public static class EarlyReleases
    {
        /// How far ahead of its date an episode is worth asking about.
        public static readonly TimeSpan Window = TimeSpan.FromDays(14);
        /// How long a "no sources yet" answer stands before the same episode is asked about again.
        public static readonly TimeSpan RecheckAfter = TimeSpan.FromMinutes(30);
        /// How many upcoming episodes of one show are asked about per check.
        public const int MaxPerCheck = 2;

        private static readonly ConcurrentDictionary<string, byte> Out = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, DateTimeOffset> Asked = new ConcurrentDictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        private static long version;

        /// Bumps each time an episode is found out early; screens repaint when it changes.
        public static long Version => Interlocked.Read(ref version);

        public static bool IsOut(string videoId) => videoId != null && Out.ContainsKey(videoId);

        /// Out: no date, a date that has passed, or found out early.
        public static bool IsReleased(VideoInfo video, DateTimeOffset now) =>
            video != null && (!video.Released.HasValue || video.Released.Value <= now || IsOut(video.Id));

        public static void MarkOut(string videoId)
        {
            if (videoId != null && Out.TryAdd(videoId, 0))
                Interlocked.Increment(ref version);
        }

        /// The episodes worth asking about: dated after now and within Window, earliest first, not known out, and not
        /// asked about within RecheckAfter. Specials (season 0) are left out.
        public static IReadOnlyList<VideoInfo> Candidates(MetaDetail meta, DateTimeOffset now)
        {
            if (meta?.Videos == null || meta.Summary?.Type != MediaType.Series)
                return Array.Empty<VideoInfo>();
            return meta.Videos
                .Where(v => v.Season > 0 && v.Released.HasValue && v.Released.Value > now && v.Released.Value <= now + Window && !IsOut(v.Id))
                .Where(v => !Asked.TryGetValue(v.Id, out var at) || now - at >= RecheckAfter)
                .OrderBy(v => v.Released.Value).ThenBy(v => v.Season).ThenBy(v => v.Episode)
                .Take(MaxPerCheck)
                .ToList();
        }

        /// Asks the source add-ons about the show's next dated episodes; true when one turned out to be out already.
        /// Stops at the first one without sources (a later episode can't be out before it). Never throws.
        public static async Task<bool> CheckAsync(ISourceResolver sources, MetaDetail meta, DateTimeOffset now, CancellationToken token)
        {
            if (sources == null)
                return false;
            var found = false;
            foreach (var video in Candidates(meta, now))
            {
                Asked[video.Id] = now;
                IReadOnlyList<StreamCandidate> ranked;
                try { ranked = await sources.GetRankedAsync(MediaType.Series, video.Id, OptionsFor(meta), token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception) { break; }
                if (ranked == null || !ranked.Any(c => c?.Identity != null))
                    break;
                MarkOut(video.Id);
                found = true;
            }
            return found;
        }

        /// Asks about one episode the viewer picked (dated in the future): true when it has sources.
        public static async Task<bool> CheckOneAsync(ISourceResolver sources, MetaDetail meta, VideoInfo video, DateTimeOffset now, CancellationToken token)
        {
            if (IsReleased(video, now))
                return true;
            if (sources == null || video == null)
                return false;
            Asked[video.Id] = now;
            try
            {
                var ranked = await sources.GetRankedAsync(MediaType.Series, video.Id, OptionsFor(meta), token).ConfigureAwait(false);
                if (ranked == null || !ranked.Any(c => c?.Identity != null))
                    return false;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception) { return false; }
            MarkOut(video.Id);
            return true;
        }

        private static SourceOptions OptionsFor(MetaDetail meta) => new SourceOptions
        {
            Quality = "auto", IsAnime = PlayResolver.IsJapaneseAnime(meta), Episodic = true,
            EnglishOriginal = SourceOptions.IsEnglishOriginal(meta),
        };

        /// For tests.
        public static void Clear()
        {
            Out.Clear();
            Asked.Clear();
            Interlocked.Increment(ref version);
        }
    }
}
