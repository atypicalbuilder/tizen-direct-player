using System;
using System.Collections.Generic;
using System.Linq;

namespace Ru7100.Core.Ui
{
    /// Which title gets the big card at the top of the phone's Home (docs/phone-companion.md, Screens; docs/phone-api.md,
    /// 4.2). Pure: the TV runs it for sync.snapshot, and the phone can run the same code from its last snapshot and the
    /// library when the TV is off. The first rule that matches wins, and the title playing right now never wins (it is
    /// in the TV bar): a rule whose best title is playing falls to its next title before the next rule.
    ///   1. new-episode: a new episode of a show the viewer follows (active within HomeViewModel.FollowingWindow before
    ///      it came out, as in Continue watching), newest first;
    ///   2. continue: the first title of Continue watching (HomeViewModel.ContinueOrder);
    ///   3. out-today: an episode of the viewer's shows due today, soonest first;
    ///   4. for-you: the top recommendation.
    public static class HomeHero
    {
        public const string NewEpisode = "new-episode";
        public const string Continue = "continue";
        public const string OutToday = "out-today";
        public const string ForYou = "for-you";

        /// library: the viewer's library entries (removed and temporary ones already left out, as on Home).
        /// shows: the new-episodes check (HomeViewModel.CheckShowsAsync). recommendations: the feed in its order.
        /// playingId: the meta id playing on the TV now, or null. now: the current time in the TV's time zone; "today"
        /// is its calendar date in that offset. Null when nothing matches.
        public static HomeHeroPick Pick(IEnumerable<LibraryEntry> library, IEnumerable<HomeViewModel.ShowCheck> shows,
            IEnumerable<RecommendationItem> recommendations, string playingId, DateTimeOffset now)
        {
            var entries = (library ?? Enumerable.Empty<LibraryEntry>()).Where(e => e?.Id != null).ToList();
            var checks = (shows ?? Enumerable.Empty<HomeViewModel.ShowCheck>()).Where(c => c?.Entry?.Id != null).ToList();
            bool Free(string id) => !string.Equals(id, playingId, StringComparison.Ordinal);

            var followed = checks
                .Where(c => c.Fresh?.Latest?.Released != null && Free(c.Entry.Id) && HomeViewModel.Following(c.Entry, c.Fresh))
                .OrderByDescending(c => c.Fresh.Latest.Released.Value).ThenBy(c => c.Entry.Id, StringComparer.Ordinal)
                .FirstOrDefault();
            if (followed != null)
                return new HomeHeroPick { Reason = NewEpisode, Id = followed.Entry.Id, Entry = followed.Entry, Show = followed };

            var fresh = new Dictionary<string, HomeViewModel.FreshEpisodes>(StringComparer.Ordinal);
            foreach (var c in checks.Where(c => c.Fresh != null))
                fresh[c.Entry.Id] = c.Fresh;
            var recent = HomeViewModel.ContinueOrder(entries, fresh).FirstOrDefault(e => Free(e.Id));
            if (recent != null)
                return new HomeHeroPick { Reason = Continue, Id = recent.Id, Entry = recent, Show = checks.FirstOrDefault(c => c.Entry.Id == recent.Id) };

            var today = checks
                .Where(c => c.Fresh == null && c.Upcoming?.Released != null && Free(c.Entry.Id)
                    && c.Upcoming.Released.Value.ToOffset(now.Offset).Date == now.Date)
                .OrderBy(c => c.Upcoming.Released.Value).ThenBy(c => c.Entry.Id, StringComparer.Ordinal)
                .FirstOrDefault();
            if (today != null)
                return new HomeHeroPick { Reason = OutToday, Id = today.Entry.Id, Entry = today.Entry, Show = today };

            var top = (recommendations ?? Enumerable.Empty<RecommendationItem>()).FirstOrDefault(i => i?.Meta?.Id != null && Free(i.Meta.Id));
            if (top != null)
                return new HomeHeroPick { Reason = ForYou, Id = top.Meta.Id, Recommendation = top };
            return null;
        }

        /// The card's label, saying why it was picked: "New Episode" / "New Season", "Continue", "Next episode · today",
        /// "For you".
        public static string Badge(HomeHeroPick pick)
        {
            switch (pick?.Reason)
            {
                case NewEpisode: return pick.Show?.Fresh?.Badge;
                case Continue: return Tr.T("home.hero.badge.continue", "Continue");
                case OutToday: return Tr.F("home.badge.next-episode-day", "Next episode · {0}", Tr.T("discovery.when.today", "today"));
                case ForYou: return Tr.T("home.row.for-you", "For you");
                default: return null;
            }
        }
    }

    public sealed class HomeHeroPick
    {
        /// new-episode | continue | out-today | for-you (HomeHero's constants).
        public string Reason { get; set; }
        public string Id { get; set; }
        /// The library entry (every rule but for-you).
        public LibraryEntry Entry { get; set; }
        /// The show's new-episodes result: new-episode and out-today, and continue when the show has one.
        public HomeViewModel.ShowCheck Show { get; set; }
        /// The recommendation (for-you).
        public RecommendationItem Recommendation { get; set; }
    }
}
