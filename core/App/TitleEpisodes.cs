using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Ru7100.Core.Api;
using Ru7100.Core.Ui;

namespace Ru7100.Core.App
{
    /// title.episodes (docs/phone-api.md, 4.4): a series' seasons and one season's episodes with the viewer's watch
    /// state, for the phone's episode list. Built from what the TV's own title page uses (the catalog's meta, the
    /// Cinemeta extras for overviews and stills, the library for watched marks and resume, EpisodePick for the episode
    /// Play means), so the phone never calls catalogs itself.
    public static class TitleEpisodes
    {
        private static readonly Regex Imdb = new Regex("^tt\\d{5,10}$", RegexOptions.CultureInvariant);

        public static void Register(ApiRouter router, ILibrary library, ICatalog catalog, Func<IMetaExtras> extras, Func<DateTimeOffset> clock,
            ISourceResolver sources = null)
        {
            if (router == null) throw new ArgumentNullException(nameof(router));
            router.Register(new ApiCommand("title.episodes", new[] { ApiScopes.Library }, new[] { "titleId", "season" }, async (a, t) =>
            {
                var id = a.RequireString("titleId");
                if (!Imdb.IsMatch(id)) throw ApiException.Invalid("titleId must be an IMDb id like tt0903747");
                var season = a.OptionalInt("season", 0, 999);
                if (catalog == null) throw new ApiException("unavailable", "The catalog is not available", 503);
                return await BuildAsync(id, season, library, catalog, extras?.Invoke(), clock?.Invoke() ?? DateTimeOffset.UtcNow, t, sources).ConfigureAwait(false);
            }));
        }

        public static async Task<TitleEpisodesResult> BuildAsync(string id, int? season, ILibrary library, ICatalog catalog, IMetaExtras extras,
            DateTimeOffset now, CancellationToken token, ISourceResolver sources = null)
        {
            MetaDetail meta;
            try { meta = await catalog.GetMetaAsync(MediaType.Series, id, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception error) { throw new ApiException("upstream_unavailable", "The catalog has no episodes for " + id + ": " + error.Message, 502); }
            if (meta == null || meta.Videos.Count == 0) throw ApiException.NotFound("No episodes for " + id);

            // The catalog's date can be late: the next dated episodes count as out once the add-ons have them.
            await Ru7100.Core.Playback.EarlyReleases.CheckAsync(sources, meta, now, token).ConfigureAwait(false);
            var entry = library == null ? null : await library.GetAsync(id, token).ConfigureAwait(false);
            MetaExtras more = null;
            if (extras != null)
            {
                try { more = await extras.GetAsync(MediaType.Series, id, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
                catch (Exception) { more = null; }   // overviews and stills are a nicety; the list works without them
            }

            // Numbered seasons first, specials (season 0) last.
            var seasons = meta.Videos.Select(v => v.Season).Distinct().OrderBy(s => s == 0 ? int.MaxValue : s).ToList();
            var primary = EpisodePick.Primary(meta, entry, library, now, out var resumeMs);
            var chosen = season ?? primary?.Season ?? seasons[0];
            if (!seasons.Contains(chosen)) throw ApiException.Invalid("Season " + chosen + " has no episodes; seasons: " + string.Join(", ", seasons));

            var state = entry?.State;
            var episodes = new List<TitleEpisode>();
            foreach (var v in meta.Videos.Where(v => v.Season == chosen))
            {
                EpisodeExtras extra = null;
                if (more != null) more.Episodes.TryGetValue(v.Id, out extra);
                var isCurrent = state != null && state.VideoId == v.Id && state.DurationMs > 0 && state.TimeOffsetMs > 1000;
                episodes.Add(new TitleEpisode
                {
                    VideoId = v.Id,
                    Season = v.Season,
                    Episode = v.Episode,
                    Title = v.Title,
                    Released = v.Released?.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture),
                    IsReleased = UiFormat.IsReleased(v, now),
                    Overview = extra?.Overview,
                    Thumbnail = extra?.Thumbnail,
                    Watched = entry != null && library != null && library.IsWatched(entry, meta, v.Id),
                    Progress = isCurrent ? Math.Round(Math.Min(1.0, state.TimeOffsetMs / (double)state.DurationMs), 4) : (double?)null,
                    RemainingMs = isCurrent ? Math.Max(0, state.DurationMs - state.TimeOffsetMs) : (long?)null,
                    IsPrimary = primary != null && primary.Id == v.Id,
                });
            }
            return new TitleEpisodesResult
            {
                Id = id,
                Name = meta.Summary?.Name,
                Seasons = seasons,
                Season = chosen,
                Primary = primary == null ? null : new TitleEpisodeRef
                {
                    VideoId = primary.Id, Season = primary.Season, Episode = primary.Episode, ResumeMs = resumeMs > 0 ? resumeMs : (long?)null,
                },
                Episodes = episodes,
            };
        }
    }

    public sealed class TitleEpisodesResult
    {
        public string Id { get; set; }
        public string Name { get; set; }
        /// Season numbers with episodes: numbered seasons in order, then 0 (specials) when there are any.
        public IReadOnlyList<int> Seasons { get; set; }
        /// The season listed: the one asked for, else the one the Play button's episode is in, else the first.
        public int Season { get; set; }
        /// The episode the TV's Play button means (Resume / Up next), in any season; null when none is released.
        public TitleEpisodeRef Primary { get; set; }
        public IReadOnlyList<TitleEpisode> Episodes { get; set; }
    }

    public sealed class TitleEpisodeRef
    {
        public string VideoId { get; set; }
        public int Season { get; set; }
        public int Episode { get; set; }
        public long? ResumeMs { get; set; }
    }

    public sealed class TitleEpisode
    {
        public string VideoId { get; set; }
        public int Season { get; set; }
        public int Episode { get; set; }
        public string Title { get; set; }
        public string Released { get; set; }
        public bool IsReleased { get; set; }
        public string Overview { get; set; }
        public string Thumbnail { get; set; }
        public bool Watched { get; set; }
        /// 0..1 when this is the library's current episode with a saved position.
        public double? Progress { get; set; }
        public long? RemainingMs { get; set; }
        public bool IsPrimary { get; set; }
    }
}
