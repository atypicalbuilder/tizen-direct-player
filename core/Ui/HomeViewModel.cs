using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Ru7100.Core.Ui
{
    /// Service: a Services-row card (opens that service's page). SeeAll: the last card of a service row (opens Browse
    /// with Tile.BrowsePreset). ServiceChip: a chip of a service page's header (Home, Series, Movies).
    public enum TileAction { Details, Resume, PlayFirst, Search, Browse, Queue, Addons, SignIn, Account, Motion, Home, Service, SeeAll, ServiceChip }

    /// Buttons of a popped card, left to right. Down from the card focuses the row; OK activates the focused one.
    public enum PopButton { Play, MyList, Rate, Info }

    /// Card shapes: Portrait posters, Landscape art (episode still or background with the title logo over it),
    /// Ranked (portrait with a big rank numeral, for Top 10 rows).
    public enum TileStyle { Portrait, Landscape, Ranked }

    public sealed class Tile
    {
        public string Id { get; set; }
        public MediaType Type { get; set; }
        public string Title { get; set; }
        /// Line under/over the card: "S2:E3 · 26m left", a feed reason, a release date.
        public string Subtitle { get; set; }
        public string Poster { get; set; }
        /// Landscape art: episode still or background image.
        public string Image { get; set; }
        /// Title logo drawn over landscape art.
        public string Logo { get; set; }
        public double Progress { get; set; }    // 0..1
        /// Corner label earned from data: "New Episode", "New Season", "Next episode · Fri", "Recently added".
        public string Badge { get; set; }
        public bool Watched { get; set; }
        public int Rank { get; set; }
        public TileAction Action { get; set; } = TileAction.Details;
        /// Billboard overrides for cards that are not catalog titles (no IMDb art, no extras): the backdrop, the facts
        /// line and the description. Null: the title's own (BackgroundFor(Id), type and extras).
        public string Background { get; set; }
        public string Facts { get; set; }
        public string Description { get; set; }
        /// The card art carries its own title treatment (a channel tile): no logo is drawn over it on the card.
        public bool ArtHasTitle { get; set; }
        /// Episode-level cards: the episode the card is about.
        public string VideoId { get; set; }
        public long ResumeMs { get; set; }
        /// Services-row card: the service and what its card and the billboard show.
        public ServiceCard ServiceCard { get; set; }
        /// See all card: the Browse filters it opens with.
        public IDictionary<BrowseFilter, string> BrowsePreset { get; set; }
    }

    public sealed class HomeRow
    {
        public string Key { get; set; }
        public string Title { get; set; }
        /// Ranked rows: what the rank badge on a popped card counts within ("series today"); null: the row title.
        public string RankScope { get; set; }
        public bool IsMenu { get; set; }
        public TileStyle Style { get; set; }
        public IReadOnlyList<Tile> Items { get; set; } = Array.Empty<Tile>();
    }

    /// Menu bar, then (hiding empty rows): Continue watching, New episodes of your shows, For you, Start something
    /// new, Top 10 movies/series, Short episodes, Your library, add-on catalog rows. Focus is remembered per row.
    /// OK means the same on every screen: it opens the title page. The one exception is Continue watching, whose
    /// cards resume at once. Play/Pause on a title plays it directly (while a trailer sounds it switches its sound).
    public sealed class HomeViewModel : Screen
    {
        /// How many series (latest activity first) the new-episodes check asks about, and how many at once.
        public const int NewEpisodeSeriesLimit = 24;
        public const int NewEpisodeConcurrency = 4;
        /// Cards of a row that are on screen before the viewer scrolls it: Start something new and Short episodes prefer
        /// titles that are not already among these in the discovery rows above them.
        public const int FrontCards = 6;
        /// Discovery rows shown above the Services row (the first takes the "For you" place); the rest follow it.
        public const int FeedRowsAboveServices = 3;
        public const int ShortRuntimeMinutes = 30;
        public const int ShortCandidates = 16;
        /// The billboard follows focus once it rests this long (fast scrolling doesn't load every background).
        public const int HeroDelayMs = 350;
        /// Idle time on a focused title before its preview starts (with sound unless Preview sound is off). The
        /// trailer always plays in the trailer view (full screen, rows slid down to a strip).
        public const int TrailerDelayMs = 2500;

        private static readonly string[] FixedOrder = { "menu", "continue", "new", "foryou", "services", "firsteps", "top:movie", "top:series", "short", "library" };

        private long focusChangedMs;
        internal const int TrailerLookupDelayMs = 500;
        private bool trailerLookupStarted;
        private string lastFocusKey;
        private string lastFocusedRowKey;
        private string lastFocusedTileId;
        private readonly RowTable rows = new RowTable();
        private readonly RowOrder order = new RowOrder(FixedOrder);

        /// Home's row keys in display order. Every change moves Version, so Rows is rebuilt only after one (it used to
        /// be rebuilt, with LINQ, several times per FocusedTile read: every tick and every layout).
        private sealed class RowOrder : System.Collections.ObjectModel.Collection<string>
        {
            public RowOrder(IEnumerable<string> keys) : base(new List<string>(keys)) { }
            public int Version { get; private set; }
            protected override void InsertItem(int index, string item) { base.InsertItem(index, item); Version++; }
            protected override void SetItem(int index, string item) { base.SetItem(index, item); Version++; }
            protected override void RemoveItem(int index) { base.RemoveItem(index); Version++; }
            protected override void ClearItems() { base.ClearItems(); Version++; }
        }

        /// The rows by key; every change moves Version (see RowOrder).
        private sealed class RowTable
        {
            private readonly Dictionary<string, HomeRow> map = new Dictionary<string, HomeRow>();
            public int Version { get; private set; }
            public bool TryGetValue(string key, out HomeRow row) => map.TryGetValue(key, out row);
            public bool ContainsKey(string key) => map.ContainsKey(key);
            public HomeRow this[string key]
            {
                get => map[key];
                set { map[key] = value; Version++; }
            }
            public bool Remove(string key)
            {
                if (!map.Remove(key))
                    return false;
                Version++;
                return true;
            }
        }

        private IReadOnlyList<HomeRow> rowsCache;
        private int rowsCacheOrder = -1, rowsCacheTable = -1;
        private readonly Dictionary<string, int> columns = new Dictionary<string, int> { ["menu"] = 1 };   // Up, OK is still Search
        private string focusedKey = "continue";
        /// Titles in My Library (not removed, not Stremio's continue-watching-only "temp" items).
        private IReadOnlyList<LibraryEntry> libraryEntries = Array.Empty<LibraryEntry>();
        private readonly HashSet<string> libraryIds = new HashSet<string>(StringComparer.Ordinal);
        /// Everything Continue watching and the new-episodes check may use: library titles and temp items (see InContinueScope).
        private IReadOnlyList<LibraryEntry> activeEntries = Array.Empty<LibraryEntry>();
        private IReadOnlyList<RecommendationItem> feed = Array.Empty<RecommendationItem>();

        public override ScreenKind Kind => ScreenKind.Home;

        /// The launch intro playing over Home on a cold start (LaunchIntro), or null.
        public LaunchIntro Intro { get; private set; }
        private Action afterIntro;

        /// Plays the launch intro over this Home when it is pushed; `afterIntro` runs once it has handed over (for
        /// example the "Continue watching?" offer, which must not appear over the intro).
        public HomeViewModel WithLaunchIntro(Action afterIntro = null, System.Threading.Tasks.Task loadAfter = null)
        {
            Intro = new LaunchIntro();
            this.afterIntro = afterIntro;
            this.loadAfter = loadAfter;
            startupReads = loadAfter;
            return this;
        }

        /// The start-up reads, kept for the intro's language gate (loadAfter is cleared once Home's first load waits).
        private System.Threading.Tasks.Task startupReads;

        /// The UI language the intro is drawn in is final: always, unless this build offers another language and the
        /// start-up reads (which apply the saved choice) are still running. Never parses a pack (UI thread).
        private bool IntroLanguageSettled =>
            startupReads == null || startupReads.IsCompleted || UiLanguages.StartupSettled || !UiLanguages.MayOfferChoice;

        /// The app's start-up reads (settings, sign-in, library): Home's first loads wait for them, while the intro
        /// plays straight away (lean start).
        private System.Threading.Tasks.Task loadAfter;

        /// Home has something to show behind the intro: its first content row and a billboard title.
        public bool ReadyForReveal
        {
            get
            {
                var visible = Rows;
                for (var i = 0; i < visible.Count; i++)
                    if (!visible[i].IsMenu)
                        return true;
                return false;
            }
        }

        /// True once the initial new-episodes pass (or a persisted cache of it) and the first billboard's extras have
        /// settled (success or failure), so the intro hand-off reveals Home without cards jumping or facts popping in.
        public bool InitialDataReady => ReadyForReveal && (freshShowsHydrated || !newEpisodesPending) && !heroExtrasPending;
        private bool newEpisodesPending;
        private bool heroExtrasPending;
        private bool freshShowsHydrated;
        private const string FreshShowsStoreKey = "ui/fresh-shows";

        /// No title row yet while rows are still on their way (a Home whose sources all came back empty is not loading).
        public bool LoadingRows => (PendingLoads > 0 || pendingFirstLoad != null) && !ReadyForReveal;

        /// Starts the intro (and its sound, together) once the painter can draw the logo; until then it holds the ink page.
        private void StartIntroIfReady(long nowMs)
        {
            if (Intro == null || Intro.Started || Intro.Done)
                return;
            if (!Intro.TryStart(nowMs, Services.LaunchIntroReady?.Invoke() ?? true, IntroLanguageSettled))
                return;
            Services.LaunchTrace?.Invoke("intro: start");
            if (Services.LaunchSoundEnabled)
                Services.LaunchSound?.Invoke();
        }

        /// Clock time for the layout (the intro's timeline).
        public long LayoutNowMs => NowMs;
        public override string Title => Service?.Name ?? Tr.T("home.title", "Home");

        /// Home (null), or one streaming service's page (docs/streaming-services.md): the same rows, billboard and
        /// pop-out cards, scoped to that service, with a chip bar instead of the menu and the service's tint.
        public Ru7100.Core.Addons.StreamingService Service { get; }

        /// Service page: which chip is current ("all", "series" or "movie"); its rows show that type.
        public string ServiceMode { get; private set; } = "all";

        public HomeViewModel(Ru7100.Core.Addons.StreamingService service = null)
        {
            Service = service;
            if (service == null)
                return;
            order.Clear();
            order.Add("menu");
            order.Add("svc:popular");
            order.Add("svc:new");
            foreach (var genre in ServiceRows.Genres)
                order.Add("svc:genre:" + genre);
            focusedKey = "svc:popular";
            columns["menu"] = 0;   // Up from the rows lands on the Home chip
        }

        public IReadOnlyList<HomeRow> Rows
        {
            get
            {
                if (rowsCache != null && rowsCacheOrder == order.Version && rowsCacheTable == rows.Version)
                    return rowsCache;
                var list = new List<HomeRow>(order.Count);
                foreach (var k in order)
                    if (rows.TryGetValue(k, out var row) && (row.IsMenu || row.Items.Count > 0))
                        list.Add(row);
                // The Services row is never the first row, so Home always opens on a title (AGENTS.md, 2026-11-20).
                var first = list.FindIndex(r => !r.IsMenu);
                if (first >= 0 && list[first].Key == "services" && first + 1 < list.Count)
                {
                    var services = list[first];
                    list.RemoveAt(first);
                    list.Insert(first + 1, services);
                }
                rowsCache = list.AsReadOnly();   // replaced, never changed: a caller may still hold the old one
                rowsCacheOrder = order.Version;
                rowsCacheTable = rows.Version;
                return rowsCache;
            }
        }

        private IReadOnlyList<HomeRow> cachedFocusedRowSource;
        private string cachedFocusedRowKey;
        private int cachedFocusedRowIndex;

        public int FocusedRowIndex
        {
            get
            {
                var visible = Rows;
                if (ReferenceEquals(cachedFocusedRowSource, visible) && cachedFocusedRowKey == focusedKey)
                    return cachedFocusedRowIndex;
                var index = Math.Min(1, visible.Count - 1);
                for (var i = 0; i < visible.Count; i++)
                    if (visible[i].Key == focusedKey)
                    {
                        index = i;
                        break;
                    }
                cachedFocusedRowSource = visible;
                cachedFocusedRowKey = focusedKey;
                cachedFocusedRowIndex = index;
                return index;
            }
        }

        public HomeRow FocusedRow
        {
            get
            {
                var visible = Rows;
                return visible.Count == 0 ? null : visible[FocusedRowIndex];
            }
        }
        public int FocusedColumn(HomeRow row) => row != null && columns.TryGetValue(row.Key, out var c) ? Math.Min(c, Math.Max(0, row.Items.Count - 1)) : 0;
        /// Title shown in the billboard (background art, title, facts, description).
        public Tile HeroTile { get; private set; }
        public MetaExtras HeroExtras { get; private set; }
        /// YouTube id of the trailer playing in the billboard, or null.
        public string TrailerId { get; private set; }
        public bool TrailerMuted { get; private set; } = true;
        private int trailerEndSeen;
        private int trailerStartSeen;
        private long trailerStartedMs = -1;
        private bool compactShown;

        /// Netflix trailer view: TrailerCompactDelayMs after the trailer's first frames, the facts fade out and the
        /// logo shrinks toward the bottom-left so the video shows; any end or navigation restores the full billboard.
        public bool TrailerCompact => TrailerId != null && trailerStartedMs >= 0 && NowMs - trailerStartedMs >= UiLayout.TrailerCompactDelayMs;

        private void TickTrailerCompact(long nowMs)
        {
            if (TrailerId != null && trailerStartedMs < 0 && Services.TrailerStartCount != trailerStartSeen && Services.StartedTrailerId == TrailerId)
                trailerStartedMs = nowMs;
            if (TrailerCompact != compactShown)
            {
                compactShown = TrailerCompact;
                Changed();
            }
        }
        /// The focused title's preview played to its end: it waits until focus moves away and comes back.
        private bool trailerPlayed;

        // ---- Pop-out trailer card (Netflix web hover card, UiServices.TrailerCards) ----

        /// The row title whose card is popped out, or null. Any key shrinks it; focus resting CardPopDelayMs pops it.
        public Tile PoppedTile { get; private set; }
        public string PoppedRowKey { get; private set; }
        /// Card trailer: IMDb title id (always) and YouTube fallback id (may be null), frozen when it starts.
        public string CardTrailerTitleId { get; private set; }
        public string CardTrailerVideoId { get; private set; }
        public bool CardTrailerPlaying => CardTrailerTitleId != null;
        /// Facts for the popped card (the billboard's extras when they belong to the same title).
        public MetaExtras CardExtras => PoppedTile != null && HeroTile != null && HeroTile.Id == PoppedTile.Id ? HeroExtras : null;
        public bool InLibrary(string id) => id != null && libraryIds.Contains(id);

        private long lastKeyMs;
        private long poppedAtMs;
        internal bool CardOpening { get; private set; }
        private bool cardDismissed;      // Back closed it: it waits until focus moves
        private bool popAfterNavigation; // set on return to Home: the next focus check keeps the card dismissed
        private bool cardTrailerPlayed;  // played to its end for this title: the card keeps the still art
        private int cardEndSeen;

        public Tile FocusedTile
        {
            get
            {
                var row = FocusedRow;
                return row == null || row.Items.Count == 0 ? null : row.Items[FocusedColumn(row)];
            }
        }

        protected internal override void OnPushed()
        {
            StartIntroIfReady(NowMs);
            if (Service != null)
            {
                SetRow("menu", "", ChipTiles(), menu: true);
                LoadServiceRows();
                return;
            }
            SetRow("menu", "", MenuTiles(), menu: true);
            var wait = loadAfter;
            loadAfter = null;
            if (wait != null && !wait.IsCompleted)
            {
                pendingFirstLoad = wait;   // Tick runs the first load on the UI thread once the reads are done
                return;
            }
            FirstLoad();
        }

        private System.Threading.Tasks.Task pendingFirstLoad;

        /// Called from Tick (UI thread): runs Home's first load once the start-up reads have finished.
        private void RunPendingFirstLoad()
        {
            if (pendingFirstLoad == null || !pendingFirstLoad.IsCompleted)
                return;
            // Without off-thread fetch, wait until after the intro beats so synchronous start work never drops frames.
            // With FetchOffUiThread (the TV), starting right away lets library/extras/new-episodes finish on workers
            // while the intro plays, with completions held until ShowHome.
            var now = NowMs;
            if (!Services.FetchOffUiThread && Intro != null && Intro.Started && !Intro.Done && Intro.Elapsed(now) >= 350 && !Intro.ShowHome(now))
                return;
            pendingFirstLoad = null;
            UiWork.Current = "Home.FirstLoad";
            SetRow("menu", "", MenuTiles(), menu: true);   // sign-in state may have changed the menu
            FirstLoad();
            Changed();
        }

        /// Home's first loads: library rows and catalog rows, in one place so the deferred lean-start path and the
        /// direct path load the same rows.
        private void FirstLoad()
        {
            Reload();
            LoadCatalogRows();
        }

        protected internal override void OnResumed()
        {
            TrailerId = null;   // back from another screen: wait for focus to rest again
            ShrinkCard();
            popAfterNavigation = true;   // back from the title page or playback: no card until the viewer navigates
            lastFocusKey = null;
            if (Service != null)
            {
                SetRow("menu", "", ChipTiles(), menu: true);
                return;
            }
            SetRow("menu", "", MenuTiles(), menu: true);
            Reload();
        }

        /// Home (the current section), Search, Browse, Queue; then one Settings item that holds the rarely used
        /// Add-ons, account and preview switches. A signed-out account keeps its own "Sign in" item.
        private IReadOnlyList<Tile> MenuTiles()
        {
            var tiles = new List<Tile>
            {
                new Tile { Id = "home", Title = Tr.T("home.menu.home", "Home"), Action = TileAction.Home },
                new Tile { Id = "search", Title = Tr.T("home.menu.search", "Search"), Action = TileAction.Search }
            };
            if (Services.Browse != null)
                tiles.Add(new Tile { Id = "browse", Title = Tr.T("home.menu.browse", "Browse"), Action = TileAction.Browse });
            if (Services.Queue != null)
                tiles.Add(new Tile { Id = "queue", Title = Tr.T("home.menu.queue", "Queue"), Action = TileAction.Queue });
            if (Services.Account != null && !Services.Account.IsSignedIn)
                tiles.Add(new Tile { Id = "signin", Title = Tr.T("signin.title", "Sign in to Stremio"), Action = TileAction.SignIn });
            if (Services.Player?.Settings != null || Services.Addons != null || Services.Account != null)
                tiles.Add(new Tile { Id = "settings", Title = Tr.T("home.menu.settings", "Settings"), Action = TileAction.Motion });
            return tiles;
        }

        /// Service page header: Home, Series and Movies switch the rows' type; Genres opens the service in Browse.
        private IReadOnlyList<Tile> ChipTiles() => new[]
        {
            new Tile { Id = "all", Title = Tr.T("home.menu.home", "Home"), Action = TileAction.ServiceChip },
            new Tile { Id = "series", Title = Tr.T("service.chip.series", "Series"), Action = TileAction.ServiceChip },
            new Tile { Id = "movie", Title = Tr.T("service.chip.movies", "Movies"), Action = TileAction.ServiceChip },
            new Tile { Id = "genres", Title = Tr.T("service.chip.genres", "Genres"), Action = TileAction.SeeAll, BrowsePreset = Preset(null) }
        };

        private MediaType? ModeType => ServiceMode == "series" ? MediaType.Series : ServiceMode == "movie" ? MediaType.Movie : (MediaType?)null;

        /// Browse filters for a See all card: this service, the page's type (series when it shows both) and the genre.
        private IDictionary<BrowseFilter, string> Preset(string genre)
        {
            var preset = new Dictionary<BrowseFilter, string>
            {
                [BrowseFilter.Service] = Service.Name,
                [BrowseFilter.Type] = ServiceMode == "movie" ? "Movies" : "Series"
            };
            if (genre != null)
                preset[BrowseFilter.Genre] = genre;
            return preset;
        }

        private static Tile SeeAll(IDictionary<BrowseFilter, string> preset) =>
            new Tile { Id = "seeall", Title = Tr.T("service.see-all", "See all"), Action = TileAction.SeeAll, BrowsePreset = preset };

        private static Tile TitleTile(Ru7100.Core.Addons.ServiceTitle t) => new Tile
        {
            Id = t.Meta.Id, Type = t.Meta.Type, Title = t.Meta.Name, Subtitle = t.Meta.ReleaseInfo, Poster = t.Meta.Poster,
            Image = UiFormat.CardArtFor(t.Meta.Id), Logo = UiFormat.LogoFor(t.Meta.Id)
        };

        /// Service page rows (mock 11): Popular in the US (ranked), New on the service, then genre rows; each ends in See all.
        private void LoadServiceRows()
        {
            var catalog = Services.ServiceCatalog;
            if (catalog == null)
                return;
            var service = Service;
            var type = ModeType;
            var now = Services.Clock.UtcNow.UtcDateTime;
            // Each chip change starts a new batch: the previous batch's requests are cancelled, and its answers are
            // dropped even when the viewer has come back to the same chip (Series → Movies → Series used to accept the
            // first Series batch's late rows).
            // The old batch is also disposed: a linked source stays registered on Lifetime until then. Its callbacks only
            // read IsCancellationRequested, which a disposed source still answers.
            var previous = serviceRowsBatch;
            previous?.Cancel();
            previous?.Dispose();
            var batch = serviceRowsBatch = CancellationTokenSource.CreateLinkedTokenSource(Lifetime);
            var cancel = batch.Token;
            Func<bool> current = () => batch == serviceRowsBatch && !cancel.IsCancellationRequested;
            var genresStarted = false;
            Action startGenres = () =>
            {
                if (genresStarted || !current()) return;
                genresStarted = true;
                foreach (var genre in ServiceRows.Genres)
                {
                    var g = genre;
                    Load(token => catalog.GetTitlesAsync(service, type, g, 0, ServiceRows.RowCount, token), page =>
                    {
                        if (!current()) return;
                        var tiles = page.Titles.Select(TitleTile).ToList();
                        if (tiles.Count > 0) tiles.Add(SeeAll(Preset(g)));
                        SetRow("svc:genre:" + g, BrowseViewModel.GenreLabel(g), tiles, TileStyle.Landscape);
                    }, _ => { }, cancel);
                }
            };
            // Popular (the first row) goes first; the genre rows follow once it has answered, so they don't compete
            // with it for the connection.
            Load(token => catalog.GetTitlesAsync(service, type, null, 0, ServiceRows.PopularCount, token), page =>
            {
                if (!current()) return;
                var tiles = page.Titles.Select((t, i) => { var tile = TitleTile(t); tile.Rank = i + 1; return tile; }).ToList();
                if (tiles.Count > 0) tiles.Add(SeeAll(Preset(null)));
                SetRow("svc:popular", Tr.F("service.popular-in", "Popular in the {0}", UiFormat.RegionName(Ru7100.Core.Addons.StreamingServices.Region)), tiles, TileStyle.Ranked);
                startGenres();
            }, _ => startGenres(), cancel);
            Load(token => catalog.GetNewAsync(service, now, ServiceRows.NewDays, ServiceRows.RowCount * 2, token), titles =>
            {
                if (!current()) return;
                var tiles = titles.Where(t => type == null || t.Meta.Type == type).Take(ServiceRows.RowCount).Select(TitleTile).ToList();
                if (tiles.Count > 0) tiles.Add(SeeAll(Preset(null)));
                SetRow("svc:new", Tr.F("service.new-on", "New on {0}", service.Name), tiles, TileStyle.Landscape);
            }, _ => { }, cancel);
        }

        private CancellationTokenSource serviceRowsBatch;

        private readonly Dictionary<string, ServiceCard> serviceCards = new Dictionary<string, ServiceCard>();

        /// Home's Services row (mock 10): one card per service, in the fixed order, as each service's numbers arrive.
        private void LoadServicesRow()
        {
            var cache = Services.ServiceSummaries;
            if (cache == null)
                return;
            var now = Services.Clock.UtcNow;
            foreach (var s in Ru7100.Core.Addons.StreamingServices.All)
            {
                var service = s;
                Load(token => cache.GetAsync(service, now, token), card =>
                {
                    if (card == null) return;
                    serviceCards[service.Id] = card;
                    SetRow("services", Tr.T("home.row.services", "Services"), Ru7100.Core.Addons.StreamingServices.All.Where(x => serviceCards.ContainsKey(x.Id)).Select(x =>
                    {
                        var c = serviceCards[x.Id];
                        return new Tile { Id = "service:" + x.Id, Title = x.Name, Action = TileAction.Service, ServiceCard = c, Image = c.CardArt };
                    }).ToList(), TileStyle.Landscape);
                }, _ => { });
            }
        }

        private sealed class LibraryLoad
        {
            public IReadOnlyList<LibraryEntry> Entries;
            public IReadOnlyDictionary<string, FreshEpisodes> CachedFresh;
        }

        /// Reloads library-driven rows and recommendations (after playback, sign-in, library edits).
        public void Reload()
        {
            if (Service != null)
                return;
            LoadServicesRow();
            var now = Services.Clock.UtcNow;
            // Signed out keeps the library rows: the library then holds only what was played on this TV (signing out
            // clears the account's copy), and it syncs to the account once one is linked.
            if (Services.Library != null)
            {
                var batch = ++libraryBatch;
                newEpisodesPending = false;
                var store = freshShows.Count == 0 ? Services.Store : null;
                Func<CancellationToken, Task<LibraryLoad>> fetch;
                if (store == null)
                    fetch = token => Services.Library.GetAllAsync(token).ContinueWith(
                        t => new LibraryLoad { Entries = t.GetAwaiter().GetResult() },
                        CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                else
                    fetch = async token => new LibraryLoad
                    {
                        Entries = await Services.Library.GetAllAsync(token).ConfigureAwait(false),
                        CachedFresh = await LoadCachedFreshShowsAsync(store, token).ConfigureAwait(false),
                    };
                Load(fetch, result =>
                {
                    if (batch != libraryBatch) return;
                    lastChecks = null;
                    activeEntries = (result.Entries ?? Array.Empty<LibraryEntry>()).Where(InContinueScope).ToList();
                    libraryEntries = activeEntries.Where(e => !e.Removed && !e.Temp).ToList();
                    libraryIds.Clear();
                    for (var i = 0; i < libraryEntries.Count; i++)
                        if (libraryEntries[i].Id != null)
                            libraryIds.Add(libraryEntries[i].Id);
                    if (freshShows.Count > 0)
                        freshShows = FilterCachedFreshShows(freshShows, activeEntries, now);
                    if (freshShows.Count == 0 && result.CachedFresh != null && result.CachedFresh.Count > 0)
                    {
                        var hydrated = FilterCachedFreshShows(result.CachedFresh, activeEntries, now);
                        if (hydrated.Count > 0)
                        {
                            freshShows = hydrated;
                            freshShowsHydrated = true;
                        }
                    }
                    SetContinueRow();
                    SetRowIfChanged("library", Tr.T("home.row.library", "Your library"), libraryEntries.OrderByDescending(e => e.Modified).ThenBy(e => e.Id, StringComparer.Ordinal).Select(e => new Tile
                    {
                        Id = e.Id, Type = e.Type, Title = e.Name, Poster = e.Poster,
                        Image = UiFormat.CardArtFor(e.Id), Logo = UiFormat.LogoFor(e.Id),
                        Watched = e.Type == MediaType.Movie && (e.State?.FlaggedWatched > 0 || e.State?.TimesWatched > 0),
                        Progress = e.State != null && e.State.DurationMs > 0 && e.State.TimeOffsetMs > 1000 ? Math.Min(1, e.State.TimeOffsetMs / (double)e.State.DurationMs) : 0
                    }).ToList(), TileStyle.Landscape);
                    PlaceFeedRows();
                    LoadNewEpisodes(activeEntries, now);
                    LoadShortEpisodes();
                }, _ => { });
            }
            LoadFeed();
        }

        private bool feedSubscribed;
        private int feedBatch, libraryBatch;

        /// The recommendation feed: one "For you" row, or, when the feed keeps its rows (the TV's discovery engine),
        /// its first row in the "For you" place and the others after the Services row. Reloads when a new feed is stored.
        private void LoadFeed()
        {
            if (Services.Recommendations == null)
                return;
            if (!feedSubscribed)
            {
                feedSubscribed = true;
                Action changed = () => Services.Dispatcher?.Post(() => { if (!Lifetime.IsCancellationRequested) LoadFeed(); });
                Services.RecommendationsChanged += changed;
                Lifetime.Register(() => Services.RecommendationsChanged -= changed);
            }
            var batch = ++feedBatch;
            if (Services.Recommendations is IRecommendationRowsFeed rowsFeed)
            {
                Load(token => rowsFeed.GetRowsAsync(token), list =>
                {
                    if (batch == feedBatch) ApplyFeedRows(list ?? Array.Empty<RecommendationRowView>());
                }, _ => { });
                return;
            }
            Load(token => Services.Recommendations.GetAsync(token), items =>
            {
                if (batch != feedBatch) return;
                feedRows = null;
                feed = (items ?? Array.Empty<RecommendationItem>()).Where(i => i?.Meta != null).ToList();
                SetRowIfChanged("foryou", Tr.T("home.row.for-you", "For you"), feed.Select(FeedTile).ToList(), TileStyle.Landscape);
                BuildFirstEpisodes();
                LoadShortEpisodes();
            }, _ => { });
        }

        /// A recommendation card (also the phone snapshot's For you and Your shows tiles, core/App/SyncSnapshot.cs).
        public static Tile FeedTile(RecommendationItem i) => new Tile
        {
            Id = i.Meta.Id, Type = i.Meta.Type, Title = i.Meta.Name, Subtitle = i.Reason, Poster = i.Meta.Poster,
            Image = UiFormat.CardArtFor(i.Meta.Id), Logo = UiFormat.LogoFor(i.Meta.Id)
        };

        /// The discovery feed's rows as it handed them out (null: the feed has no rows, one "For you" row).
        private IReadOnlyList<RecommendationRowView> feedRows;
        /// Row keys of the discovery rows now on Home: all of them, and those above the Services row ("foryou" first).
        private readonly HashSet<string> feedKeys = new HashSet<string>(StringComparer.Ordinal);
        private readonly List<string> frontFeedKeys = new List<string> { "foryou" };

        /// The rows that lead Home's discovery: shown above the Services row, in the feed's order.
        private static readonly HashSet<string> LeadingFeedRows = new HashSet<string>(StringComparer.Ordinal) { YourShowsRow, "new-for-you", "top-picks" };
        private const string YourShowsRow = "your-shows";

        private void ApplyFeedRows(IReadOnlyList<RecommendationRowView> list)
        {
            feedRows = list.Where(r => r?.Items != null && r.Items.Any(i => i?.Meta != null)).ToList();
            feed = feedRows.SelectMany(r => r.Items).Where(i => i?.Meta != null).GroupBy(i => i.Meta.Id).Select(g => g.First()).ToList();
            PlaceFeedRows();
            LoadShortEpisodes();
        }

        /// Lays out the discovery rows and the rows built from them (Start something new). Runs again whenever Continue
        /// watching or New episodes change, so a title is shown once:
        /// - a title in Continue watching is left out of every discovery row, and a show in New episodes out of "Your shows";
        /// - the leading rows (Your shows, New for you, Top picks; up to FeedRowsAboveServices of them) come before the
        ///   Services row, the first in the "For you" place; the others (Because you watched, genre rows, anime) after it.
        ///   Without any leading row the feed's first row takes the "For you" place, as before.
        private void PlaceFeedRows()
        {
            if (feedRows == null)
            {
                BuildFirstEpisodes();
                return;
            }
            var inContinue = RowIds("continue");
            var inNew = RowIds("new");
            var shown = new List<RecommendationRowView>();
            var seenKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in feedRows)
            {
                var items = row.Items.Where(i => i?.Meta?.Id != null && !inContinue.Contains(i.Meta.Id) && !(row.Id == YourShowsRow && inNew.Contains(i.Meta.Id))).ToList();
                if (items.Count > 0 && seenKeys.Add(row.Id ?? ""))
                    shown.Add(new RecommendationRowView { Id = row.Id, Title = row.Title, TitleKey = row.TitleKey, TitleArgs = row.TitleArgs, Items = items });
            }
            var front = shown.Where(r => r.Id != null && LeadingFeedRows.Contains(r.Id)).Take(FeedRowsAboveServices).ToList();
            if (front.Count == 0 && shown.Count > 0)
                front.Add(shown[0]);
            var rest = shown.Where(r => !front.Contains(r)).ToList();

            var keys = new HashSet<string>(front.Skip(1).Concat(rest).Select(r => "feed:" + r.Id), StringComparer.Ordinal);
            var removedAny = false;
            foreach (var stale in feedKeys.Where(k => !keys.Contains(k)).ToList())
                removedAny |= rows.Remove(stale);
            feedKeys.Clear();
            feedKeys.UnionWith(keys);
            frontFeedKeys.Clear();
            frontFeedKeys.Add("foryou");

            var targetOrder = order.Where(k => !k.StartsWith("feed:", StringComparison.Ordinal)).ToList();
            var foryouIdx = targetOrder.IndexOf("foryou");
            var at = foryouIdx >= 0 ? foryouIdx + 1 : targetOrder.IndexOf("services");
            if (at < 0) at = targetOrder.Count;
            foreach (var row in front.Skip(1))
            {
                var key = "feed:" + row.Id;
                targetOrder.Insert(Math.Min(at++, targetOrder.Count), key);
                frontFeedKeys.Add(key);
            }
            var servicesIdx = targetOrder.IndexOf("services");
            at = servicesIdx >= 0 ? servicesIdx + 1 : at;
            foreach (var row in rest)
            {
                var key = "feed:" + row.Id;
                targetOrder.Insert(Math.Min(at++, targetOrder.Count), key);
            }
            var orderChanged = order.Count != targetOrder.Count || !order.SequenceEqual(targetOrder, StringComparer.Ordinal);
            if (orderChanged)
            {
                order.Clear();
                foreach (var key in targetOrder)
                    order.Add(key);
            }

            if (front.Count == 0)
                SetRowIfChanged("foryou", Tr.T("home.row.for-you", "For you"), new List<Tile>(), TileStyle.Landscape);
            else
                SetRowIfChanged("foryou", front[0].Title == null ? Tr.T("home.row.for-you", "For you") : Tr.Data(front[0].TitleKey, front[0].Title, front[0].TitleArgs), RowTiles(front[0]), TileStyle.Landscape);
            foreach (var row in front.Skip(1))
                SetRowIfChanged("feed:" + row.Id, Tr.Data(row.TitleKey, row.Title, row.TitleArgs), RowTiles(row), TileStyle.Portrait);
            foreach (var row in rest)
                SetRowIfChanged("feed:" + row.Id, Tr.Data(row.TitleKey, row.Title, row.TitleArgs), RowTiles(row), TileStyle.Portrait);
            if (orderChanged || removedAny)
                Changed();
            BuildFirstEpisodes();
        }

        /// PlaceFeedRows runs on every Continue watching and New episodes change: a row whose cards did not change keeps
        /// its row object, so the layout and a popped card are not rebuilt for nothing.
        private void SetRowIfChanged(string key, string title, IReadOnlyList<Tile> items, TileStyle style)
        {
            if (rows.TryGetValue(key, out var old) && old.Title == title && old.Style == style && old.Items.Count == items.Count)
            {
                var same = true;
                for (var i = 0; i < items.Count && same; i++)
                    same = old.Items[i].Id == items[i].Id && old.Items[i].Title == items[i].Title
                        && old.Items[i].Subtitle == items[i].Subtitle && old.Items[i].Badge == items[i].Badge
                        && old.Items[i].VideoId == items[i].VideoId && old.Items[i].Poster == items[i].Poster
                        && old.Items[i].Image == items[i].Image && old.Items[i].Logo == items[i].Logo
                        && old.Items[i].Type == items[i].Type && old.Items[i].Action == items[i].Action
                        && old.Items[i].Progress == items[i].Progress && old.Items[i].ResumeMs == items[i].ResumeMs
                        && old.Items[i].Watched == items[i].Watched;
                if (same)
                    return;
            }
            SetRow(key, title, items, style);
        }

        /// Ids of the titles in one Home row (empty when the row is not there).
        private HashSet<string> RowIds(string key)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            if (rows.TryGetValue(key, out var row))
                foreach (var tile in row.Items)
                    if (tile?.Id != null)
                        ids.Add(tile.Id);
            return ids;
        }

        /// Titles already on screen at the front of the discovery rows above the Services row.
        private HashSet<string> FrontIds()
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var key in frontFeedKeys)
                if (rows.TryGetValue(key, out var row))
                    foreach (var tile in row.Items.Take(FrontCards))
                        if (tile?.Id != null)
                            ids.Add(tile.Id);
            return ids;
        }

        /// The "Your shows" row's reasons are short status labels ("New Season", "Season 3 · Jan 14"): shown as the
        /// card's corner badge (not repeated as the caption underneath), like the New episodes row.
        public static List<Tile> RowTiles(RecommendationRowView row) => row.Items.Where(i => i?.Meta != null).Select(i =>
        {
            var tile = FeedTile(i);
            if (row.Id == "your-shows")
            {
                tile.Badge = i.Reason;
                tile.Subtitle = null;
            }
            return tile;
        }).ToList();

        /// Shows with episodes that came out since the viewer last watched them (filled by the new-episodes check;
        /// kept between reloads so Continue watching keeps its labels at once).
        private IReadOnlyDictionary<string, FreshEpisodes> freshShows = new Dictionary<string, FreshEpisodes>();

        /// What came out for one show since it was last watched.
        public sealed class FreshEpisodes
        {
            public VideoInfo First, Latest;
            public int Count;
            public bool NewSeason => First != null && First.Episode == 1 && First.Season > 1;
            public string Badge => NewSeason ? Tr.T("home.badge.new-season", "New Season") : Tr.T("home.badge.new-episode", "New Episode");
        }

        /// A new episode moves its show up only when the viewer was watching it within this long before it came out
        /// (AGENTS.md, 2026-11-28).
        public static readonly TimeSpan FollowingWindow = TimeSpan.FromDays(30);

        /// Stremio's rule for what Continue watching may show: titles in the library, and titles watched without being
        /// added, which Stremio keeps as removed + temp items. A title removed from the library is not shown.
        public static bool InContinueScope(LibraryEntry e) => e != null && (!e.Removed || e.Temp);

        /// The viewer's latest activity on a title: the library item's modified time, which every play, progress save and
        /// watched mark moves. A series' lastWatched is the release date of its last watched episode (Stremio's rule
        /// for new-episode checks), so on its own it cannot order by recency; it only counts when it is later.
        public static DateTimeOffset LastActive(LibraryEntry e)
        {
            if (e == null)
                return DateTimeOffset.MinValue;
            var watched = e.State?.LastWatched;
            return watched.HasValue && watched.Value > e.Modified ? watched.Value : e.Modified;
        }

        /// The episode came out after the viewer's last activity on the show, and at most FollowingWindow after it.
        private static bool CameOutWhileFollowing(LibraryEntry e, DateTimeOffset? released)
        {
            if (e == null || !released.HasValue)
                return false;
            var active = LastActive(e);
            return released.Value > active && released.Value - active <= FollowingWindow;
        }

        /// The viewer was following the show when its new episodes started: the first of them came out after the
        /// viewer's last activity on it, within FollowingWindow. An episode that was already out when the viewer was
        /// last there does not count (the viewer left it unwatched), nor does one that came out long after.
        public static bool Following(LibraryEntry e, FreshEpisodes fresh) => CameOutWhileFollowing(e, fresh?.First?.Released);

        /// A followed series the viewer had caught up on (its last episode finished, so the library no longer has an
        /// "up next") that has a new episode out (Following): it comes back to Continue watching at that episode.
        /// Without this a weekly show left Continue watching after each episode and showed up only in New episodes.
        public static bool ReturnsWithNewEpisode(LibraryEntry e, FreshEpisodes fresh) =>
            e?.State != null && e.Type == MediaType.Series && fresh?.First?.Id != null && Following(e, fresh)
            && (!string.IsNullOrEmpty(e.State.VideoId) || !string.IsNullOrEmpty(e.State.Watched) || e.State.TimesWatched > 0);

        /// Continue watching, in order: titles stopped part-way, series whose next episode is up (after an episode is
        /// finished the library points at the next released one with a 1 ms offset, Stremio's "up next"), and followed
        /// series with a new episode (ReturnsWithNewEpisode). Most recent activity first (LastActive). A show whose newest
        /// episode came out within FollowingWindow after the viewer was last on it moves up as if watched when that
        /// episode came out; a show dropped long ago keeps its place (its card still carries the "New Episode" label).
        public static IReadOnlyList<LibraryEntry> ContinueOrder(IEnumerable<LibraryEntry> entries, IReadOnlyDictionary<string, FreshEpisodes> fresh)
        {
            fresh = fresh ?? new Dictionary<string, FreshEpisodes>();
            FreshEpisodes FreshFor(LibraryEntry e) => e?.Id != null && fresh.TryGetValue(e.Id, out var f) ? f : null;
            DateTimeOffset SortKey(LibraryEntry e)
            {
                var released = FreshFor(e)?.Latest?.Released;
                return CameOutWhileFollowing(e, released) ? released.Value : LastActive(e);
            }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            return (entries ?? Enumerable.Empty<LibraryEntry>())
                .Where(e => e?.Id != null && (IsContinue(e) || ReturnsWithNewEpisode(e, FreshFor(e))) && seen.Add(e.Id))
                .OrderByDescending(SortKey).ThenBy(e => e.Id, StringComparer.Ordinal).ToList();
        }

        public static IReadOnlyList<Tile> ContinueTiles(IEnumerable<LibraryEntry> entries, IReadOnlyDictionary<string, FreshEpisodes> fresh)
        {
            fresh = fresh ?? new Dictionary<string, FreshEpisodes>();
            return ContinueOrder(entries, fresh).Select(e =>
            {
                fresh.TryGetValue(e.Id, out var f);
                var tile = IsContinue(e) ? ContinueTile(e) : NewEpisodeContinueTile(e, f.First);
                if (f != null)
                    tile.Badge = f.Badge;
                return tile;
            }).ToList();
        }

        /// Stopped part-way (over a second in), or a series whose next episode is up.
        public static bool IsContinue(LibraryEntry e) =>
            e?.State != null && (e.State.TimeOffsetMs > 1000 || IsUpNext(e));

        private static bool IsUpNext(LibraryEntry e) =>
            e.Type == MediaType.Series && e.State.TimeOffsetMs > 0 && e.State.TimeOffsetMs <= 1000 && !string.IsNullOrEmpty(e.State.VideoId);

        private void SetContinueRow() =>
            SetRowIfChanged("continue", Tr.T("home.row.continue", "Continue watching"), ContinueTiles(activeEntries.Where(e => !Services.Viewing.Hidden(e.Id)), freshShows), TileStyle.Landscape);

        private Action HideAction(Tile tile)
        {
            if (tile.Action != TileAction.Resume || FocusedRow?.Key != "continue") return null;
            var column = FocusedColumn(FocusedRow);
            return () =>
            {
                ShrinkCard();
                Services.Viewing.Hide(tile.Id, true);
                RefreshVisibleRows();
                Shell.ShowDialog(new ConfirmDialog(tile.Title, Tr.T("home.continue.hidden", "Hidden from Continue watching. Play again to bring it back."),
                    new DialogButton(Tr.T("common.done", "Done"), null),
                    new DialogButton(Tr.T("home.continue.undo", "Undo"), () =>
                    {
                        Services.Viewing.Hide(tile.Id, false);
                        RefreshVisibleRows();
                        var list = rows["continue"].Items;
                        var i = 0;
                        while (i < list.Count && list[i].Id != tile.Id) i++;
                        columns["continue"] = i < list.Count ? i : Math.Min(column, Math.Max(0, list.Count - 1));
                        focusedKey = "continue";
                        Changed();
                    })));
            };
        }

        private IReadOnlyList<ShowCheck> lastChecks;

        private void RefreshVisibleRows()
        {
            SetContinueRow();
            if (lastChecks != null) SetNewRow(lastChecks);
            PlaceFeedRows();
            LoadShortEpisodes();
        }

        /// A caught-up show back in Continue watching at its new episode: "Up next", played from the start.
        private static Tile NewEpisodeContinueTile(LibraryEntry e, VideoInfo episode) => new Tile
        {
            Id = e.Id, Type = e.Type, Title = e.Name, Poster = e.Poster,
            Image = UiFormat.EpisodeStill(e.Id, episode.Season, episode.Episode) ?? UiFormat.CardArtFor(e.Id),
            Logo = UiFormat.LogoFor(e.Id),
            Subtitle = UiFormat.Facts(UiFormat.EpisodeColon(episode.Season, episode.Episode), Tr.T("home.up-next", "Up next")),
            Action = TileAction.Resume, VideoId = episode.Id, ResumeMs = 0
        };

        private static Tile ContinueTile(LibraryEntry e)
        {
            var parts = (e.State.VideoId ?? "").Split(':');
            int season = 0, episode = 0;
            var isEpisode = e.Type == MediaType.Series && parts.Length >= 3
                && int.TryParse(parts[parts.Length - 2], out season) && int.TryParse(parts[parts.Length - 1], out episode);
            var upNext = IsUpNext(e);
            var left = upNext ? Tr.T("home.up-next", "Up next") : e.State.DurationMs > 0 ? UiFormat.Remaining(e.State.DurationMs - e.State.TimeOffsetMs) : null;
            return new Tile
            {
                Id = e.Id, Type = e.Type, Title = e.Name, Poster = e.Poster,
                Image = isEpisode ? UiFormat.EpisodeStill(e.Id, season, episode) ?? UiFormat.CardArtFor(e.Id) : UiFormat.CardArtFor(e.Id),
                Logo = UiFormat.LogoFor(e.Id),
                Subtitle = UiFormat.Facts(isEpisode ? UiFormat.EpisodeColon(season, episode) : null, left),
                Progress = !upNext && e.State.DurationMs > 0 ? Math.Min(1, e.State.TimeOffsetMs / (double)e.State.DurationMs) : 0,
                Action = TileAction.Resume, VideoId = e.State.VideoId, ResumeMs = upNext ? 0 : e.State.TimeOffsetMs
            };
        }

        /// "Start something new": feed series nobody started yet (not in Continue watching or New episodes either), as
        /// S1:E1 cards that play the pilot. Series not already at the front of the discovery rows above come first, so
        /// the row adds titles instead of repeating "For you"; those fill in when there are not enough others.
        private void BuildFirstEpisodes()
        {
            var started = new HashSet<string>(activeEntries.Where(e => e.State != null && (e.State.TimeOffsetMs > 0 || e.State.TimesWatched > 0 || !string.IsNullOrEmpty(e.State.Watched) || !string.IsNullOrEmpty(e.State.VideoId))).Select(e => e.Id), StringComparer.Ordinal);
            started.UnionWith(RowIds("continue"));
            started.UnionWith(RowIds("new"));
            var front = FrontIds();
            var series = feed.Where(i => i.Meta.Type == MediaType.Series && i.Meta.Id != null && !started.Contains(i.Meta.Id)).ToList();
            var picked = series.Where(i => !front.Contains(i.Meta.Id)).Concat(series.Where(i => front.Contains(i.Meta.Id)));
            SetRowIfChanged("firsteps", Tr.T("home.row.first-episodes", "Start something new"), picked.Take(12).Select(i => new Tile
            {
                Id = i.Meta.Id, Type = MediaType.Series, Title = i.Meta.Name, Poster = i.Meta.Poster,
                Image = UiFormat.EpisodeStill(i.Meta.Id, 1, 1) ?? UiFormat.CardArtFor(i.Meta.Id), Logo = UiFormat.LogoFor(i.Meta.Id),
                Subtitle = "S1:E1 · " + (i.Reason ?? Tr.T("home.pilot", "Pilot")), Action = TileAction.PlayFirst, VideoId = i.Meta.Id + ":1:1"
            }).ToList(), TileStyle.Landscape);
        }

        private CancellationTokenSource shortLookup;

        /// "Short episodes": library and feed series whose runtime is under 30 minutes (runtime from IMetaExtras). Shows
        /// in Continue watching are left out (they already have a card), and series not already at the front of the
        /// discovery rows or in Start something new are asked about first.
        private void LoadShortEpisodes()
        {
            // Each call supersedes the previous one (library, then feed, then the next reload): a batch that answers
            // after a newer one started is dropped, so an earlier library-only batch never replaces the fuller row.
            shortLookup?.Cancel();
            shortLookup?.Dispose();
            shortLookup = null;
            if (Services.Extras == null)
                return;
            var inContinue = RowIds("continue");
            var shownAbove = FrontIds();
            shownAbove.UnionWith(RowIds("firsteps"));
            var pool = libraryEntries.Where(e => e.Type == MediaType.Series).Select(e => (e.Id, e.Name, e.Poster))
                .Concat(feed.Where(i => i.Meta.Type == MediaType.Series).Select(i => (i.Meta.Id, i.Meta.Name, i.Meta.Poster)))
                .Where(c => c.Item1 != null && !inContinue.Contains(c.Item1))
                .GroupBy(c => c.Item1).Select(g => g.First()).ToList();
            var candidates = pool.Where(c => !shownAbove.Contains(c.Item1)).Concat(pool.Where(c => shownAbove.Contains(c.Item1))).Take(ShortCandidates).ToList();
            if (candidates.Count == 0)
            {
                if (rows.Remove("short")) Changed();
                return;
            }
            shortLookup = new CancellationTokenSource();
            var extras = Services.Extras;
            Load(async token =>
            {
                using (var gate = new SemaphoreSlim(3))
                {
                    var found = await Task.WhenAll(candidates.Select(async c =>
                    {
                        await gate.WaitAsync(token).ConfigureAwait(false);
                        try { return (c, await extras.GetAsync(MediaType.Series, c.Item1, token).ConfigureAwait(false)); }
                        catch (Exception) when (!token.IsCancellationRequested) { return (c, (MetaExtras)null); }
                        finally { gate.Release(); }
                    })).ConfigureAwait(false);
                    return found.Where(f => UiFormat.RuntimeMinutes(f.Item2?.Runtime) is int m && m > 0 && m < ShortRuntimeMinutes)
                        .Select(f => new Tile
                        {
                            Id = f.c.Item1, Type = MediaType.Series, Title = f.c.Item2, Poster = f.c.Item3,
                            Image = UiFormat.CardArtFor(f.c.Item1), Logo = UiFormat.LogoFor(f.c.Item1), Subtitle = Tr.F("home.short.runtime", "{0} episodes", UiFormat.RuntimeText(f.Item2.Runtime))
                        }).ToList();
                }
            }, tiles =>
            {
                // New-episode checks can move a title into Continue while runtime lookups run.
                var current = RowIds("continue");
                tiles.RemoveAll(t => current.Contains(t.Id));
                SetRowIfChanged("short", Tr.T("home.row.short", "Short episodes"), tiles, TileStyle.Landscape);
            }, _ => { }, shortLookup.Token);
        }

        private void LoadNewEpisodes(IReadOnlyList<LibraryEntry> live, DateTimeOffset now)
        {
            if (Services.Catalog == null)
                return;
            var library = Services.Library;
            var catalog = Services.Catalog;
            var sources = Services.Sources;
            var batch = libraryBatch;
            newEpisodesPending = true;
            Load(token => CheckShowsAsync(catalog, library, live, now, token, sources), found =>
            {
                if (batch != libraryBatch) return;
                newEpisodesPending = false;
                // A show whose check failed this time (Cinemeta timed out) keeps what the last check found, so it does
                // not drop out of Continue watching for one failed request.
                var next = new Dictionary<string, FreshEpisodes>(StringComparer.Ordinal);
                foreach (var r in found)
                {
                    if (r?.Entry?.Id == null)
                        continue;
                    if (r.Fresh != null)
                        next[r.Entry.Id] = r.Fresh;
                    else if (r.Failed && freshShows.TryGetValue(r.Entry.Id, out var kept))
                        next[r.Entry.Id] = kept;
                }
                freshShows = next;
                freshShowsHydrated = true;
                var persistStore = Services.Store;
                if (persistStore != null)
                    _ = SaveCachedFreshShowsAsync(persistStore, next);
                SetContinueRow();
                lastChecks = found;
                SetNewRow(found);
                PlaceFeedRows();
            }, _ => { if (batch == libraryBatch) newEpisodesPending = false; });
        }

        private void SetNewRow(IReadOnlyList<ShowCheck> found)
        {
            // A show in Continue watching carries its new-episode label there; this row keeps the others and the
            // episodes coming this week.
            var inContinue = RowIds("continue");
            if (rows.TryGetValue("short", out var shorts) && shorts.Items.Any(t => inContinue.Contains(t.Id)))
                SetRow("short", shorts.Title, shorts.Items.Where(t => !inContinue.Contains(t.Id)).ToList(), shorts.Style);
            SetRowIfChanged("new", Tr.T("home.row.new-episodes", "New episodes of your shows"), NewEpisodeTiles(found.Where(r => r?.Entry != null && (r.Fresh == null || !inContinue.Contains(r.Entry.Id)))), TileStyle.Landscape);
        }

        internal static IReadOnlyDictionary<string, FreshEpisodes> FilterCachedFreshShows(IReadOnlyDictionary<string, FreshEpisodes> cached, IReadOnlyList<LibraryEntry> entries, DateTimeOffset now)
        {
            var result = new Dictionary<string, FreshEpisodes>(StringComparer.Ordinal);
            if (cached == null || cached.Count == 0 || entries == null)
                return result;
            foreach (var entry in entries)
            {
                if (entry?.Id == null || entry.Type != MediaType.Series || (entry.State?.NoNotif ?? false))
                    continue;
                // Validate both ends. A partially stale batch must be recomputed before
                // its first episode can become a Play target, including after an offline launch.
                if (!cached.TryGetValue(entry.Id, out var fresh)
                    || !Account.LibraryRules.IsNewEpisode(fresh?.First, entry, now)
                    || !Account.LibraryRules.IsNewEpisode(fresh.Latest, entry, now))
                    continue;
                result[entry.Id] = fresh;
            }
            return result;
        }

        private static async Task<IReadOnlyDictionary<string, FreshEpisodes>> LoadCachedFreshShowsAsync(IKeyValueStore store, CancellationToken token)
        {
            try
            {
                var json = await store.ReadAsync(FreshShowsStoreKey, token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(json))
                    return null;
                return Newtonsoft.Json.JsonConvert.DeserializeObject<Dictionary<string, FreshEpisodes>>(json);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static async Task SaveCachedFreshShowsAsync(IKeyValueStore store, IReadOnlyDictionary<string, FreshEpisodes> fresh)
        {
            try
            {
                var json = Newtonsoft.Json.JsonConvert.SerializeObject(fresh);
                await store.WriteAsync(FreshShowsStoreKey, json, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception) { }
        }

        /// One show's result from the new-episodes check: what came out since it was last watched, or the next
        /// episode due within a week.
        public sealed class ShowCheck
        {
            public LibraryEntry Entry;
            public FreshEpisodes Fresh;
            public VideoInfo Upcoming;
            /// The show's metadata could not be fetched: nothing is known this time.
            public bool Failed;
        }

        /// Parity C8/C9 without the stream-viability check: series with notifications on whose released,
        /// unwatched episodes came out since the latest activity, newest first; then shows with
        /// an episode coming within a week ("Next episode · Fri").
        public static async Task<IReadOnlyList<Tile>> FindNewEpisodesAsync(ICatalog catalog, ILibrary library, IReadOnlyList<LibraryEntry> entries, DateTimeOffset now, CancellationToken token, ISourceResolver sources = null) =>
            NewEpisodeTiles(await CheckShowsAsync(catalog, library, entries, now, token, sources).ConfigureAwait(false));

        /// Checks the most recently active series (notifications on; library titles and Stremio's temp continue-watching
        /// items) for released, unwatched episodes that came out since the latest activity, and for an
        /// episode due within a week. Ordered by LastActive: by lastWatched (an episode's release date) a show watched
        /// today but released years ago fell behind the limit and was never checked. A failed check comes back as Failed.
        public static async Task<IReadOnlyList<ShowCheck>> CheckShowsAsync(ICatalog catalog, ILibrary library, IReadOnlyList<LibraryEntry> entries, DateTimeOffset now, CancellationToken token, ISourceResolver sources = null)
        {
            var candidates = (entries ?? Array.Empty<LibraryEntry>())
                .Where(e => e?.Id != null && e.Type == MediaType.Series && InContinueScope(e) && !(e.State?.NoNotif ?? false))
                .GroupBy(e => e.Id).Select(g => g.First())
                .OrderByDescending(LastActive).ThenBy(e => e.Id, StringComparer.Ordinal).Take(NewEpisodeSeriesLimit).ToList();
            using (var gate = new SemaphoreSlim(NewEpisodeConcurrency, NewEpisodeConcurrency))
            {
                var tasks = candidates.Select(async entry =>
                {
                    await gate.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        var meta = await catalog.GetMetaAsync(MediaType.Series, entry.Id, token).ConfigureAwait(false);
                        var videos = meta?.Videos ?? Array.Empty<VideoInfo>();
                        // A stream listing can make a title playable early, but is not an air date.
                        var fresh = videos.Where(v => Account.LibraryRules.IsNewEpisode(v, entry, now)
                            && !library.IsWatched(entry, meta, v.Id)).ToList();
                        if (fresh.Count > 0)
                            return new ShowCheck
                            {
                                Entry = entry,
                                Fresh = new FreshEpisodes
                                {
                                    First = fresh.OrderBy(v => v.Season).ThenBy(v => v.Episode).First(),
                                    Latest = fresh.OrderByDescending(v => v.Released).First(),
                                    Count = fresh.Count
                                }
                            };
                        var next = videos.Where(v => v.Season > 0 && v.Released != null && v.Released > now && v.Released <= now.AddDays(7) && !library.IsWatched(entry, meta, v.Id)).OrderBy(v => v.Released).FirstOrDefault();
                        return next != null ? new ShowCheck { Entry = entry, Upcoming = next } : null;
                    }
                    catch (Exception) when (!token.IsCancellationRequested)
                    {
                        return new ShowCheck { Entry = entry, Failed = true };
                    }
                    finally
                    {
                        gate.Release();
                    }
                }).ToList();
                var results = await Task.WhenAll(tasks).ConfigureAwait(false);
                return results.Where(r => r != null).ToList();
            }
        }

        /// New episodes first (newest release first), then shows with an episode due this week (soonest first).
        public static IReadOnlyList<Tile> NewEpisodeTiles(IEnumerable<ShowCheck> checks)
        {
            var list = checks.Where(c => c != null).ToList();
            var fresh = list.Where(c => c.Fresh != null).OrderByDescending(c => c.Fresh.Latest.Released).Select(c => new Tile
            {
                Id = c.Entry.Id, Type = MediaType.Series, Title = c.Entry.Name, Poster = c.Entry.Poster,
                Image = UiFormat.EpisodeStill(c.Entry.Id, c.Fresh.First.Season, c.Fresh.First.Episode) ?? UiFormat.CardArtFor(c.Entry.Id),
                Logo = UiFormat.LogoFor(c.Entry.Id),
                Subtitle = UiFormat.EpisodeColon(c.Fresh.First) + (c.Fresh.Count > 1 ? " · " + Tr.P("home.new-episodes-count", c.Fresh.Count, one: "{0} new episode", other: "{0} new episodes") : ""),
                Badge = c.Fresh.Badge, VideoId = c.Fresh.First.Id
            });
            var upcoming = list.Where(c => c.Fresh == null && c.Upcoming != null).OrderBy(c => c.Upcoming.Released).Select(c => new Tile
            {
                Id = c.Entry.Id, Type = MediaType.Series, Title = c.Entry.Name, Poster = c.Entry.Poster,
                Image = UiFormat.CardArtFor(c.Entry.Id), Logo = UiFormat.LogoFor(c.Entry.Id),
                Subtitle = UiFormat.EpisodeColon(c.Upcoming),
                Badge = Tr.F("home.badge.next-episode-day", "Next episode · {0}", Tr.Day(c.Upcoming.Released.Value.DayOfWeek)), VideoId = c.Upcoming.Id
            });
            return fresh.Concat(upcoming).ToList();
        }

        private void LoadCatalogRows()
        {
            if (Services.CatalogRows == null || Services.Catalog == null)
                return;
            Load(token => Services.CatalogRows.GetRowsAsync(token), specs =>
            {
                var sawTop = new HashSet<MediaType>();
                foreach (var spec in specs ?? Array.Empty<CatalogRowSpec>())
                {
                    // Cinemeta's "top" catalog becomes the ranked Top 10 row for its type.
                    var top = spec.CatalogId == "top" && spec.AddonId == "com.linvo.cinemeta" && sawTop.Add(spec.Type);
                    var key = top ? "top:" + (spec.Type == MediaType.Movie ? "movie" : "series") : "catalog:" + spec.AddonId + "/" + spec.Type + "/" + spec.CatalogId;
                    if (!order.Contains(key))
                        order.Add(key);
                    var captured = spec;
                    Load(token => Services.Catalog.GetCatalogAsync(captured.AddonId, captured.CatalogId, captured.Type, 0, token), items =>
                    {
                        var list = (items ?? Array.Empty<MetaSummary>()).ToList();
                        if (top)
                            SetRow(key, captured.Type == MediaType.Movie ? Tr.T("home.row.top-movies", "Top 10 movies today") : Tr.T("home.row.top-series", "Top 10 series today"),
                                list.Take(10).Select((m, i) => new Tile { Id = m.Id, Type = m.Type, Title = m.Name, Subtitle = m.ReleaseInfo, Poster = m.Poster, Rank = i + 1 }).ToList(), TileStyle.Ranked,
                                rankScope: captured.Type == MediaType.Movie ? Tr.T("home.rank-scope.movies", "movies today") : Tr.T("home.rank-scope.series", "series today"));
                        else
                            SetRow(key, captured.Title, list.Select(m => new Tile { Id = m.Id, Type = m.Type, Title = m.Name, Subtitle = m.ReleaseInfo, Poster = m.Poster }).ToList(), TileStyle.Portrait);
                    }, _ => { });
                }
            }, _ => { });
        }

        private void SetRow(string key, string title, IReadOnlyList<Tile> items, TileStyle style = TileStyle.Portrait, bool menu = false, string rankScope = null)
        {
            // Keep focus on the same tile when a row reloads.
            string focusedId = null;
            if (rows.TryGetValue(key, out var old) && old.Items.Count > 0
                && (columns.ContainsKey(key) || (focusedKey == key && (PoppedTile != null || Services.RecentlyInteracted(NowMs)))))
                focusedId = old.Items[FocusedColumn(old)].Id;
            rows[key] = new HomeRow { Key = key, Title = title, Items = items, IsMenu = menu, Style = style, RankScope = rankScope };
            if (focusedId != null)
            {
                var index = 0;
                while (index < items.Count && items[index].Id != focusedId) index++;
                columns[key] = index < items.Count ? index : Math.Min(FocusedColumn(old), Math.Max(0, items.Count - 1));
            }
            Changed();
        }

        /// Trailer view: while a trailer plays, the rows slide down to a thin strip, the menu hides and the
        /// billboard keeps only the logo and one line. Any key ends it (that key only restores the UI) and the
        /// trailer starts again once focus has rested for TrailerDelayMs.
        public bool Immersive => TrailerId != null;

        /// Trailer view buttons, as on Netflix: 0 = Play, 1 = More info (the title page).
        public int HeroButton { get; private set; }
        public static string[] HeroButtons => new[] { Tr.T("home.hero.play", "Play"), Tr.T("home.hero.more-info", "More info") };

        public override bool HandleKey(KeyPress key)
        {
            if (Intro != null && Intro.HandleKey(NowMs))
            {
                Changed();
                return true;
            }
            if (key.Key == RemoteKey.PlayPause || key.Key == RemoteKey.Play)
            {
                // The direct play key always plays the focused title (user, 2026-11-19), also while a preview is
                // sounding or the trailer view is up. Preview sound is the "Preview sound" setting, not a key.
                var focused = Immersive ? HeroTile ?? FocusedTile : FocusedTile;
                if (focused != null && FocusedRow != null && !FocusedRow.IsMenu && IsTitle(focused))
                {
                    ShrinkCard();
                    cardDismissed = true;
                    PlayNow(focused);
                }
                return true;
            }
            if (Immersive)
                return ImmersiveKey(key);
            // Every other key restarts the pop-out dwell, even one that doesn't move focus (Left on the first tile).
            lastKeyMs = key.AtMs;
            if (PoppedTile != null)
                return PoppedKey(key);
            var handled = Navigate(key);
            NoteFocus(key.AtMs);
            return handled;
        }

        /// Trailer view: Left/Right move between Play and More info, OK activates; any other key (or Left/Right past
        /// either button) stops the trailer and brings the page back without moving focus.
        private bool ImmersiveKey(KeyPress key)
        {
            var tile = HeroTile;
            switch (key.Key)
            {
                case RemoteKey.Left when HeroButton > 0:
                    HeroButton--;
                    return true;
                case RemoteKey.Right when HeroButton < HeroButtons.Length - 1:
                    HeroButton++;
                    return true;
                case RemoteKey.Select:
                case RemoteKey.Info:
                    var play = key.Key == RemoteKey.Select && HeroButton == 0;
                    DismissTrailer(key.AtMs);
                    if (tile == null) return true;
                    if (!play) OpenDetails(tile);
                    else if (tile.Action == TileAction.Resume) Open(tile);
                    else PlayTile(tile, 0);
                    return true;
                default:   // Back, Up, Down, or past either button: the page comes back; focus stays put
                    DismissTrailer(key.AtMs);
                    return true;
            }
        }

        /// Button of the popped card that has focus, or null while focus is on the card itself (the tile level).
        public PopButton? CardButton { get; private set; }

        /// Play, My List (with a library), Rate (with a feedback sink), More info.
        public IReadOnlyList<PopButton> CardButtons
        {
            get
            {
                var list = new List<PopButton> { PopButton.Play };
                if (Services.Library != null && Services.Catalog != null) list.Add(PopButton.MyList);
                if (Services.Feedback != null) list.Add(PopButton.Rate);
                list.Add(PopButton.Info);
                return list;
            }
        }

        /// What OK does on a title card, popped or not: Continue watching resumes, every other title opens its page.
        public static PopButton OkButton(Tile tile) => tile != null && tile.Action == TileAction.Resume ? PopButton.Play : PopButton.Info;

        /// Popped card. On the card itself every key does what it does on the tile (OK, arrows that move on at once,
        /// the colour shortcuts), except Down, which steps into the card's button row. In the row Left/Right move
        /// between Play, My List, Rate and More info, OK activates, Up returns to the card, Down goes on to the next
        /// row and Back shrinks the card. Focus is never trapped and every button is reachable with the arrows.
        private bool PoppedKey(KeyPress key)
        {
            var tile = PoppedTile;
            var buttons = CardButtons;
            if (CardButton != null)
            {
                var at = Math.Max(0, buttons.ToList().IndexOf(CardButton.Value));
                switch (key.Key)
                {
                    case RemoteKey.Left: CardButton = buttons[Math.Max(0, at - 1)]; return true;
                    case RemoteKey.Right: CardButton = buttons[Math.Min(buttons.Count - 1, at + 1)]; return true;
                    case RemoteKey.Up: CardButton = null; return true;
                    case RemoteKey.Select:
                        ActivateCardButton(tile, CardButton.Value);
                        return true;
                }
            }
            switch (key.Key)
            {
                case RemoteKey.Down when CardButton == null:
                    CardButton = buttons[0];
                    return true;
                case RemoteKey.Select:
                    ActivateCardButton(tile, OkButton(tile));
                    return true;
                case RemoteKey.Info:
                case RemoteKey.Blue:
                    ActivateCardButton(tile, PopButton.Info);
                    return true;
                case RemoteKey.Green:
                    ToggleMyList(tile);
                    return true;
                case RemoteKey.Back:
                    ShrinkCard();
                    cardDismissed = true;
                    return true;
                default:
                    ShrinkCard();
                    var handled = Navigate(key);
                    NoteFocus(key.AtMs);
                    return handled;
            }
        }

        private void ActivateCardButton(Tile tile, PopButton button)
        {
            switch (button)
            {
                case PopButton.MyList:
                    ToggleMyList(tile);
                    return;
                case PopButton.Rate:
                    RateDialog.Show(Shell, Services.Feedback, new MetaSummary { Id = tile.Id, Type = tile.Type, Name = tile.Title, Poster = tile.Poster }, hide: HideAction(tile));
                    return;
            }
            ShrinkCard();
            cardDismissed = true;
            if (button == PopButton.Play) PlayNow(tile);
            else OpenDetails(tile);
        }

        /// Plays the card's episode: a Continue watching card from where it stopped, anything else from the start.
        private void PlayNow(Tile tile) => PlayTile(tile, tile.Action == TileAction.Resume ? tile.ResumeMs : 0);

        /// Green on a popped card: "My List" is the Stremio library (add needs the full meta, so it loads first).
        private void ToggleMyList(Tile tile)
        {
            if (Services.Library == null || Services.Catalog == null)
                return;
            if (InLibrary(tile.Id))
                Run(token => Services.Library.RemoveAsync(tile.Id, token), () => { Shell.ShowToast(Tr.T("library.removed", "Removed from my library")); Reload(); });
            else
                Run(async token =>
                {
                    var meta = await Services.Catalog.GetMetaAsync(tile.Type, tile.Id, token).ConfigureAwait(false);
                    await Services.Library.AddAsync(meta, token).ConfigureAwait(false);
                }, () => { Shell.ShowToast(Tr.T("library.added", "Added to my library")); Reload(); });
        }

        private void ShrinkCard()
        {
            if (PoppedTile == null && CardTrailerTitleId == null)
                return;
            PoppedTile = null;
            CardOpening = false;
            PoppedRowKey = null;
            CardButton = null;
            CardTrailerTitleId = null;
            CardTrailerVideoId = null;
            Changed();
        }

        /// Pops the focused row title once focus rests (and a key was pressed recently: never on launch or while the
        /// TV idles), then starts its trailer under the preview rules. Only one trailer plays: the billboard's trailer
        /// view never starts while cards are on.
        private void TickCard(long nowMs)
        {
            var tile = FocusedTile;
            var row = FocusedRow;
            if (Shell?.Dialog != null)
                lastKeyMs = nowMs;   // a dialog or card menu: the dwell starts over once it closes
            if (PoppedTile != null && (tile?.Id != PoppedTile.Id || row?.Key != PoppedRowKey || Shell?.Dialog != null || Shell?.Current != this))
                ShrinkCard();
            else if (PoppedTile != null && tile != PoppedTile)
                PoppedTile = tile;   // the row reloaded (My List, progress): same title, fresh card facts; the trailer plays on
            if (tile == null || row == null || row.IsMenu || !IsTitle(tile))
                return;
            if (PoppedTile == null)
            {
                if (cardDismissed || Shell?.Dialog != null || !Services.RecentlyInteracted(nowMs))
                    return;
                var dwell = nowMs - Math.Max(focusChangedMs, lastKeyMs);
                if (!trailerLookupStarted && Service == null && Intro == null && dwell >= TrailerLookupDelayMs
                    && Services.TrailerPlayback && Services.AutoplayPreviews && Services.HomeTrailers != null)
                {
                    trailerLookupStarted = true;
                    Services.HomeTrailers.Warm(tile.Id);
                }
                if (dwell < Services.CardPopDelayMs)
                    return;
                PoppedTile = tile;
                PoppedRowKey = row.Key;
                poppedAtMs = nowMs;
                CardOpening = Services.Player?.Settings?.ReducedMotion != true;
                Changed();
            }
            // One extra layout after the grow. Never place fixed-size controls outside a moving panel.
            if (CardOpening && nowMs - poppedAtMs >= UiLayout.ExpansionMs(FocusedRow?.Style ?? TileStyle.Landscape))
            {
                CardOpening = false;
                Changed();
            }
            // The player reports the end by the YouTube id it played; an IMDb-only trailer has none, so its end comes as
            // the title id (or null): either one ends this card's trailer.
            var ended = Services.EndedTrailerId;
            if (CardTrailerTitleId != null && Services.TrailerEndCount != cardEndSeen && (ended == CardTrailerVideoId || ended != null && ended == CardTrailerTitleId))
            {
                CardTrailerTitleId = null;   // played once: the card keeps the still art until focus moves
                CardTrailerVideoId = null;
                cardTrailerPlayed = true;
                Changed();
            }
            // The trailer starts once the title's extras are in (they carry the YouTube fallback id), or after a
            // second without them (IMDb needs only the title id).
            var extrasReady = CardExtras != null || nowMs - poppedAtMs >= 1000
                || (trailerLookupStarted && Services.HomeTrailers?.HasTrailer(tile.Id) == true);
            if (CardTrailerTitleId == null && !cardTrailerPlayed && extrasReady && Services.TrailerPlayback && Services.AutoplayPreviews && Services.RecentlyInteracted(nowMs))
            {
                CardTrailerTitleId = PoppedTile.Id;
                CardTrailerVideoId = CardExtras?.TrailerId;
                TrailerMuted = !Services.PreviewSound;
                cardEndSeen = Services.TrailerEndCount;
                Changed();
            }
        }

        private void DismissTrailer(long nowMs)
        {
            TrailerId = null;   // dismissed: it waits until focus moves away and comes back
            trailerPlayed = true;
            focusChangedMs = nowMs;
            HeroButton = 0;
        }

        private Tile preloadedTile;
        private bool preloadedAtLaunch;

        /// The focused Continue watching card plays on OK, so it is prepared once focus has rested on it: after a key, or
        /// once when the app has just started. Moving on gives up one that is not ready.
        private void TickPreload(long nowMs)
        {
            if (Service != null || !(Services.Player is IPreloadControls preloads))
                return;
            var tile = FocusedTile;
            if (tile?.Action != TileAction.Resume)
                tile = null;
            if (tile == preloadedTile || (tile != null && preloadedTile != null && tile.Type == preloadedTile.Type
                && tile.Id == preloadedTile.Id && tile.VideoId == preloadedTile.VideoId))
                return;
            if (preloadedTile != null)
            {
                preloadedTile = null;
                preloads.CancelPreload();
            }
            if (tile == null || Intro != null || Shell?.Dialog != null || nowMs - Math.Max(focusChangedMs, lastKeyMs) < Services.CardPopDelayMs
                || preloadedAtLaunch && !Services.RecentlyInteracted(nowMs))
                return;
            preloadedAtLaunch = true;
            preloadedTile = tile;
            preloads.Preload(tile.Type, tile.Id, tile.Type == MediaType.Movie ? null : tile.VideoId, tile.ResumeMs > 0 && tile.Progress >= 0.9);
        }

        private void NoteFocus(long nowMs)
        {
            var row = FocusedRow;
            var tile = row == null || row.Items.Count == 0 ? null : row.Items[FocusedColumn(row)];
            var rowKey = row?.Key;
            var tileId = tile?.Id;
            if (lastFocusKey != null && rowKey == lastFocusedRowKey && tileId == lastFocusedTileId)
                return;
            lastFocusKey = "";
            lastFocusedRowKey = rowKey;
            lastFocusedTileId = tileId;
            trailerLookupStarted = false;
            focusChangedMs = nowMs;
            HeroButton = 0;
            TrailerId = null;
            trailerPlayed = false;
            ShrinkCard();
            cardDismissed = popAfterNavigation;
            popAfterNavigation = false;
            cardTrailerPlayed = false;
        }

        private int lastIntroPhase = -1;

        protected internal override void Tick(long nowMs)
        {
            RunPendingFirstLoad();
            if (Intro != null)
            {
                StartIntroIfReady(nowMs);
                var wasHandingOff = Intro.HandingOff;
                Intro.Tick(nowMs, ReadyForReveal && (Services.LaunchHandoffReady?.Invoke() ?? true));
                if (!wasHandingOff && Intro.HandingOff)
                    Services.LaunchTrace?.Invoke("intro: hand-off (" + Rows.Count(r => !r.IsMenu) + " rows)");
                var phase = Intro.VisualPhase(nowMs);
                if (Intro.Done)
                {
                    Services.LaunchTrace?.Invoke("intro: done");
                    Intro = null;
                    lastIntroPhase = -1;
                    var then = afterIntro;
                    afterIntro = null;
                    then?.Invoke();
                    Changed();
                }
                else if (phase != lastIntroPhase)
                {
                    lastIntroPhase = phase;
                    Changed();   // only rebuild at discrete intro keyframes, never mid-flight
                }
            }
            TickTrailerCompact(nowMs);
            NoteFocus(nowMs);
            TickPreload(nowMs);
            if (TrailerId != null && Services.TrailerEndCount != trailerEndSeen && Services.EndedTrailerId == TrailerId)
            {
                TrailerId = null;   // played once: back to the still art until focus comes back
                trailerPlayed = true;
                Changed();
            }
            if (Shell?.Dialog != null)
            {
                // Never start a trailer (or the trailer view) behind a dialog or card menu.
                focusChangedMs = Math.Max(focusChangedMs, nowMs - TrailerDelayMs + 1000);
            }
            var tile = FocusedTile;
            if (tile != null && tile.Action == TileAction.Service)
            {
                // A Services-row card: the billboard describes the service once focus rests (no extras, no trailer).
                if (HeroTile != tile && (HeroTile == null || nowMs - focusChangedMs >= HeroDelayMs))
                {
                    HeroTile = tile;
                    HeroExtras = null;
                    TrailerId = null;
                    Changed();
                }
                return;
            }
            if (tile == null || !IsTitle(tile))
                return;
            if ((HeroTile == null || HeroTile.Id != tile.Id) && (HeroTile == null || nowMs - focusChangedMs >= HeroDelayMs))
            {
                HeroTile = tile;
                HeroExtras = null;
                TrailerId = null;
                if (Services.Extras != null && IsTitle(tile))
                {
                    var wanted = tile;
                    heroExtrasPending = true;
                    Load(token => Services.Extras.GetAsync(wanted.Type, wanted.Id, token), extras =>
                    {
                        if (HeroTile?.Id == wanted.Id)
                        {
                            heroExtrasPending = false;
                            HeroExtras = extras;
                        }
                    }, _ =>
                    {
                        if (HeroTile?.Id == wanted.Id)
                            heroExtrasPending = false;
                    });
                }
                else
                    heroExtrasPending = false;
                Changed();
            }
            else if (HeroTile != null && HeroTile.Id == tile.Id && HeroTile != tile)
                HeroTile = tile;   // same title from another row: keep the art, refresh the card facts
            if (Services.TrailerCards)
            {
                TickCard(nowMs);
                return;
            }
            if (TrailerId == null && !trailerPlayed && Services.TrailerPlayback && Services.AutoplayPreviews && Services.RecentlyInteracted(nowMs) && HeroTile != null && HeroTile.Id == tile.Id && HeroExtras?.TrailerId != null && nowMs - focusChangedMs >= TrailerDelayMs)
            {
                TrailerId = HeroExtras.TrailerId;
                TrailerMuted = !Services.PreviewSound;
                trailerEndSeen = Services.TrailerEndCount;
                trailerStartSeen = Services.TrailerStartCount;
                trailerStartedMs = -1;
                Changed();
            }
        }

        private static bool IsTitle(Tile tile) => tile.Action == TileAction.Details || tile.Action == TileAction.Resume || tile.Action == TileAction.PlayFirst;

        private bool Navigate(KeyPress key)
        {
            var visible = Rows;
            if (visible.Count == 0)
                return key.Key != RemoteKey.Back;
            var rowIndex = FocusedRowIndex;
            var row = visible[rowIndex];
            var column = FocusedColumn(row);
            switch (key.Key)
            {
                case RemoteKey.Up:
                    focusedKey = visible[Math.Max(0, rowIndex - 1)].Key;
                    return true;
                case RemoteKey.Down:
                    focusedKey = visible[Math.Min(visible.Count - 1, rowIndex + 1)].Key;
                    return true;
                case RemoteKey.Left:
                    columns[row.Key] = Math.Max(0, column - 1);
                    focusedKey = row.Key;
                    return true;
                case RemoteKey.Right:
                    columns[row.Key] = Math.Min(row.Items.Count - 1, column + 1);
                    focusedKey = row.Key;
                    return true;
                case RemoteKey.Select:
                    focusedKey = row.Key;
                    if (row.Items.Count > 0)
                        Open(row.Items[column]);
                    return true;
                case RemoteKey.Info:
                case RemoteKey.Blue:
                    // Title page for any title card (center may resume or play instead).
                    if (row.Items.Count > 0 && IsTitle(row.Items[column]))
                        OpenDetails(row.Items[column]);
                    return true;
                case RemoteKey.Menu:
                case RemoteKey.Yellow:
                    // Card actions: title page and rate. (The RU7100 remote may lack Menu/Info keys; its
                    // colour-key pad gives Yellow/Blue as fallbacks. To verify on the TV.)
                    if (row.Items.Count > 0 && IsTitle(row.Items[column]))
                    {
                        var tile = row.Items[column];
                        var hide = HideAction(tile);
                        if (Services.Feedback == null && hide == null)
                            OpenDetails(tile);
                        else
                            RateDialog.ShowCardActions(Shell, Services.Feedback, new MetaSummary { Id = tile.Id, Type = tile.Type, Name = tile.Title, Poster = tile.Poster }, () => OpenDetails(tile), hide);
                    }
                    return true;
                case RemoteKey.Back:
                    // First Back returns to the first tile of the top content row; at the top it is unhandled (host may exit).
                    if (rowIndex > 1 || column > 0 && !row.IsMenu)
                    {
                        focusedKey = visible.Count > 1 ? visible[1].Key : visible[0].Key;
                        columns[focusedKey] = 0;
                        return true;
                    }
                    return false;
            }
            return true;
        }

        private void OpenDetails(Tile tile) =>
            Shell.Push(new DetailsViewModel(tile.Type, tile.Id, new MetaSummary { Id = tile.Id, Type = tile.Type, Name = tile.Title, Poster = tile.Poster }));

        /// One press to continue: fetches the title's metadata and starts playback of the card's episode.
        private bool playPending;

        /// One press to continue: fetches the title's metadata and starts the card's episode. A second press while
        /// the metadata loads is ignored, and a result that arrives after the user moved to another screen is dropped.
        /// At 90 % or more of an episode (parity H2) it plays the next released episode instead.
        private void PlayTile(Tile tile, long resumeMs)
        {
            if (playPending)
                return;
            playPending = true;
            var shell = Shell;
            var entry = activeEntries.FirstOrDefault(e => e.Id == tile.Id);
            Func<CancellationToken, Task<MetaDetail>> fetch = token => Services.Catalog.GetMetaAsync(tile.Type, tile.Id, token);
            if (tile.Type == MediaType.Series && string.IsNullOrEmpty(tile.VideoId) && entry == null && Services.Library != null)
                fetch = async token =>
                {
                    entry = await Services.Library.GetAsync(tile.Id, token).ConfigureAwait(false);
                    return await Services.Catalog.GetMetaAsync(tile.Type, tile.Id, token).ConfigureAwait(false);
                };
            Load(fetch, meta =>
            {
                playPending = false;
                if (shell.Current != this || shell.Dialog != null)
                    return;
                VideoInfo video = null;
                if (tile.Type == MediaType.Series)
                {
                    var exact = meta.Videos.FirstOrDefault(v => v.Id == tile.VideoId);
                    if (exact != null)
                        video = exact;
                    else if (resumeMs > 0 && tile.Progress >= 0.9 && !string.IsNullOrEmpty(tile.VideoId))
                    {
                        // The finished episode is missing from the catalog (e.g. a stream add-on had it first): advance
                        // by season/episode instead of falling back to S1:E1 (which the 90 % rule would turn into S1:E2).
                        var parts = tile.VideoId.Split(':');
                        VideoInfo next = null;
                        if (parts.Length >= 3 && int.TryParse(parts[parts.Length - 2], out var s) && int.TryParse(parts[parts.Length - 1], out var ep))
                            next = Ru7100.Core.Account.LibraryRules.NextReleasedVideoAfter(meta, new VideoInfo { Id = tile.VideoId, Season = s, Episode = ep }, Services.Clock.UtcNow);
                        if (next == null)
                        {
                            OpenDetails(tile);
                            return;
                        }
                        video = next;
                        resumeMs = 0;
                    }
                    else
                    {
                        if (!string.IsNullOrEmpty(tile.VideoId))
                        {
                            OpenDetails(tile);
                            return;
                        }
                        video = EpisodePick.Primary(meta, entry, Services.Library, Services.Clock.UtcNow, out resumeMs);
                    }
                    if (!UiFormat.IsReleased(video, Services.Clock.UtcNow))
                    {
                        OpenDetails(tile);
                        return;
                    }
                }
                if (resumeMs > 0 && tile.Progress >= 0.9)
                {
                    resumeMs = 0;
                    if (video != null)
                    {
                        var list = meta.Videos.Where(v => video.Season <= 0 || v.Season > 0).ToList();
                        var index = list.FindIndex(v => v.Id == video.Id);
                        var next = index >= 0 && index + 1 < list.Count ? list[index + 1] : null;
                        if (next == null || !UiFormat.IsReleased(next, Services.Clock.UtcNow))
                        {
                            OpenDetails(tile);   // caught up: the title page says what's next
                            return;
                        }
                        video = next;
                    }
                }
                shell.StartPlayback(new PlayRequest { Meta = meta, Video = video, ResumeMs = resumeMs });
            }, _ =>
            {
                playPending = false;
                if (shell.Current == this)
                    OpenDetails(tile);
            });
        }

        /// After signing out (Settings or the account dialog): the account's rows go, and Home reloads when it shows.
        internal void ForgetAccountRows()
        {
            rows.Remove("continue");
            rows.Remove("library");
            rows.Remove("new");
            if (Shell?.Current == this)
                OnResumed();
        }

        private void Open(Tile tile)
        {
            switch (tile.Action)
            {
                case TileAction.Search: Shell.Push(new SearchViewModel()); break;
                case TileAction.Browse: Shell.Push(new BrowseViewModel()); break;
                case TileAction.Queue: Shell.Push(new QueueViewModel()); break;
                case TileAction.Addons: Shell.Push(new AddonsViewModel()); break;
                case TileAction.SignIn: Shell.Push(new SignInViewModel()); break;
                case TileAction.Resume: PlayTile(tile, tile.ResumeMs); break;
                case TileAction.Service:
                    if (tile.ServiceCard?.Service != null)
                        Shell.Push(new HomeViewModel(tile.ServiceCard.Service));
                    break;
                case TileAction.SeeAll: Shell.Push(new BrowseViewModel(tile.BrowsePreset)); break;
                case TileAction.ServiceChip:
                    if (tile.Id != ServiceMode)
                    {
                        ServiceMode = tile.Id;
                        foreach (var key in order.Where(k => k.StartsWith("svc:", StringComparison.Ordinal)).ToList())
                            rows.Remove(key);
                        HeroTile = null;
                        LoadServiceRows();
                        Changed();
                    }
                    break;
                case TileAction.Home:
                    // Already here: OK returns to the first row.
                    var shelves = Rows;
                    if (shelves.Count > 1)
                    {
                        focusedKey = shelves[1].Key;
                        columns[focusedKey] = 0;
                    }
                    break;
                case TileAction.Motion:
                    Shell.Push(new SettingsViewModel());
                    break;
                case TileAction.Account:
                    AccountDialog.Show(Shell, ForgetAccountRows);
                    break;
                default:
                    OpenDetails(tile);
                    break;
            }
        }
    }
}
