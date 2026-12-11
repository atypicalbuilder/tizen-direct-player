using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Ru7100.Core.Api;
using Ru7100.Core.Ui;

namespace Ru7100.Core.App
{
    /// sync.snapshot (docs/phone-api.md, 4.2): the Home the phone should show and what is playing, built from the same
    /// services and rules as the TV's Home (HomeViewModel's shared functions): the library without removed and temporary
    /// items, Continue watching in its order with its labels, the new-episodes check with the FollowingWindow rule, the
    /// discovery rows with hidden titles left out (RecommendationsFeed), and the hero from HomeHero.Pick.
    public sealed class SyncSnapshotBuilder
    {
        public const string ContinueRow = "continue";
        public const string NewRow = "new";
        public const string YourShowsRow = "your-shows";
        public const string ForYouRow = "foryou";
        /// The For you row: the recommendation rows other than Your shows, in their order, up to this many titles.
        public const int ForYouLimit = 40;

        private readonly ILibrary library;
        private readonly ICatalog catalog;
        private readonly IRecommendationRowsFeed feed;
        private readonly IPlaybackCommands playback;
        private readonly Func<DateTimeOffset> clock;
        private readonly Func<string> uiLanguage;

        public SyncSnapshotBuilder(ILibrary library, ICatalog catalog, IRecommendationRowsFeed feed, IPlaybackCommands playback,
            Func<DateTimeOffset> clock, Func<string> uiLanguage = null)
        {
            this.library = library;
            this.catalog = catalog;
            this.feed = feed;
            this.playback = playback;
            this.clock = clock ?? (() => DateTimeOffset.UtcNow);
            this.uiLanguage = uiLanguage ?? (() => Tr.Code);
        }

        internal Playback.ViewingHistory Viewing { get; set; }
        /// The TV's time zone, for the hero's "out today" rule.
        public TimeZoneInfo TimeZone { get; set; } = TimeZoneInfo.Local;

        /// The full snapshot, or {version, unchanged: true} when sinceVersion is the current version.
        public async Task<object> GetAsync(string sinceVersion, CancellationToken token)
        {
            var snapshot = await BuildAsync(token).ConfigureAwait(false);
            if (sinceVersion != null && string.Equals(sinceVersion, snapshot.Version, StringComparison.Ordinal))
                return new SyncUnchanged { Version = snapshot.Version };
            return snapshot;
        }

        public async Task<SyncSnapshot> BuildAsync(CancellationToken token)
        {
            var now = clock();
            var status = playback == null ? null : await playback.GetStatusAsync(token).ConfigureAwait(false);
            var nowPlaying = status != null && status.Active ? status : null;
            var playingId = nowPlaying?.Session?.Id;

            var entries = library == null ? new List<LibraryEntry>()
                : ((await library.GetAllAsync(token).ConfigureAwait(false)) ?? Array.Empty<LibraryEntry>()).Where(e => e?.Id != null && !e.Removed && !e.Temp).ToList();
            var checks = library == null || catalog == null ? (IReadOnlyList<HomeViewModel.ShowCheck>)Array.Empty<HomeViewModel.ShowCheck>()
                : await HomeViewModel.CheckShowsAsync(catalog, library, entries, now, token).ConfigureAwait(false);
            var feedRows = feed == null ? (IReadOnlyList<RecommendationRowView>)Array.Empty<RecommendationRowView>()
                : (await feed.GetRowsAsync(token).ConfigureAwait(false)) ?? Array.Empty<RecommendationRowView>();

            var byId = new Dictionary<string, LibraryEntry>(StringComparer.Ordinal);
            foreach (var e in entries)
                if (!byId.ContainsKey(e.Id)) byId[e.Id] = e;
            var checkById = new Dictionary<string, HomeViewModel.ShowCheck>(StringComparer.Ordinal);
            foreach (var c in checks.Where(c => c?.Entry?.Id != null))
                if (!checkById.ContainsKey(c.Entry.Id)) checkById[c.Entry.Id] = c;
            var fresh = checkById.Values.Where(c => c.Fresh != null).ToDictionary(c => c.Entry.Id, c => c.Fresh, StringComparer.Ordinal);

            // Continue watching, then the shows with new or coming episodes that are not in it (as on Home).
            var visible = entries.Where(e => Viewing?.Hidden(e.Id) != true).ToList();
            var continueTiles = HomeViewModel.ContinueTiles(visible, fresh).Where(t => byId.ContainsKey(t.Id)).Select(t => ContinueTile(t, byId[t.Id])).ToList();
            var inContinue = new HashSet<string>(visible.Where(HomeViewModel.IsContinue).Select(e => e.Id), StringComparer.Ordinal);
            var newTiles = HomeViewModel.NewEpisodeTiles(checkById.Values.Where(c => c.Fresh == null || !inContinue.Contains(c.Entry.Id)))
                .Where(t => checkById.ContainsKey(t.Id)).Select(t => ShowTile(t, checkById[t.Id])).ToList();

            var shown = feedRows.Where(r => r?.Items != null && r.Items.Any(i => i?.Meta?.Id != null)).ToList();
            var yourShows = shown.FirstOrDefault(r => r.Id == YourShowsRow);
            var forYouItems = shown.Where(r => r.Id != YourShowsRow).SelectMany(r => r.Items).Where(i => i?.Meta?.Id != null).Take(ForYouLimit).ToList();

            var rows = new List<SyncRow>();
            AddRow(rows, ContinueRow, Tr.T("home.row.continue", "Continue watching"), continueTiles);
            AddRow(rows, NewRow, Tr.T("home.row.new-episodes", "New episodes of your shows"), newTiles);
            if (yourShows != null)
                AddRow(rows, YourShowsRow, Tr.Data(yourShows.TitleKey, yourShows.Title, yourShows.TitleArgs),
                    HomeViewModel.RowTiles(yourShows).Select(t => FromTile(t, SyncActions.Open)).ToList());
            AddRow(rows, ForYouRow, Tr.T("home.row.for-you", "For you"), forYouItems.Select(i => FromTile(HomeViewModel.FeedTile(i), SyncActions.Play)).ToList());

            var local = TimeZoneInfo.ConvertTime(now, TimeZone ?? TimeZoneInfo.Utc);
            var pick = HomeHero.Pick(visible, checkById.Values, forYouItems, playingId, local);
            var hero = pick == null ? null : new SyncHero { Tile = HeroTile(pick, continueTiles, rows), Reason = pick.Reason };
            if (hero != null && hero.Tile == null) hero = null;

            var snapshot = new SyncSnapshot
            {
                GeneratedAt = Iso(now),
                Hero = hero,
                Rows = rows,
                NowPlaying = nowPlaying,
                Settings = new SyncSettings { UiLanguage = uiLanguage() ?? UiLanguages.EnglishCode },
            };
            snapshot.Version = VersionOf(snapshot);
            return snapshot;
        }

        /// A stable hash of everything the phone shows except generatedAt and nowPlaying.
        public static string VersionOf(SyncSnapshot snapshot)
        {
            var content = ApiJson.Serialize(new { hero = snapshot.Hero, rows = snapshot.Rows, settings = snapshot.Settings });
            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(content));
                var text = new StringBuilder(32);
                for (var i = 0; i < 16; i++) text.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
                return text.ToString();
            }
        }

        private static void AddRow(List<SyncRow> rows, string key, string title, List<SyncTile> items)
        {
            if (items.Count > 0)
                rows.Add(new SyncRow { Key = key, Title = title, Items = items });
        }

        private static SyncTile HeroTile(HomeHeroPick pick, IReadOnlyList<SyncTile> continueTiles, IReadOnlyList<SyncRow> rows)
        {
            SyncTile tile;
            switch (pick.Reason)
            {
                case HomeHero.NewEpisode:
                case HomeHero.OutToday:
                    var tv = HomeViewModel.NewEpisodeTiles(new[] { pick.Show }).FirstOrDefault();
                    tile = tv == null ? null : ShowTile(tv, pick.Show);
                    break;
                case HomeHero.Continue:
                    tile = continueTiles.FirstOrDefault(t => t.Id == pick.Id)?.Copy();
                    break;
                case HomeHero.ForYou:
                    tile = rows.FirstOrDefault(r => r.Key == ForYouRow)?.Items.FirstOrDefault(t => t.Id == pick.Id)?.Copy()
                        ?? FromTile(HomeViewModel.FeedTile(pick.Recommendation), SyncActions.Play);
                    break;
                default:
                    tile = null;
                    break;
            }
            if (tile != null)
                tile.Badge = HomeHero.Badge(pick) ?? tile.Badge;
            return tile;
        }

        /// A Continue watching card: resume where the viewer stopped, or play the next episode when it is up next.
        private static SyncTile ContinueTile(Tile tv, LibraryEntry e)
        {
            var upNext = e.State.TimeOffsetMs <= 1000;   // IsContinue: over a second in, or a series' next episode
            var tile = FromTile(tv, upNext ? SyncActions.Play : SyncActions.Resume);
            if (e.Type == MediaType.Series && TryEpisode(e.State.VideoId, out var season, out var episode))
            {
                tile.Season = season;
                tile.Episode = episode;
            }
            if (!upNext && e.State.DurationMs > 0)
                tile.RemainingMs = Math.Max(0, e.State.DurationMs - e.State.TimeOffsetMs);
            if (tile.Badge == null && upNext)
                tile.Badge = Tr.T("home.up-next", "Up next");
            return tile;
        }

        /// A New episodes card: play the first new episode, or open a show whose next episode is not out yet.
        private static SyncTile ShowTile(Tile tv, HomeViewModel.ShowCheck check)
        {
            var video = check.Fresh != null ? check.Fresh.First : check.Upcoming;
            var tile = FromTile(tv, check.Fresh != null ? SyncActions.Play : SyncActions.Open);
            if (video != null)
            {
                tile.VideoId = video.Id;
                if (video.Season > 0)
                {
                    tile.Season = video.Season;
                    tile.Episode = video.Episode;
                }
                tile.EpisodeTitle = string.IsNullOrEmpty(video.Title) ? null : video.Title;
                tile.Released = video.Released == null ? null : Iso(video.Released.Value);
            }
            return tile;
        }

        private static SyncTile FromTile(Tile t, string action) => new SyncTile
        {
            Id = t.Id,
            Type = t.Type == MediaType.Movie ? "movie" : "series",
            Name = t.Title,
            Poster = Blank(t.Poster),
            Background = Blank(t.Image),
            Logo = Blank(t.Logo),
            VideoId = Blank(t.VideoId),
            Progress = t.Progress > 0 ? Math.Round(Math.Min(1, t.Progress), 4) : (double?)null,
            Badge = Blank(t.Badge),
            Action = action,
        };

        private static bool TryEpisode(string videoId, out int season, out int episode)
        {
            season = episode = 0;
            var parts = (videoId ?? "").Split(':');
            return parts.Length >= 3
                && int.TryParse(parts[parts.Length - 2], NumberStyles.None, CultureInfo.InvariantCulture, out season)
                && int.TryParse(parts[parts.Length - 1], NumberStyles.None, CultureInfo.InvariantCulture, out episode);
        }

        private static string Blank(string text) => string.IsNullOrEmpty(text) ? null : text;

        private static string Iso(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    }

    public static class SyncActions
    {
        public const string Resume = "resume";
        public const string Play = "play";
        public const string Open = "open";
    }

    /// One card. Absent fields are left out of the JSON.
    [JsonObject(ItemNullValueHandling = NullValueHandling.Ignore)]
    public sealed class SyncTile
    {
        public string Id { get; set; }
        /// series | movie
        public string Type { get; set; }
        public string Name { get; set; }
        public string Poster { get; set; }
        public string Background { get; set; }
        public string Logo { get; set; }
        public string VideoId { get; set; }
        public int? Season { get; set; }
        public int? Episode { get; set; }
        public string EpisodeTitle { get; set; }
        /// 0..1, watch progress of the resumable episode or movie.
        public double? Progress { get; set; }
        public long? RemainingMs { get; set; }
        /// The TV's label: "New Episode", "New Season", "Up next", "Next episode · Fri", ...
        public string Badge { get; set; }
        /// ISO UTC release time of the episode the card points at.
        public string Released { get; set; }
        /// resume | play | open: what the phone's main button does.
        public string Action { get; set; }

        public SyncTile Copy() => (SyncTile)MemberwiseClone();
    }

    public sealed class SyncRow
    {
        /// continue | new | your-shows | foryou
        public string Key { get; set; }
        public string Title { get; set; }
        public IReadOnlyList<SyncTile> Items { get; set; } = Array.Empty<SyncTile>();
    }

    public sealed class SyncHero
    {
        public SyncTile Tile { get; set; }
        /// new-episode | continue | out-today | for-you
        public string Reason { get; set; }
    }

    public sealed class SyncSettings
    {
        public string UiLanguage { get; set; }
    }

    public sealed class SyncSnapshot
    {
        public string Version { get; set; }
        public bool Unchanged { get; set; }
        public string GeneratedAt { get; set; }
        /// Null when no rule picks a title.
        public SyncHero Hero { get; set; }
        public IReadOnlyList<SyncRow> Rows { get; set; } = Array.Empty<SyncRow>();
        /// status.playback while a session is active; null when nothing plays.
        public PlaybackSnapshot NowPlaying { get; set; }
        public SyncSettings Settings { get; set; }
    }

    public sealed class SyncUnchanged
    {
        public string Version { get; set; }
        public bool Unchanged { get; set; } = true;
    }
}
