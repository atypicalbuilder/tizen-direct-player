using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Ru7100.Core.Account
{
    /// The announced new episodes (stremio-alerts: {announced: {videoId: ISO}}). Both the library and the agent API
    /// mark episodes announced; each change re-reads the stored list under one lock per store and merges into it, so
    /// two acknowledgements running together never drop each other's episodes.
    public static class StremioAlerts
    {
        static readonly ConditionalWeakTable<IKeyValueStore, SemaphoreSlim> Gates = new ConditionalWeakTable<IKeyValueStore, SemaphoreSlim>();

        /// The stored alerts with an "announced" object (empty when nothing is stored or the file is unreadable).
        public static async Task<JObject> ReadAsync(IKeyValueStore store, CancellationToken token)
        {
            JObject alerts = null;
            try { alerts = await StoreJson.ReadAsync(store, AccountKeys.StremioAlerts, token).ConfigureAwait(false) as JObject; }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { }
            alerts = alerts ?? new JObject();
            if (!(alerts["announced"] is JObject)) alerts["announced"] = new JObject();
            return alerts;
        }

        /// Adds (or refreshes) the given video ids with their announcement times.
        public static async Task AnnounceAsync(IKeyValueStore store, IEnumerable<KeyValuePair<string, string>> announced, CancellationToken token)
        {
            var gate = Gates.GetValue(store, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var alerts = await ReadAsync(store, token).ConfigureAwait(false);
                var list = (JObject)alerts["announced"];
                foreach (var pair in announced)
                    if (pair.Key != null) list[pair.Key] = pair.Value;
                await StoreJson.WriteAsync(store, AccountKeys.StremioAlerts, alerts, token).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }
    }
}
