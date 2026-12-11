using System;
using System.Linq;

namespace Ru7100.Core.Ui
{
    /// Which episode a series' Play button means, shared by the TV's title page (DetailsViewModel) and the phone's
    /// episode list (title.episodes), so both point at the same one. Parity H1/H2/H3: resume in 1 s .. 90 %, otherwise
    /// the next released episode after one watched past 90 %, otherwise the library's next video, otherwise the first.
    public static class EpisodePick
    {
        /// The library position is worth resuming: past the first second and short of 90 %.
        public static bool InResumeWindow(LibraryState state) =>
            state != null && state.TimeOffsetMs > 1000 && (state.DurationMs <= 0 || state.TimeOffsetMs < 0.9 * state.DurationMs);

        /// The released episode after this one (specials only follow specials), or null.
        public static VideoInfo NextReleasedAfter(MetaDetail meta, VideoInfo current, DateTimeOffset now)
        {
            if (meta == null || current == null) return null;
            var list = meta.Videos.Where(v => current.Season <= 0 || v.Season > 0).ToList();
            var index = list.FindIndex(v => v.Id == current.Id);
            var next = index >= 0 && index + 1 < list.Count ? list[index + 1] : null;
            return next != null && UiFormat.IsReleased(next, now) ? next : null;
        }

        /// The episode Play means for a series, and where it resumes (0 = from the start).
        public static VideoInfo Primary(MetaDetail meta, LibraryEntry entry, ILibrary library, DateTimeOffset now, out long resumeMs)
        {
            resumeMs = 0;
            if (meta == null) return null;
            var state = entry?.State;
            var current = state == null ? null : meta.Videos.FirstOrDefault(v => v.Id == state.VideoId);
            if (UiFormat.IsReleased(current, now) && InResumeWindow(state))
            {
                resumeMs = state.TimeOffsetMs;
                return current;
            }
            if (entry != null && library != null)
            {
                if (current != null && (library.IsWatched(entry, meta, current.Id)
                    || state.DurationMs > 0 && state.TimeOffsetMs >= state.DurationMs * 0.9))
                    return meta.Videos.FirstOrDefault(v => v.Season > 0
                        && (v.Season > current.Season || v.Season == current.Season && v.Episode > current.Episode)
                        && UiFormat.IsReleased(v, now) && !library.IsWatched(entry, meta, v.Id));
                var primary = library.NextVideo(entry, meta);
                return UiFormat.IsReleased(primary, now) ? primary : null;
            }
            var released = meta.Videos.Where(v => UiFormat.IsReleased(v, now)).ToList();
            return released.FirstOrDefault(v => v.Season > 0) ?? released.FirstOrDefault();
        }

        public static VideoInfo Upcoming(MetaDetail meta, DateTimeOffset now) =>
            meta.Videos.Where(v => v.Season > 0 && v.Released > now).OrderBy(v => v.Released).FirstOrDefault();
    }
}
