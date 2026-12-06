using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ru7100.Core;
using Ru7100.Core.Api;
using Ru7100.Fakes;
using Xunit;

namespace Ru7100.Tests.Api
{
    public class LibraryCommandsTests
    {
        /// Answers every series with an empty episode list after a short wait, counting overlapping calls.
        sealed class SlowCatalog : ICatalog
        {
            int running;
            public int MaxRunning;

            public async Task<MetaDetail> GetMetaAsync(MediaType type, string id, CancellationToken token)
            {
                var now = Interlocked.Increment(ref running);
                lock (this) MaxRunning = Math.Max(MaxRunning, now);
                try { await Task.Delay(40, token); }
                finally { Interlocked.Decrement(ref running); }
                return Series(id);
            }

            public Task<IReadOnlyList<MetaSummary>> SearchAsync(string query, MediaType? type, int limit, CancellationToken token) =>
                Task.FromResult<IReadOnlyList<MetaSummary>>(Array.Empty<MetaSummary>());

            public Task<IReadOnlyList<MetaSummary>> GetCatalogAsync(string addonId, string catalogId, MediaType type, int skip, CancellationToken token) =>
                Task.FromResult<IReadOnlyList<MetaSummary>>(Array.Empty<MetaSummary>());
        }

        static MetaDetail Series(string id) => new MetaDetail
        {
            Summary = new MetaSummary { Id = id, Type = MediaType.Series, Name = "Show " + id },
            Videos = Array.Empty<VideoInfo>(),
        };

        [Fact]
        public async Task LibraryListLooksUpSeriesSeveralAtATimeInLibraryOrder()
        {
            var library = new FakeLibrary();
            var ids = Enumerable.Range(1, 12).Select(i => "tt00000" + i.ToString("00")).ToList();
            foreach (var id in ids) library.Put(Series(id));
            var catalog = new SlowCatalog();
            var commands = new LibraryCommands(catalog, library, null, new InMemoryStore());

            var views = await commands.ListAsync(null, "all", CancellationToken.None);

            Assert.Equal((await library.GetAllAsync(CancellationToken.None)).Select(e => e.Id), views.Select(v => v.Id));
            Assert.All(views, v => Assert.Equal("caught_up", v.State));
            Assert.InRange(catalog.MaxRunning, 2, 4);
        }
    }
}
