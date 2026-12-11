using System;
using System.Text.RegularExpressions;

namespace Ru7100.Core.Playback
{
    // Use explicit file metadata. A bare pack name, translated title or missing filename
    // is inconclusive. Never infer episode numbers from quality, size or absolute anime numbering.
    internal static class EpisodeSource
    {
        private static readonly Regex Episode = new Regex(
            @"(?<![\p{L}0-9])(?:s(?<s>[0-9]{1,3})[ ._-]*e|(?<s>[0-9]{1,2})x)(?<e>[0-9]{1,4})(?:(?:[ ._]*- *e?|e)(?<end>[0-9]{1,4}))?(?![0-9])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex Year = new Regex(@"(?<![0-9])(?:19|20)[0-9]{2}(?![0-9])");
        private static readonly Regex Run = new Regex(@"(?<![0-9])(?:19|20)[0-9]{2}\s*[-–]\s*((?:19|20)[0-9]{2})(?![0-9])");
        private static readonly Regex Imdb = new Regex(@"\btt[0-9]{5,10}\b", RegexOptions.IgnoreCase);
        private static readonly Regex Separators = new Regex(@"[^\p{L}0-9]+");

        public static bool Conflicts(MetaDetail meta, VideoInfo video, StreamCandidate source)
        {
            if (meta.Summary.Type != MediaType.Series) return false;
            var file = source.Filename;
            if (string.IsNullOrWhiteSpace(file)) file = source.Title;
            if (string.IsNullOrWhiteSpace(file)) return false;
            file = file.Split('\n')[0].Replace('\\', '/');
            file = file.Substring(file.LastIndexOf('/') + 1);
            var id = Imdb.Match(file);
            if (id.Success && Imdb.IsMatch(meta.Summary.Id ?? "") &&
                !string.Equals(id.Value, meta.Summary.Id, StringComparison.OrdinalIgnoreCase)) return true;

            var match = Episode.Match(file);
            if (!match.Success) return false;
            var prefix = file.Substring(0, match.Index);
            var run = Run.Match(prefix);
            var start = Year.Match(meta.Summary.ReleaseInfo ?? "");
            if (run.Success && start.Success && int.Parse(run.Groups[1].Value) < int.Parse(start.Value)) return true;

            // A different installment of the same franchise, e.g. "Show (2006)" vs "Show: Revival".
            var year = Year.Match(prefix);
            if (year.Success)
            {
                var name = Separators.Replace(prefix.Substring(0, year.Index), " ").Trim();
                var expected = Separators.Replace(meta.Summary.Name ?? "", " ").Trim();
                if (name.Length > 0 && expected.Length > 0)
                {
                    if (expected.StartsWith(name + " ", StringComparison.OrdinalIgnoreCase)
                        && (!start.Success || start.Value != year.Value)) return true;
                    if (start.Success && year.Value != start.Value && video.Released.HasValue
                        && year.Value != video.Released.Value.Year.ToString()
                        && !name.Equals(expected, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            for (; match.Success; match = match.NextMatch())
            {
                int first = int.Parse(match.Groups["e"].Value);
                int last = match.Groups["end"].Success ? int.Parse(match.Groups["end"].Value) : first;
                if (int.Parse(match.Groups["s"].Value) == video.Season && first <= video.Episode && video.Episode <= last)
                    return false;
            }
            return true;
        }
    }
}
