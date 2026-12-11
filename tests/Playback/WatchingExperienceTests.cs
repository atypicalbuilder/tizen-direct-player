using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ru7100.Core;
using Ru7100.Core.App;
using Ru7100.Core.Playback;
using Xunit;

namespace Ru7100.Tests.Playback
{
    public class WatchingExperienceTests
    {
        private static readonly CancellationToken None = CancellationToken.None;
        private const string Srt = "1\n00:00:01,000 --> 00:00:04,000\nHello\n";
        private static Harness Show()
        {
            var h = new Harness();
            h.Catalog.Metas["tt100"] = FakeCatalog.Series("tt100", "Show", 1, 3);
            h.Resolver.Streams = id => new[] { Harness.Torrent("good-" + id) };
            return h;
        }

        private static async Task Play(PlaybackSession session, int episode = 1)
        {
            var result = await session.PlayAsync(new PlayRequest { MetaId = "tt100", Season = 1, Episode = episode }, None);
            Assert.Equal(PlayStatus.Playing, result.Status);
        }

        private static SubtitleCandidate Sub(string url) => new SubtitleCandidate { Url = url, Language = "eng" };

        [Fact]
        public async Task RejectedSwitchRestoresExactTracksAndPause()
        {
            using var h = Show();
            var tracks = new[] { new TrackInfo { Index = 0, Language = "eng" }, new TrackInfo { Index = 1, Language = "eng" } };
            h.Player.AudioFor = url => url.EndsWith("/dub") ? new[] { new TrackInfo { Language = "rus" } } : tracks;
            h.Player.SubtitlesFor = _ => tracks;
            var session = await h.StartAsync();
            await Play(session);
            await session.PendingSubtitleWork;
            await session.SelectAudioAsync(1, None);
            await session.SelectSubtitleAsync(new SubtitleDecision { Kind = SubtitleKind.Embedded, EmbeddedIndex = 1 }, None);
            await session.PauseAsync(None);
            var result = await session.SwitchSourceAsync(Harness.Torrent("dub"), None);
            Assert.Equal(PlayStatus.Failed, result.Status);
            Assert.Equal("paused", session.GetStatus().Phase);
            Assert.Equal(PlayerState.Paused, h.Player.State);
            Assert.Equal(1, h.Player.SelectedAudio);
            Assert.Equal(1, h.Player.SelectedSubtitle);
        }

        [Fact]
        public async Task CancelledSwitchAfterDecoderHandoffRestoresOriginalPlayback()
        {
            using var h = Show();
            var session = await h.StartAsync();
            await Play(session);
            var original = h.Player.LastUrl;
            using var cancel = new CancellationTokenSource();
            h.Player.OpenHook = (url, start, token) =>
            {
                h.Player.OpenHook = null;
                h.Player.State = PlayerState.Preparing;
                cancel.Cancel();
                return Task.FromCanceled(token);
            };
            var result = await session.SwitchSourceAsync(Harness.Torrent("second"), cancel.Token);
            Assert.Equal(PlayStatus.Superseded, result.Status);
            Assert.Equal(original, h.Player.LastUrl);
            Assert.Equal(PlayerState.Playing, h.Player.State);
            Assert.Equal("playing", session.GetStatus().Phase);
        }

        [Fact]
        public async Task ASlowSourceSwitchKeepsChangesToAutoplayAndStopAfter()
        {
            using var h = Show();
            var session = await h.StartAsync();
            await Play(session);
            h.Opener.Blocked.Add("next");
            var switching = session.SwitchSourceAsync(Harness.Torrent("next"), None);
            await Wait.Until(() => h.Opener.Call("next") != null);
            await session.SetBingeAsync(true, None);
            await session.StopAfterCurrentAsync(true, None);
            h.Opener.Complete(h.Opener.Call("next"));
            var result = await switching;
            Assert.Equal(PlayStatus.Playing, result.Status);
            Assert.Equal(PlaybackMode.Binge, result.Mode);
            Assert.True(session.GetStatus().Session.StopAfterCurrent);
        }

        [Fact]
        public async Task SwitchingSourcesDoesNotDismissKeepWatchingCredits()
        {
            using var h = Show();
            var session = await h.StartAsync();
            await Play(session);
            await session.SetBingeAsync(true, None);
            await session.HoldAdvanceAsync(None);
            var result = await session.SwitchSourceAsync(Harness.Torrent("other"), None);
            Assert.Equal(PlayStatus.Playing, result.Status);
            await session.PendingSubtitleWork;
            h.Player.DurationMs = 2_400_000;
            h.Player.PositionMs = 2_360_000;
            await h.PlayTicksAsync(2);
            Assert.True(session.GetStatus().Session.MarkedWatched);
            Assert.Equal("tt100:1:1", session.CurrentVideo.Id);
        }

        [Fact]
        public async Task RewindUpdatesContinueWatchingWithoutWaitingToCatchUp()
        {
            using var h = Show();
            var session = await h.StartAsync();
            await Play(session);
            await session.PendingSubtitleWork;
            h.Player.DurationMs = 2_400_000;
            h.Player.PositionMs = 600_000;
            await session.TickAsync();
            await session.SeekAsync(180_000, None);
            await session.TickAsync();
            await session.FlushHistoryAsync();
            Assert.Contains("progress tt100:1:1 180000", h.Progress.Snapshot());
        }

        [Fact]
        public async Task LateDownloadCannotTurnSubtitlesBackOnNextEpisode()
        {
            using var h = Show();
            h.Player.SubtitlesFor = _ => new[] { new TrackInfo { Language = "eng" } };
            var session = await h.StartAsync();
            await Play(session);
            await session.PendingSubtitleWork;
            var slow = new TaskCompletionSource<string>();
            h.Subtitles.Hook = (_, token) => slow.Task;
            var first = session.SelectSubtitleAsync(new SubtitleDecision { Kind = SubtitleKind.External, External = Sub("slow") }, None);
            Assert.False(first.IsCompleted);
            await session.SelectSubtitleAsync(null, None);
            slow.SetResult(Srt);
            await first;
            await Play(session, 2);
            await session.PendingSubtitleWork;
            Assert.Equal(SubtitleKind.None, session.GetStatus().Tracks.Subtitle.Kind);
        }

        [Fact]
        public async Task ChoosingOffDuringLookupKeepsOtherTracksInTheMenu()
        {
            using var h = Show();
            var pending = new TaskCompletionSource<IReadOnlyList<SubtitleCandidate>>();
            h.Resolver.SubtitlesTask = pending.Task;
            var session = await h.StartAsync();
            await Play(session);
            await session.SelectSubtitleAsync(null, None);
            pending.SetResult(new[] { Sub("late") });
            await session.PendingSubtitleWork;
            Assert.Equal(SubtitleKind.None, session.GetStatus().Tracks.Subtitle.Kind);
            Assert.Equal("late", Assert.Single(session.ExternalSubtitles).Url);
        }

        [Fact]
        public async Task SubtitlesFoundOnlyByFileLookupAreUsed()
        {
            using var h = Show();
            var source = Harness.Torrent("file");
            source.Filename = "Show.S01E01.mkv";
            h.Resolver.Streams = _ => new[] { source };
            h.Resolver.SubtitlesForFile = _ => new[] { Sub("matched") };
            h.Subtitles.Files["matched"] = Srt;
            var session = await h.StartAsync();
            await Play(session);
            await session.PendingSubtitleWork;
            Assert.Equal("matched", session.GetStatus().Tracks.Subtitle.External?.Url);
        }

        [Fact]
        public async Task InvalidAutomaticSubtitleFallsBackToAnotherFileInTheSameLanguage()
        {
            using var h = Show();
            h.Resolver.Subtitles = new[] { Sub("empty"), Sub("working") };
            h.Subtitles.Files["empty"] = "<html>Unavailable</html>";
            h.Subtitles.Files["working"] = Srt;
            var session = await h.StartAsync();
            await Play(session);
            await session.PendingSubtitleWork;
            Assert.Equal("working", session.GetStatus().Tracks.Subtitle.External.Url);
            Assert.Equal("fallback", session.GetStatus().Tracks.Subtitle.Reason);
        }

        [Fact]
        public async Task FailedManualPickIsReportedInsteadOfSubstitutingAnotherFile()
        {
            using var h = Show();
            var pending = new TaskCompletionSource<IReadOnlyList<SubtitleCandidate>>();
            h.Resolver.SubtitlesTask = pending.Task;
            var session = await h.StartAsync();
            await Play(session);
            var broken = Sub("broken");
            await session.SelectSubtitleAsync(new SubtitleDecision { Kind = SubtitleKind.External, External = broken }, None);
            var other = Sub("other");
            other.HashMatch = true;
            h.Subtitles.Files["other"] = Srt;
            pending.SetResult(new[] { other });
            await session.PendingSubtitleWork;
            var decision = session.GetStatus().Tracks.Subtitle;
            Assert.Equal("broken", decision.External.Url);
            Assert.StartsWith("load_failed", decision.Reason);
        }

        [Fact]
        public async Task TurningOffDuringAReleaseUpgradeWinsEvenWhenTheDownloadSucceeds()
        {
            using var h = Show();
            var source = Harness.Torrent("file");
            source.Filename = "Show.S01E01.mkv";
            h.Resolver.Streams = _ => new[] { source };
            var next = Sub("better");
            next.HashMatch = true;
            h.Resolver.Subtitles = new[] { Sub("original") };
            h.Resolver.SubtitlesForFile = _ => new[] { next };
            var slow = new TaskCompletionSource<string>();
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            h.Subtitles.Hook = (url, token) =>
            {
                if (url == "original") return Task.FromResult(Srt);
                started.SetResult(true);
                return slow.Task;
            };
            var session = await h.StartAsync();
            await Play(session);
            await Wait.Until(() => started.Task.IsCompleted);
            Assert.Equal("original", session.GetStatus().Tracks.Subtitle.External.Url);
            await session.SelectSubtitleAsync(null, None);
            slow.SetResult(Srt);
            await session.PendingSubtitleWork;
            Assert.Equal(SubtitleKind.None, session.GetStatus().Tracks.Subtitle.Kind);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("<html>Unavailable</html>")]
        public async Task BrokenReleaseUpgradeKeepsWorkingSubtitleAndOffset(string response)
        {
            using var h = Show();
            var source = Harness.Torrent("file");
            source.Filename = "Show.S01E01.1080p.BluRay.x265-RARBG.mkv";
            h.Resolver.Streams = _ => new[] { source };
            h.Resolver.Subtitles = new[] { Sub("original") };
            h.Subtitles.Files["original"] = Srt;
            var next = Sub("better");
            next.HashMatch = true;
            var pending = new TaskCompletionSource<bool>();
            h.Resolver.FileGate = pending.Task;
            h.Resolver.SubtitlesForFile = _ => new[] { next };
            if (response != null) h.Subtitles.Files["better"] = response;
            var session = await h.StartAsync();
            await Play(session);
            await Wait.Until(() => { lock (h.Resolver.SubtitleQueries) return h.Resolver.SubtitleQueries.Count == 2; });
            session.SetSubtitleOffset(500);
            pending.SetResult(true);
            await session.PendingSubtitleWork;
            Assert.Equal("original", session.GetStatus().Tracks.Subtitle.External.Url);
            Assert.Equal(500, session.GetStatus().Tracks.SubtitleOffsetMs);
            var seen = new List<string>();
            session.SubtitleCue += (_, cue) => seen.Add(cue.Text);
            await session.SeekAsync(2000, None);
            Assert.Contains("Hello", seen);
        }

        [Fact]
        public async Task ExternalStyledFileUsesAuthoredPositionsOverlapsAndViewerOffsetAfterSeek()
        {
            using var h = Show();
            h.Resolver.Subtitles = new[] { Sub("https://subs/file") };
            h.Subtitles.Files["https://subs/file"] = @"[Script Info]
PlayResX: 1920
PlayResY: 1080
[Events]
Dialogue: 0,0:00:03.00,0:00:04.00,Default,,0,0,0,,Short
Dialogue: 1,0:00:01.00,0:00:05.00,Default,,0,0,0,,{\an7\pos(300,200)}Sign";
            var session = await h.StartAsync();
            using var controls = new SessionPlayerControls(session, new Ru7100.Core.Ui.PlayerSettings());
            await Play(session);
            await session.PendingSubtitleWork;
            session.SetSubtitleOffset(500);
            await session.SeekAsync(3500, None);
            var snapshot = controls.Snapshot;
            Assert.Null(snapshot.SubtitleText);
            Assert.NotNull(snapshot.StyledSubtitles);
            Assert.Equal(2, snapshot.StyledSubtitles.Count);
            await session.SeekAsync(4500, None);
            var line = Assert.Single(controls.Snapshot.StyledSubtitles);
            Assert.Equal("Sign", line.Text);
            Assert.Equal(300, line.X);
            Assert.Equal(200, line.Y);
            await session.SeekAsync(1499, None);
            Assert.Empty(controls.Snapshot.StyledSubtitles);
            await session.SelectSubtitleAsync(null, None);
            Assert.Null(controls.Snapshot.StyledSubtitles);
        }
    }
}
