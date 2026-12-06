using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Ru7100.Core;
using Ru7100.Core.Playback;
using Xunit;
using D = Ru7100.Tests.Playback.SubtitleTimingData;

namespace Ru7100.Tests.Playback
{
    /// The viewer's subtitle offset belongs to one subtitle on one video; offsets set every few minutes still reveal a
    /// speed; the UI applying a saved language does not block the swap to a subtitle made for the release.
    public class SubtitleSessionFixesTests
    {
        private static readonly CancellationToken None = CancellationToken.None;
        private const double PalToFilm = 25 / (24000 / 1001.0);
        private const string RarbgFile = "Show.S01E01.1080p.BluRay.x265-RARBG.mp4";

        private static Harness ShowHarness()
        {
            var h = new Harness();
            var show = FakeCatalog.Series("tt100", "Show", 1, 3);
            h.Catalog.Metas[show.Summary.Id] = show;
            h.Resolver.Streams = videoId =>
            {
                var torrent = Harness.Torrent("A-" + videoId);
                torrent.Filename = RarbgFile.Replace("S01E01", "S01E" + videoId.Split(':').Last().PadLeft(2, '0'));
                return new[] { torrent };
            };
            h.Opener.Head = Enumerable.Range(0, 65536).Select(i => (byte)(i % 251)).ToArray();
            h.Opener.Tail = Enumerable.Range(0, 65536).Select(i => (byte)(i * 7 % 253)).ToArray();
            return h;
        }

        private static string Srt(long[] starts)
        {
            var text = new StringBuilder();
            for (var i = 0; i < starts.Length; i++)
                text.Append(i + 1).Append('\n').Append(Time(starts[i])).Append(" --> ").Append(Time(starts[i] + 1500)).Append("\nline\n\n");
            return text.ToString();
        }

        private static string Time(long ms) =>
            TimeSpan.FromMilliseconds(ms).ToString(@"hh\:mm\:ss\,fff", System.Globalization.CultureInfo.InvariantCulture);

        private static SubtitleCandidate Sub(string url, string language, string release) =>
            new SubtitleCandidate { Url = url, Language = language, Release = release };

        private static async Task<PlaybackSession> PlayAsync(Harness h, int episode = 1)
        {
            h.Resolver.Subtitles = new[] { Sub("http://subs/en-web", "eng", "Show.S01E01.720p.AMZN.WEB-DL.DDP5.1.H.264-NTb") };
            h.Subtitles.Files["http://subs/en-web"] = Srt(D.AmazonEnglish);
            var session = await h.StartAsync();
            await session.PlayAsync(new PlayRequest { MetaId = "tt100", Season = 1, Episode = episode }, None);
            await session.PendingSubtitleWork;
            return session;
        }

        private static async Task SettleAsync(Harness h, PlaybackSession session, long position, int offset)
        {
            h.Player.PositionMs = position;
            session.SetSubtitleOffset(offset);
            await h.Clock.AdvanceAsync(TimeSpan.FromSeconds(4));
            await session.TickAsync();
        }

        [Fact]
        public async Task TheNextEpisodeStartsWithNoOffset()
        {
            using (var h = ShowHarness())
            {
                var session = await PlayAsync(h);
                h.Player.PositionMs = 60_000;
                session.SetSubtitleOffset(2_500);
                Assert.Equal(2_500, h.Player.SubtitleOffset);

                await session.PlayAsync(new PlayRequest { MetaId = "tt100", Season = 1, Episode = 2 }, None);
                await session.PendingSubtitleWork;
                Assert.Equal(0, session.GetStatus().Tracks.SubtitleOffsetMs);
                Assert.Equal(0, h.Player.SubtitleOffset);   // embedded cues too
            }
        }

        [Fact]
        public async Task AnotherSubtitleStartsWithNoOffset()
        {
            using (var h = ShowHarness())
            {
                var session = await PlayAsync(h);
                h.Player.PositionMs = 60_000;
                session.SetSubtitleOffset(-1_500);
                h.Subtitles.Files["http://subs/es"] = Srt(D.AmazonSpanish);
                await session.SelectSubtitleAsync(new SubtitleDecision { Kind = SubtitleKind.External, External = Sub("http://subs/es", "spa", null) }, None);
                Assert.Equal(0, session.GetStatus().Tracks.SubtitleOffsetMs);
                Assert.Equal(0, h.Player.SubtitleOffset);

                // Choosing the same subtitle again keeps it.
                session.SetSubtitleOffset(700);
                await session.SelectSubtitleAsync(new SubtitleDecision { Kind = SubtitleKind.External, External = Sub("http://subs/es", "spa", null) }, None);
                Assert.Equal(700, session.GetStatus().Tracks.SubtitleOffsetMs);
            }
        }

        [Fact]
        public async Task OffsetsNudgedEveryFewMinutesStillRevealTheSpeed()
        {
            using (var h = ShowHarness())
            {
                var session = await PlayAsync(h);
                // A 25 fps subtitle on a 23.976 fps file drifts ~2.6 s a minute; the viewer nudges it every 2.5 minutes.
                foreach (var minutes in new[] { 2.0, 4.5, 7.0 })
                {
                    var position = (long)(minutes * 60_000);
                    var offset = (int)Math.Round(position - position / PalToFilm);
                    await SettleAsync(h, session, position, offset);
                }
                var sync = session.SubtitleSync;
                Assert.Equal("offset", sync.Source);
                Assert.InRange(sync.Scale, PalToFilm - 0.001, PalToFilm + 0.001);
            }
        }

        [Fact]
        public async Task ARefinementMomentsLaterReplacesTheAnchor()
        {
            using (var h = ShowHarness())
            {
                var session = await PlayAsync(h);
                await SettleAsync(h, session, 60_000, 9_000);   // a wild first guess
                var at2 = 90_000L;
                await SettleAsync(h, session, at2, (int)Math.Round(at2 - at2 / PalToFilm));   // corrected 30 s later
                var at3 = 420_000L;
                await SettleAsync(h, session, at3, (int)Math.Round(at3 - at3 / PalToFilm));
                Assert.Equal("offset", session.SubtitleSync.Source);
                Assert.InRange(session.SubtitleSync.Scale, PalToFilm - 0.001, PalToFilm + 0.001);
            }
        }

        [Fact]
        public async Task ASavedLanguageAppliedByTheUiCanStillBeSwappedForTheRelease()
        {
            using (var h = ShowHarness())
            {
                var web = Sub("http://subs/en-web", "eng", "Show.S01E01.720p.AMZN.WEB-DL.DDP5.1.H.264-NTb");
                h.Resolver.Subtitles = new[] { web };
                var answer = new TaskCompletionSource<bool>();
                h.Resolver.FileGate = answer.Task;
                h.Resolver.SubtitlesForFile = file => new[] { web, Sub("http://subs/en-rarbg", "eng", "Show.S01E01.1080p.BluRay.x265-RARBG") };
                h.Subtitles.Files["http://subs/en-web"] = Srt(D.AmazonEnglish);
                h.Subtitles.Files["http://subs/en-rarbg"] = Srt(D.AmazonEnglish);
                var session = await h.StartAsync();
                await session.PlayAsync(new PlayRequest { MetaId = "tt100", Season = 1, Episode = 1 }, None);
                await Wait.Until(() => session.GetStatus().Tracks.Subtitle?.External?.Url == "http://subs/en-web", "automatic choice");
                await session.SelectSubtitleAsync(new SubtitleDecision { Kind = SubtitleKind.External, External = web }, "preference", None);
                answer.SetResult(true);
                await session.PendingSubtitleWork;
                var decision = session.GetStatus().Tracks.Subtitle;
                Assert.Equal("http://subs/en-rarbg", decision.External.Url);
                Assert.Equal("release_match", decision.Reason);
            }
        }
    }
}
