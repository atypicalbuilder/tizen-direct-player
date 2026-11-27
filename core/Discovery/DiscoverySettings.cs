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
        public Dictionary<string, double> FeatureWeights = new Dictionary<string, double>
        {
            ["genre"] = 0.5, ["person"] = 0.2, ["country"] = 0.1, ["era"] = 0.05, ["type"] = 0.1, ["keyword"] = 0.05,
        };
        public Dictionary<string, double> PersonRoleWeights = new Dictionary<string, double>
        {
            ["director"] = 1.0, ["writer"] = 0.6, ["cast"] = 0.5,
        };

        // Filters
        public int ReleaseWindowYears = 3;
        public int BecauseWindowYears = 12;
        public int TopPicksWindowYears = 5;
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
        public double WeightAffinity = 0.45, WeightQuality = 0.25, WeightFreshness = 0.12, WeightSources = 0.10, WeightPopularity = 0.08;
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
        public double BecauseMinLink = 0.4;
        public double SeedMinWeight = 1.5;
        public double TopPicksMinAffinity = 0.0;
        public int GenreRows = 2;                       // "More Crime for you": the viewer's strongest genres
        public int GenreRowMinItems = 6;
        public double AnimeRowMinShare = 0.08;          // anime's share of the viewer's positive taste
    }
}
