// Two more keyless discovery sources, both bounded so a refresh stays quick and never competes with playback:
// popular and newly arrived titles on a few streaming services a day (the JustWatch-backed catalogue the Services row
// already uses), and the browsable movie/series catalogs of the viewer's installed Stremio add-ons. Every title gets
// Cinemeta facts (cached two weeks) like any other candidate, so ranking stays uniform.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Ru7100.Core.Addons;

namespace Ru7100.Core.Discovery
{
    /// Popular and new titles on a rotating subset of streaming services (AGENTS.md, 2026-11-20: titles still play
    /// from our own sources; the service is only where we look for them).
    public sealed class StreamingServicesSource : IDiscoverySource
    {
        public const string KeyPrefix = "service:";
        public const string AnimeServiceId = "cru";
        private readonly IServiceCatalog catalog;
        private readonly IReadOnlyList<StreamingService> services;

        public StreamingServicesSource(IServiceCatalog catalog, IReadOnlyList<StreamingService> services = null)
        {
            this.catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
            this.services = services ?? StreamingServices.All;
        }

        public string Name => "services";
        public int ServicesPerRun { get; set; } = 3;
        public int PopularPerService { get; set; } = 20;
        public int NewPerService { get; set; } = 12;
        /// GetNewAsync makes one request per day it walks back, so this stays small.
        public int NewDays { get; set; } = 5;
        /// Titles looked up per run across all services (each needs Cinemeta facts the first time).
        public int MaxTitles { get; set; } = 60;

        /// The services asked today: a different slice each day, so all of them come round every few days.
        public static IReadOnlyList<StreamingService> ForDay(IReadOnlyList<StreamingService> all, DateTimeOffset now, int count)
        {
            if (all == null || all.Count == 0 || count <= 0) return Array.Empty<StreamingService>();
            count = Math.Min(count, all.Count);
            var start = (int)((long)now.UtcDateTime.DayOfYear * count % all.Count);
            var result = new List<StreamingService>(count);
            for (var i = 0; i < count; i++) result.Add(all[(start + i) % all.Count]);
            return result;
        }

        public sealed class CachedEntry
        {
            public string Id { get; set; }
            public string Type { get; set; }
            public string ServiceId { get; set; }
            public string ServiceName { get; set; }
            public string Kind { get; set; }
            public bool TrustedNew { get; set; }
            public int Rank { get; set; }
        }

        public sealed class DailyMemo
        {
            public string Key { get; set; }
            public List<CachedEntry> Entries { get; set; } = new List<CachedEntry>();
        }

        public async Task CollectAsync(DiscoveryContext ctx, CancellationToken token)
        {
            var anime = ctx.AnimeShare() >= ctx.Settings.AnimeRowMinShare;
            var candidates = services.Where(s => s != null && (anime || s.Id != AnimeServiceId)).ToList();
            var slice = ForDay(candidates, ctx.Now, ServicesPerRun);
            var memoKey = DailyJitter.Day(ctx.Now) + "|" + string.Join(",", slice.Select(s => s.Id));
            List<CachedEntry> entries = null;
            if (ctx.Store != null)
            {
                var saved = await StoreJson.ReadAsync<DailyMemo>(ctx.Store, DiscoveryKeys.ServiceSlice, token).ConfigureAwait(false);
                if (saved != null && string.Equals(saved.Key, memoKey, StringComparison.Ordinal) && saved.Entries != null)
                    entries = saved.Entries;
            }
            if (entries == null)
            {
                entries = new List<CachedEntry>();
                var hadError = false;
                foreach (var service in slice)
                {
                    IReadOnlyList<ServiceTitle> fresh = Array.Empty<ServiceTitle>();
                    IReadOnlyList<ServiceTitle> popular = Array.Empty<ServiceTitle>();
                    try
                    {
                        await ctx.WaitIfBusyAsync(token).ConfigureAwait(false);
                        fresh = await catalog.GetNewAsync(service, ctx.Now.UtcDateTime.Date, NewDays, NewPerService, token).ConfigureAwait(false)
                            ?? (IReadOnlyList<ServiceTitle>)Array.Empty<ServiceTitle>();
                    }
                    catch (Exception e) when (!token.IsCancellationRequested) { hadError = true; ctx.Errors.Add(Name + "/" + service.Id + "/new: " + e.Message); }
                    try
                    {
                        await ctx.WaitIfBusyAsync(token).ConfigureAwait(false);
                        var page = await catalog.GetTitlesAsync(service, null, null, 0, PopularPerService, token).ConfigureAwait(false);
                        popular = page?.Titles ?? (IReadOnlyList<ServiceTitle>)Array.Empty<ServiceTitle>();
                    }
                    catch (Exception e) when (!token.IsCancellationRequested) { hadError = true; ctx.Errors.Add(Name + "/" + service.Id + "/popular: " + e.Message); }

                    foreach (var (list, kind, trustedNew) in new[] { (fresh, "new", true), (popular, "popular", false) })
                    {
                        var rank = 0;
                        foreach (var title in list.Take(kind == "new" ? NewPerService : PopularPerService))
                        {
                            var id = title?.Meta?.Id;
                            if (!CinemetaFacts.IsImdbId(id)) continue;
                            entries.Add(new CachedEntry
                            {
                                Id = id, Type = TypeOf(title), ServiceId = service.Id, ServiceName = service.Name,
                                Kind = kind, TrustedNew = trustedNew, Rank = rank++,
                            });
                        }
                    }
                }
                if (ctx.Store != null && !hadError && entries.Count > 0)
                    await StoreJson.WriteAsync(ctx.Store, DiscoveryKeys.ServiceSlice, new DailyMemo { Key = memoKey, Entries = entries }, token).ConfigureAwait(false);
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var looked = 0;
            foreach (var entry in entries)
            {
                if (entry == null || !CinemetaFacts.IsImdbId(entry.Id)) continue;
                var key = KeyPrefix + entry.ServiceId + ":" + entry.Kind;
                if (!seen.Add(entry.Id))
                {
                    var known = await ctx.FactsAsync(entry.Type, entry.Id, token).ConfigureAwait(false);
                    if (known != null) ctx.Add(known, key, entry.Rank, entry.ServiceName, entry.TrustedNew);
                    continue;
                }
                if (looked >= MaxTitles) return;
                looked++;
                var facts = await ctx.FactsAsync(entry.Type, entry.Id, token).ConfigureAwait(false);
                if (facts != null) ctx.Add(facts, key, entry.Rank, entry.ServiceName, entry.TrustedNew);
            }
        }

        private static string TypeOf(ServiceTitle title) => title.Meta.Type == MediaType.Series ? TitleTypes.Series : TitleTypes.Movie;
    }

    /// Browsable movie and series catalogs of the viewer's installed Stremio add-ons (local installs and the Stremio
    /// account's collection). Cinemeta is gathered by the engine itself, Kitsu by the anime source, and the Streaming
    /// Catalogs add-on stands in for JustWatch, so those are skipped. Catalogs that need an input (search, a genre) are
    /// skipped too. At most MaxCatalogs a run, a different slice each day when there are more.
    public sealed class InstalledCatalogsSource : IDiscoverySource
    {
        public const string KeyPrefix = "installed:";
        private readonly AddonHttp http;
        private readonly Func<CancellationToken, Task<IReadOnlyList<AddonDescriptor>>> installed;
        private readonly Func<AddonDescriptor, CancellationToken, Task<IReadOnlyList<CatalogDescriptor>>> catalogsOf;

        /// catalogsOf: fetches an add-on's catalogs when its descriptor does not carry them (AddonRegistry.GetCatalogsAsync).
        public InstalledCatalogsSource(AddonHttp http, Func<CancellationToken, Task<IReadOnlyList<AddonDescriptor>>> installed,
            Func<AddonDescriptor, CancellationToken, Task<IReadOnlyList<CatalogDescriptor>>> catalogsOf = null)
        {
            this.http = http ?? throw new ArgumentNullException(nameof(http));
            this.installed = installed ?? throw new ArgumentNullException(nameof(installed));
            this.catalogsOf = catalogsOf;
        }

        public string Name => "installed";
        public int MaxCatalogs { get; set; } = 6;
        public int MaxPerCatalog { get; set; } = 30;
        /// Overall cap on distinct titles looked up across all installed catalogs in one run.
        public int MaxTitles { get; set; } = 60;

        public static bool Skipped(AddonDescriptor addon)
        {
            if (addon == null || string.IsNullOrEmpty(addon.TransportUrl)) return true;
            if (string.Equals(addon.Id, AddonRegistry.CinemetaId, StringComparison.OrdinalIgnoreCase)) return true;
            var url = addon.TransportUrl;
            return url.StartsWith(AddonCatalogSource.KitsuBase, StringComparison.OrdinalIgnoreCase)
                || url.StartsWith(StreamingCatalogsAddon.BaseUrl, StringComparison.OrdinalIgnoreCase);
        }

        /// Browsable movie/series catalogs, in a stable order.
        public async Task<List<(AddonDescriptor Addon, CatalogDescriptor Catalog)>> CatalogsAsync(CancellationToken token)
        {
            var result = new List<(AddonDescriptor, CatalogDescriptor)>();
            var addons = await installed(token).ConfigureAwait(false) ?? (IReadOnlyList<AddonDescriptor>)Array.Empty<AddonDescriptor>();
            foreach (var addon in addons.Where(a => !Skipped(a)).OrderBy(a => a.Id ?? "", StringComparer.Ordinal))
            {
                if (addon.Resources != null && addon.Resources.Count > 0 && !addon.Resources.Any(r => string.Equals(r, "catalog", StringComparison.OrdinalIgnoreCase)))
                    continue;
                IReadOnlyList<CatalogDescriptor> catalogs = addon.KnownCatalogs();
                if (catalogs == null && catalogsOf != null)
                {
                    try { catalogs = await catalogsOf(addon, token).ConfigureAwait(false); }
                    catch (Exception) when (!token.IsCancellationRequested) { catalogs = null; }
                }
                foreach (var catalog in catalogs ?? Array.Empty<CatalogDescriptor>())
                    if (catalog != null && catalog.IsBrowsable && !string.IsNullOrEmpty(catalog.Id))
                        result.Add((addon, catalog));
            }
            return result;
        }

        public async Task CollectAsync(DiscoveryContext ctx, CancellationToken token)
        {
            List<(AddonDescriptor Addon, CatalogDescriptor Catalog)> all;
            try { all = await CatalogsAsync(token).ConfigureAwait(false); }
            catch (Exception e) when (!token.IsCancellationRequested) { ctx.Errors.Add(Name + ": " + e.Message); return; }
            if (all.Count == 0) return;
            var take = Math.Min(Math.Max(0, MaxCatalogs), all.Count);
            var start = all.Count > take ? (int)((long)ctx.Now.UtcDateTime.DayOfYear * take % all.Count) : 0;
            var looked = 0;
            var allSeen = new HashSet<string>(StringComparer.Ordinal);
            for (var n = 0; n < take; n++)
            {
                if (looked >= MaxTitles) break;
                var (addon, catalog) = all[(start + n) % all.Count];
                JObject json;
                await ctx.WaitIfBusyAsync(token).ConfigureAwait(false);
                try { json = await http.GetJsonAsync(AddonUrls.Resource(addon.TransportUrl, "catalog", catalog.Type, catalog.Id), token).ConfigureAwait(false); }
                catch (Exception e) when (!token.IsCancellationRequested) { ctx.Errors.Add(Name + "/" + addon.Id + "/" + catalog.Id + ": " + e.Message); continue; }
                var type = catalog.MediaType == MediaType.Series ? TitleTypes.Series : TitleTypes.Movie;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var rank = 0;
                foreach (var meta in (json?["metas"] as JArray ?? new JArray()).OfType<JObject>())
                {
                    if (seen.Count >= MaxPerCatalog) break;
                    var imdb = CinemetaFacts.IsImdbId((string)meta["id"]) ? (string)meta["id"] : (string)meta["imdb_id"];
                    if (!CinemetaFacts.IsImdbId(imdb) || !seen.Add(imdb)) continue;
                    if (allSeen.Add(imdb))
                    {
                        if (looked >= MaxTitles) break;
                        looked++;
                    }
                    var facts = await ctx.FactsAsync(type, imdb, token).ConfigureAwait(false);
                    if (facts == null) continue;
                    ctx.Add(facts, KeyPrefix + addon.Id + ":" + catalog.Id, rank++, catalog.Name);
                }
            }
        }
    }
}
