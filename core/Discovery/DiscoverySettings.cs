// Every weight and threshold the discovery engine uses, in one place. Defaults follow docs/recommendations.md.
// Nothing is trained: each signal has a fixed weight and a half-life.
using System.Collections.Generic;

namespace Ru7100.Core.Discovery
{
    public sealed class SignalWeights
    {
        public double NetflixFactorFloor = 0.2;          // Netflix signals fade to this share ...
        public int NetflixFadeAfterTitles = 60;          // ... once this many titles have in-app activity
        public double PlayStarted = 0.3;
        public double ProgressMax = 0.5;
        public double CompletedMovie = 2.0;
        public double CompletedEpisode = 0.6;
        public double CompletedSeriesMax = 4.0;
        public double Rewatch = 2.0;
        public double AbandonedEarly = -2.0;
        public double AbandonedEarlyEpisode = -0.75;
        public double AbandonedLate = -0.5;
        public double ThumbsUp = 4.0;
        public double ThumbsDown = -5.0;
        public double NotInterested = -2.0;
        public double AddedToLibrary = 1.5;
        public double RemovedFromLibrary = -0.5;
        public double LibraryItem = 1.0;
        public double LibraryWatchedMovie = 2.0;
        public double LibraryWatchedSeries = 1.0;
        public double LibraryInProgress = 0.5;
    }

    public sealed class HalfLives
    {
        public double NetflixDays = 540;
        public double InAppDays = 180;
        public double ExplicitDays = 720;
        public double LibraryDays = 365;
    }

    public sealed class DiscoverySettings
    {
        public SignalWeights Weights = new SignalWeights();
        public HalfLives HalfLives = new HalfLives();
        public double AbandonEarlyRatio = 0.25;
        public double AbandonEarlyMinutes = 15;
        public int RewatchMinDays = 7;
        public double DislikedFranchiseThreshold = -1.5;
        public int CastLimit = 4;
        /// "genrePair" is the viewer's genre combinations (Action+Sci-Fi, Animation+Comedy), so distinct moods match
        /// sharply instead of averaging into one hybrid. "type" is small and centred: watching mostly series must not
        /// bury good movies. "person" counts only when the title shares someone with the profile.
        public Dictionary<string, double> FeatureWeights = new Dictionary<string, double>
        {
            ["genre"] = 0.4, ["genrePair"] = 0.15, ["person"] = 0.2, ["country"] = 0.1, ["era"] = 0.05, ["type"] = 0.04, ["keyword"] = 0.05,
        };
        /// Dislikes are normalised apart from likes, against at least this much negative weight, so a thumbs down or
        /// an early abandon gives a real negative affinity even when likes are many times larger.
        public double NegativeNormFloor = 2.0;
        public Dictionary<string, double> PersonRoleWeights = new Dictionary<string, double>
        {
            ["director"] = 1.0, ["writer"] = 0.6, ["cast"] = 0.5,
        };

        // Filters
        public int ReleaseWindowYears = 3;
        public int BecauseWindowYears = 12;
        public int TopPicksWindowYears = 5;
        /// Highly rated titles older than the top-picks window may still appear (in "Acclaimed picks") up to this age.
        public int AcclaimedWindowYears = 25;
        public double AcclaimedMinRating = 7.5;
        public double MinRatingNew = 6.0;                // a title released today
        public double MinRatingBase = 6.4;               // a title a year old or more
        public double RecencyRampDays = 365;
        public double UnratedGraceDays = 45;
        /// Popularity stand-in for the Mac feed's vote counts: a title a year old needs this many Trakt watchers
        /// (or TMDB popularity) to count as seen by enough people; a new title needs a tenth.
        public double MinTraktWatchers = 150;
        public double MinTmdbPopularity = 4;
        public HashSet<string> BlockedGenres = new HashSet<string> { "Talk-Show", "News", "Game-Show", "Adult", "Reality-TV" };

        /// Viewer's preferred language (ISO 639-1); originals in it count like English. "en" = English only.
        public string PreferredLanguage = "en";
        public HashSet<string> PreferredCountries = new HashSet<string>();
        public double ForeignPenalty = 0.08;
        public bool ExcludeForeign = false;

        // Scoring
        public double WeightAffinity = 0.42, WeightQuality = 0.30, WeightFreshness = 0.12, WeightSources = 0.08, WeightPopularity = 0.08;
        /// Quality curve: (rating - QualityFloorRating) / QualityRange, clamped, raised to QualityExponent (convex,
        /// so IMDb 8.5 stands well clear of 6.4).
        public double QualityFloorRating = 6.0, QualityRange = 3.0, QualityExponent = 1.3;
        public double FreshnessHalfLifeDays = 120;
        public double MmrLambda = 0.75;
        public double MaxDominantGenreShare = 0.4;
        public int MaxPerFranchise = 1;

        // Rows
        public int RowSize = 20;
        public int NewDays = 180;
        public int BecauseRows = 4;
        public int BecauseRowSize = 12;
        public int BecauseMinItems = 4;
        public double BecauseMinLink = 0.33;
        public double SeedMinWeight = 1.5;
        public double TopPicksMinAffinity = 0.0;
        public int GenreRows = 2;                       // "More Crime for you": the viewer's strongest genres
        public int GenreRowMinItems = 6;
        public double AnimeRowMinShare = 0.08;          // anime's share of the viewer's positive taste
        public int NewRowSize = 15;                     // New for you is capped so Top picks keeps the best of the rest
        public int AcclaimedRowMinItems = 6;
        /// "Because you watched" seeds and genre rows are chosen from this many times the rows shown, so they rotate.
        public int RotationCandidates = 3;

        // Rotation and impression fatigue (anti-staleness)
        /// Daily exploration: each title gets a deterministic offset in ±DailyJitter from a hash of the date and its
        /// id, so close contenders change places day to day while taste and quality still decide.
        public double DailyJitter = 0.045;
        /// A title counts as shown again only when it was last shown at least this long ago (once per day of use, so
        /// refreshes every few hours and manual re-runs do not burn titles).
        public double ImpressionMinGapHours = 20;
        /// Only the first cards of each row count as shown (the viewer rarely scrolls further).
        public int ImpressionVisibleItems = 10;
        /// Fatigue: none for the first impression, FatigueGentle per impression up to FatigueStrongAfter, then
        /// FatigueStrong per further impression, at most FatigueMax; it fades linearly to 0 over FatigueRecoveryDays
        /// since the title was last shown.
        public double FatigueGentle = 0.025;
        public int FatigueStrongAfter = 4;
        public double FatigueStrong = 0.05;
        public double FatigueMax = 0.25;
        public double FatigueRecoveryDays = 28;
        /// A seed or genre row shown on an earlier day is held back by up to this much (rank steps are 0.1), fading
        /// over RowCooldownDays; same-day use never holds it back, so the feed is stable within a day.
        public double RowCooldown = 0.6;
        public double RowCooldownDays = 4;
        public double RowJitter = 0.06;
    }
}
