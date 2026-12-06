using System;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Ru7100.Core.Api;
using Ru7100.Core.Ui;

namespace Ru7100.Core.App
{
    /// The commands the phone companion adds to the agent API (docs/phone-api.md, section 4). They are registered on the
    /// one router, so the loopback agent API and the LAN listener serve them alike; the phone key's scopes (playback,
    /// library) reach them.
    ///   status.wait      long poll on the playback change counter (PlaybackSequence)
    ///   sync.snapshot    the phone's Home and what is playing (SyncSnapshotBuilder)
    ///   feedback.record  thumbs and "not interested" into the TV's taste profile (IFeedbackSink, as the Rate dialog)
    public static class PhoneApi
    {
        public const int DefaultWaitMs = 20000;
        public const int MinWaitMs = 1000;
        public const int MaxWaitMs = 25000;
        public static readonly string[] FeedbackKinds = { "thumbs_up", "thumbs_down", "not_interested" };
        private static readonly string[] Types = { "series", "movie" };
        private static readonly Regex Imdb = new Regex("^tt\\d{5,10}$", RegexOptions.CultureInvariant);

        /// feedbackChanged runs after each recorded feedback (the TV's Home reloads its recommendation rows, so a title
        /// hidden on the phone leaves the TV too).
        public static void Register(ApiRouter router, IPlaybackCommands playback, PlaybackSequence sequence, SyncSnapshotBuilder snapshot,
            IFeedbackSink feedback, Action feedbackChanged = null)
        {
            if (router == null) throw new ArgumentNullException(nameof(router));

            router.Register(new ApiCommand("status.wait", new[] { ApiScopes.Playback, ApiScopes.Library }, new[] { "sinceSeq", "timeoutMs" }, async (a, t) =>
            {
                var since = ReadLong(a, "sinceSeq");
                var timeout = a.OptionalInt("timeoutMs", MinWaitMs, MaxWaitMs) ?? DefaultWaitMs;
                if (playback == null || sequence == null) throw new ApiException("unavailable", "Playback is not available", 503);
                // seq before the status: a change in between then shows up as a newer status under the older seq, and the
                // phone's next call returns at once, instead of an older status under the newer seq, which would hide it.
                var seq = since == null ? sequence.Current : await sequence.WaitAsync(since.Value, TimeSpan.FromMilliseconds(timeout), t).ConfigureAwait(false);
                var status = await playback.GetStatusAsync(t).ConfigureAwait(false);
                return new StatusWaitResult { Seq = seq, Playback = status };
            }));

            router.Register(new ApiCommand("sync.snapshot", new[] { ApiScopes.Library }, new[] { "sinceVersion" }, async (a, t) =>
            {
                var since = a.OptionalString("sinceVersion");
                if (since != null && since.Length > 128) throw ApiException.Invalid("sinceVersion may be at most 128 characters");
                if (snapshot == null) throw new ApiException("unavailable", "The library is not available", 503);
                return await snapshot.GetAsync(since, t).ConfigureAwait(false);
            }));

            router.Register(new ApiCommand("feedback.record", new[] { ApiScopes.Library }, new[] { "titleId", "type", "kind" }, async (a, t) =>
            {
                var id = a.RequireString("titleId");
                if (!Imdb.IsMatch(id)) throw ApiException.Invalid("titleId must be an IMDb id like tt0903747");
                if (a.Has("type")) a.Choice("type", Types, null);
                var kind = a.Has("kind") ? a.Choice("kind", FeedbackKinds, null) : throw ApiException.Missing("kind");
                if (feedback == null) throw new ApiException("unavailable", "Feedback is not available", 503);
                switch (kind)
                {
                    case "thumbs_up": await feedback.ThumbsUpAsync(id, t).ConfigureAwait(false); break;
                    case "thumbs_down": await feedback.ThumbsDownAsync(id, t).ConfigureAwait(false); break;
                    default: await feedback.NotInterestedAsync(id, t).ConfigureAwait(false); break;
                }
                try { feedbackChanged?.Invoke(); }
                catch (Exception) { }   // a UI listener's failure must not fail the recorded feedback
                return new { recorded = true };
            }));
        }

        private static long? ReadLong(ApiArgs a, string name)
        {
            var value = a.OptionalNumber(name, 0, 9007199254740991d);
            if (value == null) return null;
            if (Math.Floor(value.Value) != value.Value) throw ApiException.Invalid(name + " must be an integer");
            return (long)value.Value;
        }
    }

    public sealed class StatusWaitResult
    {
        public long Seq { get; set; }
        /// The same object as status.playback.
        public PlaybackSnapshot Playback { get; set; }
    }
}
