// The playability budget (DiscoveryEngine.MaxPlayabilityChecks) caps checks per run. A title the budget did not
// reach is left out, as in the Mac reference (mac/feed config "includeUnchecked": False; docs/recommendations.md,
// Playability): the feed shows only titles with a stream the TV accepts. Verdicts are cached, so each later run
// checks titles it has not seen yet and the feed fills in over a few runs.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ru7100.Core.Api;
using Ru7100.Core.Discovery;
using Ru7100.Tests.Ui;
using Xunit;

namespace Ru7100.Tests.Discovery
{
    public class DiscoveryPlayabilityCapTests
    {
        private static readonly DateTimeOffset Now = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);

        private sealed class Catalog : IDiscoveryCatalog
        {
            public readonly Dictionary<string, List<TitleFacts>> Lists = new Dictionary<string, List<TitleFacts>>();
            public readonly Dictionary<string, TitleFacts> Meta = new Dictionary<string, TitleFacts>();
            public Task<IReadOnlyList<TitleFacts>> GetCatalogAsync(string type, string catalogId, string genre, int skip, CancellationToken token)
            {
                var key = type + "/" + catalogId + (genre != null ? "/" + genre : "");
                IReadOnlyList<TitleFacts> list = skip == 0 && Lists.TryGetValue(key, out var l) ? l : new List<TitleFacts>();
                return Task.FromResult(list);
            }
            public Task<TitleFacts> GetFactsAsync(string type, string id, CancellationToken token) =>
                Task.FromResult(Meta.TryGetValue(id, out var f) && f.Type == type ? f : null);
        }

        private static TitleFacts Facts(string id, string type, int year, double rating, string[] genres, string[] cast = null) => new TitleFacts
        {
            Id = id, Name = "Title " + id, Type = type, Year = year, Rating = rating, Genres = genres,
            Directors = Array.Empty<string>(), Cast = cast ?? Array.Empty<string>(), Countries = new[] { "United States" },
            TraktWatchers = 5000, TmdbPopularity = 20, Released = new DateTime(year, 3, 1),
        };

        private sealed class Rig
        {
            public DiscoveryEngine Engine;
            public readonly HashSet<string> Checked = new HashSet<string>(StringComparer.Ordinal);
            public int Calls;
        }

        private static Rig Build(MemoryStore store, int budget, Func<string, bool> playable)
        {
            var catalog = new Catalog();
            catalog.Meta["tt0000701"] = Facts("tt0000701", "series", 2023, 8.4, new[] { "Crime", "Drama" }, new[] { "Star One" });
            catalog.Meta["tt0000702"] = Facts("tt0000702", "movie", 2022, 7.9, new[] { "Sci-Fi", "Thriller" });
            catalog.Lists["series/top"] = Enumerable.Range(0, 40)
                .Select(i => Facts("tt00008" + i.ToString("00"), "series", 2025, 7.0 + (i % 20) * 0.1, new[] { "Crime", "Drama" })).ToList();
            catalog.Lists["movie/top"] = Enumerable.Range(0, 40)
                .Select(i => Facts("tt00009" + i.ToString("00"), "movie", 2024, 7.0 + (i % 20) * 0.1, new[] { "Sci-Fi", "Thriller" })).ToList();
            var events = new[]
            {
                new FeedbackEvent { Sequence = 1, ImdbId = "tt0000701", Kind = FeedbackKinds.Completed, VideoId = "tt0000701:1:1", At = Now.AddDays(-20) },
                new FeedbackEvent { Sequence = 2, ImdbId = "tt0000701", Kind = FeedbackKinds.ThumbsUp, At = Now.AddDays(-18) },
                new FeedbackEvent { Sequence = 3, ImdbId = "tt0000702", Kind = FeedbackKinds.Completed, At = Now.AddDays(-30) },
                new FeedbackEvent { Sequence = 4, ImdbId = "tt0000702", Kind = FeedbackKinds.ThumbsUp, At = Now.AddDays(-30) },
            };
            var rig = new Rig();
            var inputs = new DiscoveryInputs
            {
                Feedback = _ => Task.FromResult<IReadOnlyList<FeedbackEvent>>(events),
                Playable = (f, video, token) =>
                {
                    lock (rig) { rig.Calls++; rig.Checked.Add(f.Id); }
                    return Task.FromResult<bool?>(playable(f.Id));
                },
            };
            rig.Engine = new DiscoveryEngine(catalog, store, new KeyValueRecommendationsStore(store, () => Now), inputs, () => Now)
            {
                MaxPlayabilityChecks = budget,
            };
            return rig;
        }

        private static List<string> Shown(IReadOnlyList<RecommendationRow> rows) => rows.SelectMany(r => r.Items).Select(i => i.Id).ToList();

        [Fact]
        public async Task ABudgetBelowTheRowsShowsOnlyCheckedTitlesAndLaterRunsFillTheFeed()
        {
            // Reference: the full feed when the budget covers every title.
            var full = Shown((await Build(new MemoryStore(), 1000, _ => true).Engine.RefreshAsync(CancellationToken.None)).Rows);
            Assert.True(full.Count > 20, "rig must offer more titles than the budget: " + full.Count);

            var store = new MemoryStore();
            const int budget = 8;
            var first = Build(store, budget, _ => true);
            var shown = Shown((await first.Engine.RefreshAsync(CancellationToken.None)).Rows);
            Assert.True(first.Calls <= budget);
            Assert.NotEmpty(shown);
            Assert.True(shown.Count < full.Count);                               // titles the budget did not reach are left out
            Assert.All(shown, id => Assert.Contains(id, first.Checked));         // nothing unchecked is shown

            // Verdicts are cached, so each run checks titles it has not seen and the feed grows back to the full set.
            var previous = shown.Count;
            for (var run = 0; run < 20 && previous < full.Count; run++)
            {
                var next = Build(store, budget, _ => true);
                var count = Shown((await next.Engine.RefreshAsync(CancellationToken.None)).Rows).Count;
                Assert.True(next.Calls <= budget);
                Assert.True(count >= previous, "run " + (run + 2) + " shrank the feed: " + previous + " -> " + count);
                previous = count;
            }
            Assert.Equal(full.Count, previous);
        }

        [Fact]
        public async Task ConfirmedUnplayableTitlesStayOutWhenTheBudgetRunsOut()
        {
            var store = new MemoryStore();
            Func<string, bool> playable = id => !id.EndsWith("0", StringComparison.Ordinal);
            for (var run = 0; run < 15; run++)
            {
                var rig = Build(store, 8, playable);
                var shown = Shown((await rig.Engine.RefreshAsync(CancellationToken.None)).Rows);
                Assert.DoesNotContain(shown, id => !playable(id));
            }
        }
    }
}
