using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ru7100.Core;
using Ru7100.Core.Ui;
using Xunit;

namespace Ru7100.Tests.Ui
{
    public sealed class LocalPolishTests
    {
        [Fact]
        public void YourShowsRowDoesNotRepeatBadgeAsCaption()
        {
            var feed = new StubRowsFeed(new[]
            {
                new RecommendationRowView
                {
                    Id = "your-shows",
                    Title = "Your shows: new and coming up",
                    Items = new[]
                    {
                        new RecommendationItem
                        {
                            Meta = new MetaSummary { Id = "tt0001105", Type = MediaType.Series, Name = "Invincible" },
                            Reason = "Season 3 · Jan 14"
                        }
                    }
                }
            });
            var services = new UiServices
            {
                Recommendations = feed,
                CatalogRows = new StaticCatalogRows(Array.Empty<CatalogRowSpec>()),
                Dispatcher = new ImmediateDispatcher(),
            };
            var shell = new TvShell(services);
            var home = new HomeViewModel();
            shell.Start(home);

            var row = home.Rows.Single(r => r.Key == "foryou");
            var tile = row.Items.Single();
            Assert.Equal("Season 3 · Jan 14", tile.Badge);
            Assert.Null(tile.Subtitle);
        }

        [Fact]
        public void LoweringDefersCardArtCornersPastRoundedScrimAndServiceTints()
        {
            var dir = Path.Combine(Path.GetTempPath(), "ru7100-assets-" + Guid.NewGuid().ToString("N"));
            try
            {
                var assets = new UiAssets(dir);
                var frame = new UiFrame();
                var art = frame.Image("row:services:0:art", 96, 700, 464, 261, "https://example.test/art.jpg");
                art.R(UiTheme.RadiusCard);
                art.CornerMask = UiTheme.Focus;
                frame.VerticalGradient("row:services:0:tint", 96, 700, 464, 261, "#E50914", 40, 190).R(UiTheme.RadiusCard);
                frame.HorizontalGradient("row:services:0:ink", 96, 700, 348, 261, "#0B0E14", 220, 0).R(UiTheme.RadiusCard);
                frame.Text("row:services:0:name", 124, 860, 408, 50, "Netflix", 40, UiTheme.Text, true);

                var lowered = UiFrameLowering.Lower(frame, assets);
                var keys = lowered.Nodes.Select(n => n.Key).ToList();

                var tintIdx = keys.IndexOf("row:services:0:tint");
                var inkIdx = keys.IndexOf("row:services:0:ink");
                var corner0Idx = keys.IndexOf("row:services:0:art:corner0");
                var nameIdx = keys.IndexOf("row:services:0:name");

                Assert.True(tintIdx > 0 && inkIdx > tintIdx);
                Assert.True(corner0Idx > inkIdx, "Corner masks must stack above the rounded service gradients.");
                Assert.True(nameIdx > corner0Idx, "Card text must remain above the corner masks.");
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch (Exception) { }
            }
        }

        [Fact]
        public void LoweringDoesNotDeferCornersPastUnroundedPoppedCardScrim()
        {
            var dir = Path.Combine(Path.GetTempPath(), "ru7100-assets-" + Guid.NewGuid().ToString("N"));
            try
            {
                var assets = new UiAssets(dir);
                var frame = new UiFrame();
                var art = frame.Image("row:continue:0:art", 100, 400, 742, 417, "https://example.test/art.jpg");
                art.R(UiTheme.RadiusCard);
                art.CornerMask = UiTheme.Background;
                // Popped card scrim intentionally has no Radius (straight bottom meeting panel).
                frame.VerticalGradient("row:continue:0:scrim", 100, 608, 742, 209, "#000000", 0, 200);

                var lowered = UiFrameLowering.Lower(frame, assets);
                var keys = lowered.Nodes.Select(n => n.Key).ToList();

                Assert.True(keys.IndexOf("row:continue:0:art:corner0") < keys.IndexOf("row:continue:0:scrim"));
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch (Exception) { }
            }
        }

        [Fact]
        public void CachedFreshShowsHydrateContinueWatchingOnColdStartAndFilterStaleEntries()
        {
            var now = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
            var store = new InMemoryStore();
            var freshMap = new Dictionary<string, HomeViewModel.FreshEpisodes>
            {
                ["tt0001"] = new HomeViewModel.FreshEpisodes
                {
                    First = new VideoInfo { Id = "tt0001:3:1", Season = 3, Episode = 1, Released = now.AddDays(-1) },
                    Latest = new VideoInfo { Id = "tt0001:3:1", Season = 3, Episode = 1, Released = now.AddDays(-1) },
                    Count = 1,
                },
                ["tt0002"] = new HomeViewModel.FreshEpisodes
                {
                    // Stale: viewer already watched past this release date.
                    First = new VideoInfo { Id = "tt0002:1:5", Season = 1, Episode = 5, Released = now.AddDays(-10) },
                    Latest = new VideoInfo { Id = "tt0002:1:5", Season = 1, Episode = 5, Released = now.AddDays(-10) },
                    Count = 1,
                },
            };
            store.WriteAsync("ui/fresh-shows", Newtonsoft.Json.JsonConvert.SerializeObject(freshMap), CancellationToken.None).GetAwaiter().GetResult();

            var entries = new[]
            {
                new LibraryEntry
                {
                    Id = "tt0001", Type = MediaType.Series, Name = "Invincible", Modified = now.AddDays(-3), Created = now.AddDays(-60),
                    State = new LibraryState { VideoId = "tt0001:2:8", TimeOffsetMs = 120_000, DurationMs = 3_000_000, LastWatched = now.AddDays(-3) }
                },
                new LibraryEntry
                {
                    Id = "tt0002", Type = MediaType.Series, Name = "Caught Up", Modified = now.AddDays(-2), Created = now.AddDays(-60),
                    State = new LibraryState { VideoId = "tt0002:1:5", TimeOffsetMs = 60_000, DurationMs = 2_400_000, LastWatched = now.AddDays(-2) }
                },
            };

            // Live catalog check is intentionally never completed (TaskCompletionSource) to prove cached badges show immediately.
            var neverCatalog = new HangingCatalog();
            var services = new UiServices
            {
                Library = new StubLibrary(entries),
                Catalog = neverCatalog,
                CatalogRows = new StaticCatalogRows(Array.Empty<CatalogRowSpec>()),
                Store = store,
                Dispatcher = new ImmediateDispatcher(),
                Clock = new FixedClock(now),
            };
            var shell = new TvShell(services);
            var home = new HomeViewModel();
            shell.Start(home);

            var row = home.Rows.Single(r => r.Key == "continue");
            var invincible = row.Items.Single(t => t.Id == "tt0001");
            var caughtUp = row.Items.Single(t => t.Id == "tt0002");

            Assert.Equal("New Season", invincible.Badge);
            Assert.Null(caughtUp.Badge);
            Assert.True(home.InitialDataReady, "Hydrated cache should let intro hand off without blocking on slow live Cinemeta checks.");
        }

        private sealed class StubRowsFeed : IRecommendationRowsFeed
        {
            private readonly IReadOnlyList<RecommendationRowView> rows;
            public StubRowsFeed(IReadOnlyList<RecommendationRowView> rows) => this.rows = rows;
            public Task<IReadOnlyList<RecommendationItem>> GetAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<RecommendationItem>>(rows.SelectMany(r => r.Items).ToList());
            public Task<IReadOnlyList<RecommendationRowView>> GetRowsAsync(CancellationToken token) => Task.FromResult(rows);
        }

        private sealed class StubLibrary : ILibrary
        {
            private readonly IReadOnlyList<LibraryEntry> items;
            public StubLibrary(IReadOnlyList<LibraryEntry> items) => this.items = items;
            public Task<IReadOnlyList<LibraryEntry>> GetAllAsync(CancellationToken token) => Task.FromResult(items);
            public Task<LibraryEntry> GetAsync(string id, CancellationToken token) => Task.FromResult(items.FirstOrDefault(e => e.Id == id));
            public Task AddAsync(MetaDetail meta, CancellationToken token) => Task.CompletedTask;
            public Task RemoveAsync(string id, CancellationToken token) => Task.CompletedTask;
            public Task SetNotificationsAsync(string id, bool enabled, CancellationToken token) => Task.CompletedTask;
            public Task MarkWatchedAsync(MetaDetail meta, string videoId, bool watched, CancellationToken token) => Task.CompletedTask;
            public Task MarkSeasonWatchedAsync(string id, int season, bool watched, CancellationToken token) => Task.CompletedTask;
            public bool IsWatched(LibraryEntry entry, MetaDetail meta, string videoId) => false;
            public VideoInfo NextVideo(LibraryEntry entry, MetaDetail meta) => null;
            public Task FlushAsync(CancellationToken token) => Task.CompletedTask;
        }

        private sealed class HangingCatalog : ICatalog
        {
            public Task<IReadOnlyList<MetaSummary>> SearchAsync(string query, MediaType? type, int limit, CancellationToken token) => Task.FromResult<IReadOnlyList<MetaSummary>>(Array.Empty<MetaSummary>());
            public Task<IReadOnlyList<MetaSummary>> GetCatalogAsync(string addonId, string catalogId, MediaType type, int skip, CancellationToken token) => Task.FromResult<IReadOnlyList<MetaSummary>>(Array.Empty<MetaSummary>());
            public Task<MetaDetail> GetMetaAsync(MediaType type, string id, CancellationToken token) => new TaskCompletionSource<MetaDetail>().Task;
        }

        private sealed class InMemoryStore : IKeyValueStore
        {
            private readonly Dictionary<string, string> data = new Dictionary<string, string>(StringComparer.Ordinal);
            public Task<string> ReadAsync(string key, CancellationToken token) => Task.FromResult(data.TryGetValue(key, out var v) ? v : null);
            public Task WriteAsync(string key, string value, CancellationToken token) { data[key] = value; return Task.CompletedTask; }
        }

        private sealed class FixedClock : IUiClock
        {
            public FixedClock(DateTimeOffset now) => UtcNow = now;
            public DateTimeOffset UtcNow { get; }
        }
    }
}
