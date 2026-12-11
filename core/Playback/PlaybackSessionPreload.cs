using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Ru7100.Core.Playback
{
    /// Preloading: the source a start would pick is chosen and prefetched (metadata, peers, the file's head and tail)
    /// before Play is pressed, so the start skips the swarm. One title at a time. Two callers:
    ///   the UI, for the title the viewer is looking at (title page, Continue watching), while nothing plays;
    ///   the monitor, for the next episode, past the middle of the current one and only while its download is idle.
    /// The choice goes through the same ranking as a start, and a start of that video puts it first (ClaimPreload); a start
    /// that ranks something else better simply ignores it.
    public sealed partial class PlaybackSession
    {
        private sealed class PreloadRecord
        {
            public string VideoId;
            /// The chosen source, once ranked.
            public volatile StreamCandidate Candidate;
            public readonly CancellationTokenSource Stop = new CancellationTokenSource();
            public volatile bool Finished;
        }

        private readonly object preloadGate = new object();
        private PreloadRecord preload;
        /// The item whose next episode was last tried, so each item tries once.
        private string nextPreloadFor;

        /// Tests await the current preload.
        internal Task PendingPreload { get; private set; } = Task.CompletedTask;

        /// Preloads the title the viewer is about to play. Ignored while anything plays or starts, in the background, and
        /// with an opener that cannot prefetch. videoId null: a movie. afterFinished: the episode was watched to its end,
        /// so its next released one is what Play would start.
        public void Preload(MediaType type, string metaId, string videoId, bool afterFinished = false)
        {
            if (metaId == null || IsBusy || background)
                return;
            StartPreload(videoId ?? metaId, afterFinished, async token =>
            {
                var meta = await services.Catalog.GetMetaAsync(type, metaId, token).ConfigureAwait(false);
                if (type != MediaType.Series)
                    return (meta, new VideoInfo { Id = metaId, Title = meta.Summary.Name });
                var video = meta.Videos.FirstOrDefault(v => v.Id == videoId) ?? (videoId == null ? meta.Videos.FirstOrDefault(v => v.Season > 0) : null);
                if (video != null && afterFinished)
                    video = PlayResolver.NextReleasedVideoAfter(meta, video, clock.UtcNow);
                return (meta, video);
            }, "auto", null, null, null);
        }

        /// The session left over from the last run ("Continue watching?"), while the question is on screen.
        public void PreloadRestorable()
        {
            var saved = restorable;
            if (saved == null || IsBusy || background)
                return;
            StartPreload(saved.VideoId, false, async token =>
            {
                var meta = await services.Catalog.GetMetaAsync(saved.MediaType, saved.MetaId, token).ConfigureAwait(false);
                return (meta, meta.Videos?.FirstOrDefault(v => v.Id == saved.VideoId) ?? new VideoInfo { Id = saved.VideoId, Title = meta.Summary.Name });
            }, saved.Quality, saved.MaxSizeGb, saved.SourceIdentity, null);
        }

        /// The viewer moved on: gives up a preload that is still running. One that finished stays for its hold time. While
        /// something plays the preload is the next episode's, which browsing has no say in.
        public void CancelPreload()
        {
            if (!IsBusy)
                DropUnfinishedPreload();
        }

        private void DropUnfinishedPreload()
        {
            PreloadRecord current;
            lock (preloadGate)
            {
                current = preload;
                if (current == null || current.Finished)
                    return;
                preload = null;
            }
            current.Stop.Cancel();
        }

        private void StartPreload(string key, bool afterFinished, Func<CancellationToken, Task<(MetaDetail Meta, VideoInfo Video)>> resolve,
            string quality, double? maxSizeGb, string preferIdentity, string preferHash)
        {
            if (!(services.Opener is IPrefetchingSourceOpener opener) || key == null)
                return;
            var record = new PreloadRecord { VideoId = afterFinished ? null : key };
            PreloadRecord replaced;
            lock (preloadGate)
            {
                if (preload != null && preload.VideoId == key && !afterFinished
                    && (!preload.Finished || preload.Candidate != null && opener.IsPrefetched(preload.Candidate)))
                    return;   // on its way, or ready
                replaced = preload;
                preload = record;
                PendingPreload = Task.Run(() => PreloadAsync(record, opener, resolve, quality, maxSizeGb, preferIdentity, preferHash));
            }
            replaced?.Stop.Cancel();
        }

        private async Task PreloadAsync(PreloadRecord record, IPrefetchingSourceOpener opener,
            Func<CancellationToken, Task<(MetaDetail Meta, VideoInfo Video)>> resolve, string quality, double? maxSizeGb,
            string preferIdentity, string preferHash)
        {
            var token = record.Stop.Token;
            try
            {
                var (meta, video) = await resolve(token).ConfigureAwait(false);
                if (!EarlyReleases.IsReleased(video, clock.UtcNow))
                    return;
                record.VideoId = video.Id;
                var sourceOptions = SourceOptionsFor(meta, quality, maxSizeGb, Array.Empty<string>());
                var (sources, anime) = await RankSourcesAsync(meta, video, sourceOptions, token).ConfigureAwait(false);
                var ranked = sources.Where(c => !blacklist.IsStalled(c.InfoHash)).ToList();
                var mismatches = await AudioMismatchesAsync(meta, video, ranked, anime, token).ConfigureAwait(false);
                PreferAlternatives(ranked, mismatches);
                PreferRelease(ranked, meta, video, anime, sourceOptions.EnglishOriginal);
                // What is playing holds the next episode too (a season pack): its peers are connected already.
                if (preferHash != null)
                    preferIdentity = ranked.FirstOrDefault(c => string.Equals(c.InfoHash, preferHash, StringComparison.OrdinalIgnoreCase))?.Identity ?? preferIdentity;
                MoveToFront(ranked, preferIdentity, anime, sourceOptions.EnglishOriginal);
                var pick = ranked.FirstOrDefault();
                if (pick?.InfoHash == null)
                    return;   // nothing to play, or a direct URL that needs no preparing
                record.Candidate = pick;
                Log($"preload: {Describe(meta, video)} {pick.Identity}");
                Timeline("preload", $"start {video.Id} {pick.Identity}");
                var summary = await opener.PrefetchAsync(pick, token).ConfigureAwait(false);
                Log("preload: " + summary);
                Timeline("preload", $"{video.Id} {OneLine(summary)}");
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { Log("preload: " + error.Message); }
            finally { record.Finished = true; }
        }

        /// A start begins: the source preloaded for this video (null when none), which the start puts first. A preload of
        /// anything else, or of another source than the one picked by hand, is let go of, so it does not compete with it.
        private string ClaimPreload(string videoId, string forcedIdentity)
        {
            if (!(services.Opener is IPrefetchingSourceOpener opener))
                return null;
            PreloadRecord current;
            lock (preloadGate)
            {
                current = preload;
                preload = null;
            }
            if (current == null)
                return null;
            var identity = current.Candidate?.Identity;
            if (identity != null && videoId != null && current.VideoId == videoId && (forcedIdentity == null || forcedIdentity == identity))
                return identity;   // still running: the open takes it over
            current.Stop.Cancel();
            opener.ReleasePrefetches();
            return null;
        }

        /// The race of a start whose first candidate was preloaded: it opens alone first, since it is ready or well ahead.
        private RaceSettings RaceFor(IReadOnlyList<StreamCandidate> group, string preloadedIdentity)
        {
            if (preloadedIdentity == null || group.Count == 0 || group[0].Identity != preloadedIdentity)
                return options.Race;
            var ready = (services.Opener as IPrefetchingSourceOpener)?.IsPrefetched(group[0]) ?? false;
            Log("preload: starting with " + preloadedIdentity + (ready ? " (ready)" : " (not finished)"));
            return options.Race.FirstAlone(ready ? options.PreloadedHedgeDelay : options.Race.HedgeDelay);
        }

        /// One monitor pass: preloads the next episode once, past NextPreloadRatio, while the current one's download is idle
        /// with enough media ahead, so it never slows what is playing.
        private void ConsiderNextPreload(SessionRecord session, PlayerState state, long position, long duration)
        {
            if (!(services.Opener is IPrefetchingSourceOpener) || session.MediaType != MediaType.Series || session.UserPaused
                || session.StopAfterCurrent || state != PlayerState.Playing || duration <= 0
                || position < duration * options.NextPreloadRatio || nextPreloadFor == session.Id)
                return;
            var source = activeSource;
            if (!(source is IPlayheadSource playhead) || source.LengthBytes <= 0)
                return;
            var ready = SafePlayer(() => playhead.ReadyThroughBytes, -1L);
            var ahead = SafePlayer(() => playhead.ContiguousBytesAhead, -1L);
            var complete = ready >= source.LengthBytes;
            var needed = source.LengthBytes / (duration / 1000.0) * options.NextPreloadBuffer.TotalSeconds;
            var idle = SafePlayer(() => source.DownloadBytesPerSecond, double.MaxValue) < options.NextPreloadIdleBytesPerSecond;
            if (!complete && !(idle && ahead >= needed))
                return;
            var next = NextItem(session);
            if (next == null)
                return;
            nextPreloadFor = session.Id;
            var meta = activeMeta;
            StartPreload(next.Value.VideoId, false, async token =>
            {
                var detail = meta != null && meta.Summary.Id == next.Value.MetaId ? meta
                    : await services.Catalog.GetMetaAsync(MediaType.Series, next.Value.MetaId, token).ConfigureAwait(false);
                return (detail, detail.Videos.FirstOrDefault(v => v.Id == next.Value.VideoId));
            }, session.Quality, session.MaxSizeGb, null, session.SourceInfoHash);
        }

        /// What plays after the current item: the next queue item, or the next released episode (binge or not: the viewer
        /// may press Next episode).
        private (string MetaId, string VideoId)? NextItem(SessionRecord session)
        {
            var q = queue;
            if (session.Mode == PlaybackMode.Queue && q != null)
            {
                var item = q.Items.Skip(q.CurrentIndex + 1).FirstOrDefault();
                return item == null || item.MediaType != MediaType.Series ? ((string, string)?)null : (item.MetaId, item.VideoId);
            }
            if (activeMeta == null || activeVideo == null)
                return null;
            var next = PlayResolver.NextReleasedVideoAfter(activeMeta, activeVideo, clock.UtcNow);
            return next == null || next.Id == session.VideoId ? ((string, string)?)null : (session.MetaId, next.Id);
        }

        /// Ranks a title's sources the way a start reads them. A resolver that knows the title applies F11 (ambiguous
        /// animation with a Japanese-audio stream is anime) and says so, and the start then reads the language tiers and
        /// picks tracks by the anime rules; otherwise anime is what the metadata alone says (options.IsAnime).
        private async Task<(List<StreamCandidate> Ranked, bool Anime)> RankSourcesAsync(MetaDetail meta, VideoInfo video,
            SourceOptions options, CancellationToken token)
        {
            IReadOnlyList<StreamCandidate> ranked;
            var anime = options.IsAnime;
            if (services.Resolver is ITitleSourceResolver titles)
            {
                var result = await titles.GetRankedForTitleAsync(meta, video.Id, options, token).ConfigureAwait(false);
                ranked = result?.Candidates;
                anime = result?.Anime ?? anime;
            }
            else
                ranked = await services.Resolver.GetRankedAsync(meta.Summary.Type, video.Id, options, token).ConfigureAwait(false);
            return ((ranked ?? Array.Empty<StreamCandidate>()).Where(c => c?.Identity != null && !EpisodeSource.Conflicts(meta, video, c)).ToList(), anime);
        }

        private async Task<HashSet<string>> AudioMismatchesAsync(MetaDetail meta, VideoInfo video,
            List<StreamCandidate> ranked, bool anime, CancellationToken token)
        {
            if (!Viewing.HasMismatches) return new HashSet<string>();
            var preference = await preferences.GetAsync(meta.Summary.Id, token).ConfigureAwait(false);
            return Viewing.Mismatches(video.Id, ranked, ViewingHistory.AudioKey(anime, preference?.AudioLanguage));
        }

        private static void PreferAlternatives(List<StreamCandidate> pool, HashSet<string> mismatches)
        {
            if (mismatches.Count > 0 && pool.Any(c => !mismatches.Contains(c.Identity)))
                pool.RemoveAll(c => mismatches.Contains(c.Identity));
        }

        // A tie-breaker only. Give the release the first race slot, never an exclusive
        // startup window. A warm file or the current season pack still takes precedence.
        private void PreferRelease(List<StreamCandidate> pool, MetaDetail meta, VideoInfo video, bool anime, bool englishOriginal)
        {
            if (pool.Count < 2 || pool[0].HealthBand < 2 || meta.Summary.Type != MediaType.Series) return;
            var group = Viewing.OtherEpisodeGroup(meta.Summary.Id, video.Id);
            if (group == null) return;
            var best = pool[0];
            var match = pool.FirstOrDefault(c => SameGroup(c, best, anime, englishOriginal)
                && string.Equals(c.Quality, best.Quality, StringComparison.OrdinalIgnoreCase)
                && string.Equals(group, ViewingHistory.Group(c), StringComparison.OrdinalIgnoreCase));
            if (match != null) MoveToFront(pool, match.Identity, anime, englishOriginal);
        }

        private static SourceOptions SourceOptionsFor(MetaDetail meta, string quality, double? maxSizeGb, IEnumerable<string> exclude) => new SourceOptions
        {
            Quality = string.IsNullOrEmpty(quality) ? "auto" : quality, MaxSizeGb = maxSizeGb, IsAnime = PlayResolver.IsJapaneseAnime(meta),
            Episodic = meta.Summary.Type == MediaType.Series, ExcludeIdentities = new HashSet<string>(exclude),
            EnglishOriginal = SourceOptions.IsEnglishOriginal(meta),
        };

        /// Puts the preferred source first when it ranks in the same group as the best one.
        private static void MoveToFront(List<StreamCandidate> ranked, string identity, bool anime, bool englishOriginal)
        {
            var preferred = identity == null ? -1 : ranked.FindIndex(c => c.Identity == identity);
            if (preferred <= 0 || !SameGroup(ranked[preferred], ranked[0], anime, englishOriginal))
                return;
            var item = ranked[preferred];
            ranked.RemoveAt(preferred);
            ranked.Insert(0, item);
        }
    }
}
