// When the phone fetches a new Home snapshot from the TV beyond connecting, Play on TV and pull to refresh: progress the
// TV saves (the "31m left" on Continue watching) reaches the phone only in a snapshot.
using System;

namespace Direct.Phone.Client
{
    public static class HomeFreshness
    {
        /// Back on screen after this long, Home asks the TV for a newer snapshot.
        public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(60);

        /// The TV writes the stopped session's progress first; ask a moment later.
        public static readonly TimeSpan AfterSessionDelay = TimeSpan.FromSeconds(2.5);

        public static string SessionKey(TvSession session) =>
            session == null ? null : session.Id + ":" + session.Season + ":" + session.Episode;

        /// A session that ended, or moved on to another title or episode, has left new progress on the TV.
        public static bool SessionMovedOn(string before, string after) => before != null && before != after;

        public static bool IsStale(DateTimeOffset fetchedAt, DateTimeOffset now) => now - fetchedAt > StaleAfter;
    }
}
