// Keeps the TV's discovery rows current without the Mac: a refresh shortly after launch when the feed is stale,
// every few hours while the app runs, and soon after the viewer's taste changes (a finished title, a thumb, an
// abandon). Never while playback is starting or running, and never on the UI thread.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ru7100.Core.Addons;
using Ru7100.Core.Api;

namespace Ru7100.Core.Discovery
{
    public sealed class DiscoveryRefresher : IDisposable
    {
        private static readonly HashSet<string> TasteKinds = new HashSet<string>
        {
            FeedbackKinds.Completed, FeedbackKinds.Abandoned, FeedbackKinds.ThumbsUp, FeedbackKinds.ThumbsDown,
            FeedbackKinds.NotInterested, FeedbackKinds.AddedToLibrary, FeedbackKinds.Removed,
        };

        private readonly DiscoveryEngine engine;
        private readonly IRecommendationsStore store;
        private readonly Func<DateTimeOffset> now;
        private readonly Func<bool> busy;
        private readonly Func<TimeSpan, CancellationToken, Task> delay;
        private readonly Action<string> log;
        private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        private readonly SemaphoreSlim running = new SemaphoreSlim(1, 1);
        private long feedbackThrough = -1;
        private DateTimeOffset? retryAt;
        private Task loop;

        public TimeSpan Interval { get; set; } = TimeSpan.FromHours(6);
        public TimeSpan StartDelay { get; set; } = TimeSpan.FromSeconds(20);
        public TimeSpan CheckEvery { get; set; } = TimeSpan.FromMinutes(5);
        /// A taste change refreshes at most this often.
        public TimeSpan TasteDebounce { get; set; } = TimeSpan.FromMinutes(30);
        public DateTimeOffset? LastRun { get; private set; }
        public DiscoveryReport LastReport { get; private set; }
        /// Raised after each successful refresh (on a pool thread).
        public event Action<DiscoveryReport> Refreshed;

        public DiscoveryRefresher(DiscoveryEngine engine, IRecommendationsStore store, Func<DateTimeOffset> now, Func<bool> busy = null,
            Func<TimeSpan, CancellationToken, Task> delay = null, Action<string> log = null)
        {
            this.engine = engine ?? throw new ArgumentNullException(nameof(engine));
            this.store = store;
            this.now = now ?? (() => DateTimeOffset.UtcNow);
            this.busy = busy ?? (() => false);
            this.delay = delay ?? Task.Delay;
            this.log = log ?? (_ => { });
        }

        public void Start()
        {
            if (loop != null) return;
            loop = Task.Run(() => RunAsync(lifetime.Token));
        }

        /// Runs a refresh now (unless one is running) and returns its report.
        public async Task<DiscoveryReport> RefreshNowAsync(CancellationToken token)
        {
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token))
            {
                await running.WaitAsync(linked.Token).ConfigureAwait(false);
                try
                {
                    var result = await engine.RefreshAsync(linked.Token).ConfigureAwait(false);
                    LastRun = now();
                    LastReport = result.Report;
                    // An empty build keeps the last useful snapshot. Give outages a bounded
                    // retry instead of leaving the stale rows in place for another six hours.
                    retryAt = result.Rows.Count == 0 ? LastRun + TasteDebounce : null;
                    if (result.Rows.Count > 0)
                        Interlocked.Exchange(ref feedbackThrough, result.Report.FeedbackThrough);
                    try { Refreshed?.Invoke(result.Report); } catch (Exception e) { log("discovery: refreshed handler: " + e.Message); }
                    return result.Report;
                }
                finally { running.Release(); }
            }
        }

        private async Task RunAsync(CancellationToken token)
        {
            try
            {
                await delay(StartDelay, token).ConfigureAwait(false);
                try { if (LastRun == null) LastRun = await LastGeneratedAsync(token).ConfigureAwait(false); }
                catch (Exception e) when (!token.IsCancellationRequested) { log("discovery: reading the last feed failed: " + e.Message); }
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        if (!busy() && await DueAsync(token).ConfigureAwait(false))
                        {
                            log("discovery: refresh starting");
                            await RefreshNowAsync(token).ConfigureAwait(false);
                        }
                    }
                    catch (Exception e) when (!token.IsCancellationRequested)
                    {
                        log("discovery: refresh failed: " + e.Message);
                        retryAt = now() + TasteDebounce;
                    }
                    await delay(CheckEvery, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
        }

        internal async Task<bool> DueAsync(CancellationToken token)
        {
            var at = now();
            if (retryAt.HasValue) return at >= retryAt.Value;
            var last = LastRun;
            if (last == null || at - last.Value >= Interval) return true;
            if (store == null || at - last.Value < TasteDebounce) return false;

            // On a cold launch compare the first page to the saved feed time, rather than
            // treating all feedback since launch as already processed. For live runs the
            // sequence is the one the builder actually read, even if a rating arrived mid-run.
            var cursor = Interlocked.Read(ref feedbackThrough);
            var page = await store.ListFeedbackAsync(Math.Max(0, cursor), int.MaxValue, token).ConfigureAwait(false);
            if (page.Events.Any(e => TasteKinds.Contains(e.Kind) && (cursor >= 0 || e.At > last.Value)))
                return true;
            Interlocked.CompareExchange(ref feedbackThrough, page.LastSequence, cursor);
            return false;
        }

        private async Task<DateTimeOffset?> LastGeneratedAsync(CancellationToken token)
        {
            if (store == null) return null;
            var snapshot = await store.GetAsync(token).ConfigureAwait(false);
            if (snapshot?.Source != DiscoveryEngine.SnapshotSource) return null;   // a Mac-pushed or empty feed: rebuild
            return DateTimeOffset.TryParse(snapshot.GeneratedAt, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at : (DateTimeOffset?)null;
        }

        public void Dispose()
        {
            lifetime.Cancel();
            lifetime.Dispose();
        }
    }

    /// The TV app's own data as discovery inputs.
    public static class AppDiscoveryInputs
    {
        public static DiscoveryInputs Create(IRecommendationsStore recommendations, ILibrary library, IKeyValueStore store,
            ISourceResolver sources, IAddonRegistry addons)
        {
            return new DiscoveryInputs
            {
                Feedback = recommendations == null ? null : (Func<CancellationToken, Task<IReadOnlyList<FeedbackEvent>>>)(async token =>
                    (await recommendations.ListFeedbackAsync(0, int.MaxValue, token).ConfigureAwait(false)).Events),
                Library = library == null ? null : (Func<CancellationToken, Task<IReadOnlyList<LibraryFact>>>)(async token =>
                    (await library.GetAllAsync(token).ConfigureAwait(false)).Select(ToFact).ToList()),
                NetflixSeed = store == null ? null : (Func<CancellationToken, Task<IReadOnlyList<NetflixSeedTitle>>>)(token => NetflixSeedStore.LoadAsync(store, token)),
                Playable = sources == null ? null : (Func<TitleFacts, string, CancellationToken, Task<bool?>>)(async (facts, videoId, token) =>
                {
                    var type = facts.Type == TitleTypes.Series ? MediaType.Series : MediaType.Movie;
                    var options = new SourceOptions { Episodic = type == MediaType.Series, IsAnime = LanguageClass.IsAnime(facts) };
                    // The resolver tells an outage (null: show the title, cache nothing) from "nothing to play".
                    if (sources is SourceResolver resolver) return await resolver.CheckPlayableAsync(type, videoId, options, token).ConfigureAwait(false);
                    if (addons != null)
                    {
                        var canAnswer = addons is AddonRegistry registry
                            ? await registry.HasResourceAsync("stream", token).ConfigureAwait(false)   // the built-in default counts
                            : (await addons.GetInstalledAsync(token).ConfigureAwait(false)).Any(a => a.SupportsResource("stream"));
                        if (!canAnswer) return null;   // nothing can answer: show the title
                    }
                    var ranked = await sources.GetRankedAsync(type, videoId, options, token).ConfigureAwait(false);
                    return ranked.Count > 0;
                }),
            };
        }

        public static LibraryFact ToFact(LibraryEntry e) => new LibraryFact
        {
            Id = e.Id,
            Type = e.Type == MediaType.Series ? TitleTypes.Series : TitleTypes.Movie,
            Name = e.Name,
            Removed = e.Removed,
            Temp = e.Temp,
            LastWatched = e.State?.LastWatched,
            Modified = e.Modified,
            Created = e.Created,
            TimesWatched = e.State?.TimesWatched ?? 0,
            TimeOffsetMs = e.State?.TimeOffsetMs ?? 0,
            FlaggedWatched = (e.State?.FlaggedWatched ?? 0) > 0,
            OverallTimeWatchedMs = e.State?.OverallTimeWatchedMs ?? 0,
            VideoId = e.State?.VideoId,
            NoNotifications = e.State?.NoNotif ?? false,
        };
    }
}
