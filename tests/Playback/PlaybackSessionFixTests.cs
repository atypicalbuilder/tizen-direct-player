using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ru7100.Core;
using Ru7100.Core.Playback;
using Xunit;

namespace Ru7100.Tests.Playback
{
    /// Regressions from the 2026-11-30 review.
    public class PlaybackSessionFixTests
    {
        private static readonly CancellationToken None = CancellationToken.None;

        /// A source whose playhead read (taken by the monitor's health pass) can run code, like a viewer's key press
        /// landing in the middle of that pass.
        private sealed class HookSource : FakeSource, IPlayheadSource
        {
            public HookSource(string url) : base(url) { }
            public Action OnRead;
            long IPlayheadSource.ContiguousBytesAhead { get { OnRead?.Invoke(); return ContiguousBytesAhead; } }
            int IPlayheadSource.FirstMissingPiece => FirstMissingPiece;
            long IPlayheadSource.ReadyThroughBytes => ReadyThroughBytes;
        }

        private sealed class HookOpener : ISourceOpener
        {
            public readonly List<HookSource> Opened = new List<HookSource>();
            public Task<IOpenedSource> OpenAsync(StreamCandidate candidate, CancellationToken token)
            {
                var source = new HookSource("http://127.0.0.1/" + candidate.Name);
                lock (Opened)
                    Opened.Add(source);
                return Task.FromResult<IOpenedSource>(source);
            }
        }

        private static async Task<(Harness h, HookOpener opener, PlaybackSession session)> StalledAsync()
        {
            var h = new Harness();
            var show = FakeCatalog.Series("tt100", "Show", 1, 4);
            h.Catalog.Metas[show.Summary.Id] = show;
            var candidates = new[] { Harness.Torrent("stuck"), Harness.Torrent("fresh") };
            h.Resolver.Streams = _ => candidates;
            h.Options.Race.InitialConcurrency = 1;
            var opener = new HookOpener();
            var session = new PlaybackSession(new PlaybackServices
            {
                Catalog = h.Catalog, Library = h.Library, Resolver = h.Resolver, Opener = opener, Player = h.Player, Progress = h.Progress,
                Store = h.Store, Clock = h.Clock, Subtitles = h.Subtitles, Log = message => { lock (h.Log) h.Log.Add(message); },
            }, h.Options);
            h.Session = session;
            await session.InitializeAsync(None);
            await session.PlayAsync(new PlayRequest { MetaId = "tt100", Season = 1, Episode = 1 }, None);
            h.Player.State = PlayerState.Playing;
            h.Player.PositionMs = 100_000;
            h.Player.DurationMs = 2_400_000;
            await h.PlayTicksAsync(4);                       // healthy
            h.Player.State = PlayerState.Buffering;          // then frozen
            return (h, opener, session);
        }

        /// Monitor passes until the stuck source is replaced (the pass that decides it is the last one).
        private static async Task<int> TicksToReplacementAsync()
        {
            var (h, _, _) = await StalledAsync();
            using (h)
            {
                var ticks = 0;
                while (h.Player.LastUrl.EndsWith("stuck") && ticks < 60)
                {
                    await h.PlayTicksAsync(1, 0);
                    ticks++;
                }
                Assert.True(h.Player.LastUrl.EndsWith("fresh"));
                return ticks;
            }
        }

        /// Guard for the health pass, which now runs under the session gate (it used to mutate the session's health and
        /// recovery state off the gate while Pause, Seek and the checkpoint serializer held it): a Pause that lands during
        /// the pass that would replace a stalled source wins, and the source is not switched under the paused picture.
        [Fact]
        public async Task APauseDuringTheHealthPassThatWouldReplaceTheSourceWins()
        {
            var replaceAt = await TicksToReplacementAsync();
            var (h, opener, session) = await StalledAsync();
            using (h)
            {
                for (var i = 1; i < replaceAt; i++)
                    await h.PlayTicksAsync(1, 0);
                Assert.EndsWith("stuck", h.Player.LastUrl);
                Task pause = null;
                var stuck = opener.Opened.Single();
                stuck.OnRead = () =>
                {
                    stuck.OnRead = null;
                    pause = session.PauseAsync(None);   // the viewer presses Pause right now
                };
                await h.PlayTicksAsync(1, 0);           // the pass that replaced the source
                Assert.NotNull(pause);
                await pause.WaitAsync(TimeSpan.FromSeconds(5));
                await ManualClock.Settle();
                Assert.EndsWith("stuck", h.Player.LastUrl);
                Assert.Single(opener.Opened);
                var status = session.GetStatus();
                Assert.Equal("paused", status.Phase);
            }
        }
    }
}
