using System;
using System.Collections.Concurrent;
using System.Threading;

namespace Ru7100.Core.Ui
{
    /// Picture addresses the image host said do not exist (HTTP 404 or 410): an episode still the catalog lists before it
    /// has one, say. Layouts ask for the next picture instead (still, then the show's art, then the poster), and a card
    /// whose art is missing names its title once. Sizes of the same picture count as one (w500/w780 stills, metahub's
    /// small/medium, a format hint), because painters fetch a size variant of the address the layout chose.
    public static class UiMissingImages
    {
        private static readonly ConcurrentDictionary<string, byte> Missing = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        private static long version;

        /// Bumps each time a new address is reported; the shell repaints when it changes.
        public static long Version => Interlocked.Read(ref version);

        /// Called by image loaders when the host answers "not found". Network errors are not reported: they may pass.
        public static void Report(string url)
        {
            var key = Key(url);
            if (key != null && Missing.TryAdd(key, 0))
                Interlocked.Increment(ref version);
        }

        public static bool IsMissing(string url)
        {
            var key = Key(url);
            return key != null && Missing.ContainsKey(key);
        }

        /// The first address that is set and not known to be missing, or null.
        public static string FirstAvailable(string first, string second, string third = null)
        {
            if (!string.IsNullOrEmpty(first) && !IsMissing(first)) return first;
            if (!string.IsNullOrEmpty(second) && !IsMissing(second)) return second;
            if (!string.IsNullOrEmpty(third) && !IsMissing(third)) return third;
            return null;
        }

        /// For tests.
        public static void Clear()
        {
            Missing.Clear();
            Interlocked.Increment(ref version);
        }

        /// The address without its query, and without the size part of Cinemeta's image layouts
        /// (episodes.metahub.space/tt…/2/9/w780.jpg, images.metahub.space/background/medium/tt…/img).
        internal static string Key(string url)
        {
            if (string.IsNullOrEmpty(url))
                return null;
            var query = url.IndexOf('?');
            var key = query >= 0 ? url.Substring(0, query) : url;
            const string episodes = "://episodes.metahub.space/";
            const string images = "://images.metahub.space/";
            var at = key.IndexOf(episodes, StringComparison.OrdinalIgnoreCase);
            if (at >= 0)
            {
                var slash = key.LastIndexOf('/');
                return slash > at + episodes.Length ? key.Substring(0, slash + 1) : key;
            }
            at = key.IndexOf(images, StringComparison.OrdinalIgnoreCase);
            if (at >= 0)
            {
                // kind/size/id/img → kind/id
                var parts = key.Substring(at + images.Length).Split('/');
                if (parts.Length >= 3)
                    return "metahub:" + parts[0] + "/" + parts[2];
            }
            return key;
        }
    }
}
