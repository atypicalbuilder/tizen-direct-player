using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Ru7100.Core;
using Ru7100.Core.Api;
using Ru7100.Core.App;
using Ru7100.Core.Playback;
using Ru7100.Core.Ui;
using Ru7100.Tests.Playback;
using Xunit;
using ApiFakeAccount = Ru7100.Fakes.FakeAccount;
using ApiFakeAddons = Ru7100.Fakes.FakeAddonRegistry;
using ApiRecommendationItem = Ru7100.Core.Api.RecommendationItem;

namespace Ru7100.Tests.App
{
    /// The phone companion's commands (docs/phone-api.md, 4.1-4.3) on the real composition root, with fakes for the
    /// network and the player, as the phone's key (playback and library scopes) calls them.
    public class PhoneApiTests
    {
        private static readonly CancellationToken None = CancellationToken.None;
        private static readonly string[] Phone = { ApiScopes.Playback, ApiScopes.Library };
        private const string Followed = "tt1000001";   // in Continue watching, with a new episode out yesterday
        private const string UpNext = "tt1000002";     // its next episode is up, watched an hour ago
        private const string Coming = "tt1000003";     // not started lately, next episode in three days
        private const string Movie = "tt1000004";
        private const string Removed = "tt1000005";

        private sealed class Rig : IDisposable
        {
            public readonly ManualClock Clock = new ManualClock();
            public readonly FakeCatalog Catalog = new FakeCatalog();
            public readonly FakeResolver Resolver = new FakeResolver();
            public readonly FakePlayer Player = new FakePlayer();
            public readonly MemoryStore Store = new MemoryStore();
            public readonly FakeLibrary Library = new FakeLibrary();
            public readonly AppHost App;

            public Rig()
            {
                var now = Clock.UtcNow;
                Catalog.Metas[Followed] = Series(Followed, "Followed", (1, 1, now.AddDays(-60)), (1, 2, now.AddDays(-30)), (1, 3, now.AddDays(-1)));
                Catalog.Metas[UpNext] = Series(UpNext, "Up Next", (1, 1, now.AddDays(-400)), (1, 2, now.AddDays(-399)));
                Catalog.Metas[Coming] = Series(Coming, "Coming", (1, 4, now.AddDays(-40)), (1, 5, now.AddDays(3)));
                Library.Entries[Followed] = Entry(Followed, MediaType.Series, now.AddDays(-10), Followed + ":1:2", 600_000, now.AddDays(-30));
                Library.Entries[UpNext] = Entry(UpNext, MediaType.Series, now.AddHours(-1), UpNext + ":1:2", 1, now.AddDays(-399));
                Library.Entries[Coming] = Entry(Coming, MediaType.Series, now.AddDays(-50), null, 0, now.AddDays(-40));
                Library.Entries[Movie] = Entry(Movie, MediaType.Movie, now.AddDays(-2), null, 0, null);
                var removed = Entry(Removed, MediaType.Movie, now, Removed, 600_000, null);
                removed.Removed = true;
                Library.Entries[Removed] = removed;
                Resolver.Streams = videoId => new[] { Harness.Torrent("A-" + videoId) };
                App = new AppHost(new AppPlatform
                {
                    Store = Store, Player = Player, Opener = new FakeOpener(Clock), Clock = Clock,
                    Catalog = Catalog, Sources = Resolver, Library = Library, Account = new ApiFakeAccount(),
                    Addons = new ApiFakeAddons(), Progress = new FakeProgress(), Subtitles = new FakeSubtitleLoader(),
                    CatalogRows = new StaticCatalogRows(Array.Empty<CatalogRowSpec>()),
                    PlaybackOptions = new PlaybackOptions { AutoMonitor = false },
                });
                App.InitializeAsync(None).GetAwaiter().GetResult();
                App.SyncSnapshot.TimeZone = TimeZoneInfo.Utc;
                App.Recommendations.ReplaceAsync(new RecommendationSnapshot
                {
                    Rows = new[]
                    {
                        new RecommendationRow { Id = "your-shows", Title = "Your shows: new and coming up", Items = new[] { Rec("tt2000001", "series", "Season 3 · Jan 14") } },
                        new RecommendationRow { Id = "new-for-you", Title = "New for you", Items = new[] { Rec("tt3000001", "movie", null), Rec("tt3000002", "series", "Because you watched Followed") } },
                    },
                }, null, None).GetAwaiter().GetResult();
            }

            public async Task<JToken> Api(string command, object args = null)
            {
                var response = await Call(command, args);
                Assert.True(response.Ok, command + ": " + response.Body);
                return response.Body["result"];
            }

            public Task<ApiResponse> Call(string command, object args = null) =>
                App.Router.ExecuteAsync(command, args == null ? null : JObject.FromObject(args), Phone, None);

            public void Dispose() => App.Dispose();
        }

        private static MetaDetail Series(string id, string name, params (int Season, int Episode, DateTimeOffset Released)[] episodes) => new MetaDetail
        {
            Summary = new MetaSummary { Id = id, Type = MediaType.Series, Name = name },
            Videos = episodes.Select(e => new VideoInfo { Id = id + ":" + e.Season + ":" + e.Episode, Season = e.Season, Episode = e.Episode, Released = e.Released, Title = "Episode " + e.Episode }).ToList(),
        };

        private static LibraryEntry Entry(string id, MediaType type, DateTimeOffset modified, string videoId, long offsetMs, DateTimeOffset? lastWatched) => new LibraryEntry
        {
            Id = id, Name = id, Type = type, Poster = "https://images.example/" + id + ".jpg", Modified = modified, Created = modified.AddDays(-300),
            State = new LibraryState { VideoId = videoId, TimeOffsetMs = offsetMs, DurationMs = offsetMs > 0 ? 2_400_000 : 0, LastWatched = lastWatched },
        };

        private static ApiRecommendationItem Rec(string id, string type, string reason) =>
            new ApiRecommendationItem { Id = id, Type = type, Name = "Title " + id, Poster = "https://images.example/" + id + ".jpg", Reason = reason, Score = 1 };

        private static List<string> Ids(JToken row) => row["items"].Select(t => (string)t["id"]).ToList();

        private static JToken Row(JToken snapshot, string key) => snapshot["rows"].FirstOrDefault(r => (string)r["key"] == key);

        // ---------------- sync.snapshot ----------------

        [Fact]
        public async Task SnapshotFollowsTheHomeRules()
        {
            using (var rig = new Rig())
            {
                var snapshot = await rig.Api("sync.snapshot");
                Assert.False((bool)snapshot["unchanged"]);
                Assert.Equal("2026-11-18T20:00:00Z", (string)snapshot["generatedAt"]);
                Assert.Equal(new[] { "continue", "new", "your-shows", "foryou" }, snapshot["rows"].Select(r => (string)r["key"]).ToArray());
                Assert.Equal(JTokenType.Null, snapshot["nowPlaying"].Type);
                Assert.Equal("en", (string)snapshot["settings"]["uiLanguage"]);

                // Continue watching: latest activity first (the up-next show watched an hour ago, then the followed show,
                // moved up to its new episode's release), removed items and unstarted titles left out.
                var cont = Row(snapshot, "continue");
                Assert.Equal("Continue watching", (string)cont["title"]);
                Assert.Equal(new[] { UpNext, Followed }, Ids(cont));
                var upNext = cont["items"][0];
                Assert.Equal("play", (string)upNext["action"]);
                Assert.Equal("Up next", (string)upNext["badge"]);
                Assert.Equal(UpNext + ":1:2", (string)upNext["videoId"]);
                Assert.Equal(1, (int)upNext["season"]);
                Assert.Equal(2, (int)upNext["episode"]);
                Assert.Null(upNext["progress"]);
                Assert.Null(upNext["remainingMs"]);
                var resume = cont["items"][1];
                Assert.Equal("resume", (string)resume["action"]);
                Assert.Equal("New Episode", (string)resume["badge"]);
                Assert.Equal(0.25, (double)resume["progress"]);
                Assert.Equal(1_800_000, (long)resume["remainingMs"]);
                Assert.Equal("series", (string)resume["type"]);
                Assert.Equal("https://images.example/" + Followed + ".jpg", (string)resume["poster"]);
                Assert.Equal("https://episodes.metahub.space/" + Followed + "/1/2/w780.jpg", (string)resume["background"]);

                // New episodes: shows not in Continue watching (the followed one carries its label there), and the episode
                // coming this week, which the phone can only open.
                var fresh = Row(snapshot, "new");
                Assert.Equal(new[] { Coming }, Ids(fresh));
                var coming = fresh["items"][0];
                Assert.Equal("open", (string)coming["action"]);
                Assert.StartsWith("Next episode · ", (string)coming["badge"]);
                Assert.Equal(Coming + ":1:5", (string)coming["videoId"]);
                Assert.Equal("Episode 5", (string)coming["episodeTitle"]);
                Assert.Equal("2026-11-21T20:00:00Z", (string)coming["released"]);

                var yours = Row(snapshot, "your-shows");
                Assert.Equal("Your shows: new and coming up", (string)yours["title"]);
                Assert.Equal("Season 3 · Jan 14", (string)yours["items"][0]["badge"]);
                Assert.Equal("open", (string)yours["items"][0]["action"]);
                Assert.Null(yours["items"][0]["progress"]);   // absent fields are left out
                Assert.Null(yours["items"][0]["videoId"]);

                var forYou = Row(snapshot, "foryou");
                Assert.Equal("For you", (string)forYou["title"]);
                Assert.Equal(new[] { "tt3000001", "tt3000002" }, Ids(forYou));
                Assert.Equal("movie", (string)forYou["items"][0]["type"]);
                Assert.Equal("play", (string)forYou["items"][0]["action"]);

                // The hero: the followed show's new episode.
                Assert.Equal("new-episode", (string)snapshot["hero"]["reason"]);
                var hero = snapshot["hero"]["tile"];
                Assert.Equal(Followed, (string)hero["id"]);
                Assert.Equal(Followed + ":1:3", (string)hero["videoId"]);
                Assert.Equal(3, (int)hero["episode"]);
                Assert.Equal("Episode 3", (string)hero["episodeTitle"]);
                Assert.Equal("New Episode", (string)hero["badge"]);
                Assert.Equal("play", (string)hero["action"]);
            }
        }

        [Fact]
        public async Task VersionIsStableAndAnUnchangedSnapshotIsTwoFields()
        {
            using (var rig = new Rig())
            {
                var first = await rig.Api("sync.snapshot");
                await rig.Clock.AdvanceAsync(TimeSpan.FromMinutes(1));
                var second = await rig.Api("sync.snapshot");
                Assert.NotEqual((string)first["generatedAt"], (string)second["generatedAt"]);
                Assert.Equal((string)first["version"], (string)second["version"]);
                Assert.Equal(32, ((string)first["version"]).Length);

                var unchanged = (JObject)await rig.Api("sync.snapshot", new { sinceVersion = (string)first["version"] });
                Assert.Equal(new[] { "version", "unchanged" }, unchanged.Properties().Select(p => p.Name).ToArray());
                Assert.True((bool)unchanged["unchanged"]);

                var stale = await rig.Api("sync.snapshot", new { sinceVersion = "older" });
                Assert.False((bool)stale["unchanged"]);
                Assert.NotNull(stale["rows"]);
            }
        }

        [Fact]
        public async Task HeroSkipsWhatIsPlayingAndNowPlayingCarriesIt()
        {
            using (var rig = new Rig())
            {
                var before = await rig.Api("sync.snapshot");
                var played = await rig.Api("playback.play", new { query = Followed, season = 1, episode = 3, confirmed = true });
                Assert.Equal("playing", (string)played["status"]);

                var snapshot = await rig.Api("sync.snapshot");
                Assert.True((bool)snapshot["nowPlaying"]["active"]);
                Assert.Equal(Followed, (string)snapshot["nowPlaying"]["session"]["id"]);
                Assert.Equal("continue", (string)snapshot["hero"]["reason"]);
                Assert.Equal(UpNext, (string)snapshot["hero"]["tile"]["id"]);
                Assert.Equal("Continue", (string)snapshot["hero"]["tile"]["badge"]);
                Assert.NotEqual((string)before["version"], (string)snapshot["version"]);
            }
        }

        // ---------------- feedback.record ----------------

        [Fact]
        public async Task FeedbackGoesToTheTasteProfileAndHidesTheTitleEverywhere()
        {
            using (var rig = new Rig())
            {
                var notified = 0;
                rig.App.Ui.RecommendationsChanged += () => Interlocked.Increment(ref notified);
                var before = await rig.Api("sync.snapshot");

                var result = await rig.Api("feedback.record", new { titleId = "tt3000001", type = "movie", kind = "not_interested" });
                Assert.True((bool)result["recorded"]);
                Assert.Equal(1, notified);   // the TV's Home reloads its rows

                var after = await rig.Api("sync.snapshot");
                Assert.Equal(new[] { "tt3000002" }, Ids(Row(after, "foryou")));
                Assert.NotEqual((string)before["version"], (string)after["version"]);

                await rig.Api("feedback.record", new { titleId = "tt3000002", kind = "thumbs_up" });
                await rig.App.Feedback.FlushAsync();
                var log = await rig.App.Router.ExecuteAsync("recommendations.feedback.list", null, new[] { ApiScopes.Admin }, None);
                var kinds = log.Body["result"]["events"].Select(e => (string)e["kind"] + " " + (string)e["imdbId"]).ToList();
                Assert.Contains("not_interested tt3000001", kinds);
                Assert.Contains("thumbs_up tt3000002", kinds);
            }
        }

        [Fact]
        public async Task FeedbackArgumentsAreChecked()
        {
            using (var rig = new Rig())
            {
                async Task Rejected(object args, string code)
                {
                    var response = await rig.Call("feedback.record", args);
                    Assert.Equal(400, response.StatusCode);
                    Assert.Equal(code, (string)response.Body["error"]["code"]);
                }
                await Rejected(new { titleId = "Breaking Bad", kind = "thumbs_up" }, "invalid_argument");
                await Rejected(new { titleId = "tt3000001", kind = "love" }, "invalid_argument");
                await Rejected(new { titleId = "tt3000001" }, "missing_argument");
                await Rejected(new { titleId = "tt3000001", kind = "thumbs_up", type = "episode" }, "invalid_argument");
                await Rejected(new { titleId = "tt3000001", kind = "thumbs_up", extra = 1 }, "irrelevant_argument");
                var forbidden = await rig.App.Router.ExecuteAsync("feedback.record", JObject.FromObject(new { titleId = "tt3000001", kind = "thumbs_up" }),
                    new[] { ApiScopes.Playback }, None);
                Assert.Equal(403, forbidden.StatusCode);
            }
        }

        // ---------------- status.wait ----------------

        [Fact]
        public async Task StatusWaitReturnsAtOnceWaitsForAChangeAndTimesOut()
        {
            using (var rig = new Rig())
            {
                var first = await rig.Api("status.wait");
                var seq = (long)first["seq"];
                Assert.Equal(1, seq);
                Assert.False((bool)first["playback"]["active"]);
                Assert.Equal(1, (long)(await rig.Api("status.wait", new { sinceSeq = 99 }))["seq"]);   // another run's seq

                // Waiting on the current seq: playback starting wakes it with the new state.
                var wait = rig.Api("status.wait", new { sinceSeq = seq, timeoutMs = 25000 });
                await ManualClock.Settle();
                Assert.False(wait.IsCompleted);
                await rig.Api("playback.play", new { query = Followed, season = 1, episode = 3, confirmed = true });
                var woke = await wait.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True((long)woke["seq"] > seq);
                Assert.True((bool)woke["playback"]["active"]);
                Assert.Equal(Followed + ":1:3", (string)woke["playback"]["session"]["videoId"]);

                // Nothing changes: it answers at the timeout with the same seq.
                var current = rig.App.PlaybackChanges.Current;
                var idle = rig.Api("status.wait", new { sinceSeq = current, timeoutMs = 1000 });
                await ManualClock.Settle();
                Assert.False(idle.IsCompleted);
                await rig.Clock.AdvanceAsync(TimeSpan.FromSeconds(1));
                Assert.Equal(current, (long)(await idle.WaitAsync(TimeSpan.FromSeconds(5)))["seq"]);

                // A pause from the remote or another client counts.
                var paused = rig.Api("status.wait", new { sinceSeq = current, timeoutMs = 25000 });
                await rig.Api("playback.pause");
                var after = await paused.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(current + 1, (long)after["seq"]);
                Assert.Equal("PAUSED", (string)after["playback"]["session"]["state"]);
            }
        }

        [Fact]
        public async Task SteadyPlaybackThroughTheSessionKeepsSeqAndASeekMovesIt()
        {
            using (var rig = new Rig())
            {
                await rig.Api("playback.play", new { query = Followed, season = 1, episode = 3, confirmed = true });
                await rig.App.Session.PendingSubtitleWork;
                await ManualClock.Settle();
                rig.Player.DurationMs = 2_400_000;
                rig.Player.PositionMs = 10_000;
                await rig.App.Session.TickAsync();
                var seq = rig.App.PlaybackChanges.Current;
                for (var i = 0; i < 4; i++)
                {
                    await rig.Clock.AdvanceAsync(TimeSpan.FromSeconds(5));
                    rig.Player.PositionMs += 5000;
                    await rig.App.Session.TickAsync();   // the monitor tick raises a status every 5 s
                }
                Assert.Equal(seq, rig.App.PlaybackChanges.Current);
                await rig.Api("playback.seek", new { positionSeconds = 600 });
                Assert.Equal(seq + 1, rig.App.PlaybackChanges.Current);
            }
        }

        [Fact]
        public async Task StatusWaitArgumentsAreChecked()
        {
            using (var rig = new Rig())
            {
                Assert.Equal(400, (await rig.Call("status.wait", new { timeoutMs = 500 })).StatusCode);
                Assert.Equal(400, (await rig.Call("status.wait", new { timeoutMs = 30000 })).StatusCode);
                Assert.Equal(400, (await rig.Call("status.wait", new { sinceSeq = 1.5 })).StatusCode);
                Assert.Equal(400, (await rig.Call("status.wait", new { sinceSeq = -1 })).StatusCode);
                var libraryOnly = await rig.App.Router.ExecuteAsync("status.wait", null, new[] { ApiScopes.Library }, None);
                Assert.Equal(200, libraryOnly.StatusCode);
            }
        }

        // ---------------- end to end over the LAN listener ----------------

        [Fact]
        public async Task PhoneKeyDrivesTheLanListenerEndToEnd()
        {
            var phoneSecret = Enumerable.Range(100, 32).Select(i => (byte)i).ToArray();
            var agentSecret = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
            var keys = new[]
            {
                new ApiKey("agent", agentSecret, new[] { ApiScopes.Admin }),
                new ApiKey("phone-owner", phoneSecret, Phone, lan: true),
            };
            var port = FreePort();
            using (var rig = new Rig())
            using (var lan = ApiHttpServer.ForLan(rig.App.Router, keys, () => LanHello.Create(LanHello.Tizen, "0.2.0", null, null), new[] { "http://127.0.0.1:" + port + "/" }))
            using (var client = new HttpClient(new HttpClientHandler { UseProxy = false }))
            {
                lan.Start();
                var baseUrl = "http://127.0.0.1:" + port;

                var hello = JObject.Parse(await client.GetStringAsync(baseUrl + "/hello"));
                Assert.Equal("direct", (string)hello["app"]);
                Assert.Equal(1, (int)hello["apiVersion"]);

                async Task<(int Status, JObject Body)> Post(string keyId, byte[] secret, string body)
                {
                    var bytes = Encoding.UTF8.GetBytes(body);
                    var time = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
                    var nonce = Guid.NewGuid().ToString("N");
                    var message = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/api") { Content = new ByteArrayContent(bytes) };
                    message.Headers.Add(ApiHeaders.Key, keyId);
                    message.Headers.Add(ApiHeaders.Time, time);
                    message.Headers.Add(ApiHeaders.Nonce, nonce);
                    message.Headers.Add(ApiHeaders.Signature, ApiAuthenticator.Sign(secret, "POST", "/api", time, nonce, bytes));
                    using (var response = await client.SendAsync(message))
                        return ((int)response.StatusCode, JObject.Parse(await response.Content.ReadAsStringAsync()));
                }

                var snapshot = await Post("phone-owner", phoneSecret, "{\"command\":\"sync.snapshot\"}");
                Assert.Equal(200, snapshot.Status);
                Assert.Equal("new-episode", (string)snapshot.Body["result"]["hero"]["reason"]);

                var status = await Post("phone-owner", phoneSecret, "{\"command\":\"status.wait\",\"args\":{\"sinceSeq\":0}}");
                Assert.Equal(200, status.Status);
                Assert.Equal(1, (long)status.Body["result"]["seq"]);

                var feedback = await Post("phone-owner", phoneSecret, "{\"command\":\"feedback.record\",\"args\":{\"titleId\":\"tt3000002\",\"type\":\"series\",\"kind\":\"thumbs_down\"}}");
                Assert.Equal(200, feedback.Status);

                // The agent's admin key works on loopback only.
                var agent = await Post("agent", agentSecret, "{\"command\":\"status\"}");
                Assert.Equal(401, agent.Status);
                // The phone key cannot reach admin commands.
                var admin = await Post("phone-owner", phoneSecret, "{\"command\":\"dev.diagnostics\"}");
                Assert.Equal(403, admin.Status);
            }
        }

        // ---- 4.4 title.episodes ----

        [Fact]
        public async Task Episodes_list_the_season_of_the_episode_Play_means_with_watch_state()
        {
            using (var rig = new Rig())
            {
                rig.Library.Watched.Add(Followed + ":1:1");

                var result = await rig.Api("title.episodes", new { titleId = Followed });

                Assert.Equal(1, (int)result["season"]);
                Assert.Equal(new[] { 1 }, result["seasons"].Select(s => (int)s).ToArray());
                Assert.Equal(Followed + ":1:2", (string)result["primary"]["videoId"]);
                Assert.Equal(600_000, (long)result["primary"]["resumeMs"]);
                var episodes = result["episodes"].ToList();
                Assert.Equal(3, episodes.Count);
                Assert.True((bool)episodes[0]["watched"]);
                Assert.Equal(JTokenType.Null, episodes[0]["progress"].Type);
                Assert.False((bool)episodes[1]["watched"]);
                Assert.True((bool)episodes[1]["isPrimary"]);
                Assert.Equal(0.25, (double)episodes[1]["progress"]);
                Assert.Equal(1_800_000, (long)episodes[1]["remainingMs"]);
                Assert.Equal("Episode 3", (string)episodes[2]["title"]);
                Assert.True((bool)episodes[2]["isReleased"]);
            }
        }

        [Fact]
        public async Task Episodes_list_the_season_asked_for_and_put_specials_last()
        {
            using (var rig = new Rig())
            {
                var now = rig.Clock.UtcNow;
                const string id = "tt1000009";
                rig.Catalog.Metas[id] = Series(id, "Three Seasons", (0, 1, now.AddDays(-900)), (1, 1, now.AddDays(-800)), (1, 2, now.AddDays(-790)),
                    (2, 1, now.AddDays(-400)), (2, 2, now.AddDays(5)));
                var all = rig.Resolver.Streams;   // the add-ons don't have the episode dated in five days yet
                rig.Resolver.Streams = v => v == id + ":2:2" ? Array.Empty<StreamCandidate>() : all(v);

                var first = await rig.Api("title.episodes", new { titleId = id });
                Assert.Equal(new[] { 1, 2, 0 }, first["seasons"].Select(s => (int)s).ToArray());
                Assert.Equal(1, (int)first["season"]);   // not in the library: Play means the first episode

                var second = await rig.Api("title.episodes", new { titleId = id, season = 2 });
                Assert.Equal(new[] { id + ":2:1", id + ":2:2" }, second["episodes"].Select(e => (string)e["videoId"]).ToArray());
                Assert.False((bool)second["episodes"][1]["isReleased"]);

                var missing = await rig.Call("title.episodes", new { titleId = id, season = 7 });
                Assert.Equal(400, missing.StatusCode);
                Assert.Equal("invalid_argument", (string)missing.Body["error"]["code"]);
            }
        }

        [Fact]
        public async Task An_episode_the_addons_have_before_its_catalog_date_is_listed_as_out()
        {
            using (var rig = new Rig())
            {
                var now = rig.Clock.UtcNow;
                const string id = "tt1000019";
                rig.Catalog.Metas[id] = Series(id, "Dated Late", (1, 1, now.AddDays(-7)), (1, 2, now.AddDays(3)));
                var list = await rig.Api("title.episodes", new { titleId = id, season = 1 });
                Assert.True((bool)list["episodes"][1]["isReleased"]);   // sources exist although the catalog says in 3 days
            }
        }

        [Fact]
        public async Task Episodes_reject_bad_ids_and_report_a_catalog_without_the_title()
        {
            using (var rig = new Rig())
            {
                Assert.Equal(400, (await rig.Call("title.episodes", new { titleId = "breaking bad" })).StatusCode);
                var unknown = await rig.Call("title.episodes", new { titleId = "tt9999999" });
                Assert.Equal(502, unknown.StatusCode);
                Assert.Equal("upstream_unavailable", (string)unknown.Body["error"]["code"]);
            }
        }

        private static int FreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }
    }
}
