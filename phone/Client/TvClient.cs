// The signed client for the TV's LAN API (docs/phone-api.md): POST /api {command, args}, GET /api/status, and the
// unsigned GET /hello. Every failure comes back as a TvResult with a calm message, never as an exception.
using System;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Ru7100.Core.Api;

namespace Direct.Phone.Client
{
    public sealed class TvResult
    {
        public bool Ok { get; private set; }
        public JToken Result { get; private set; }
        /// The TV's error code, or the phone's own: not_paired | no_tv | unreachable | timeout | bad_response.
        public string Code { get; private set; }
        public string Message { get; private set; }
        public int HttpStatus { get; private set; }

        /// The TV did not answer at all (as opposed to answering with an error).
        public bool Unreachable => Code == "unreachable" || Code == "timeout" || Code == "no_tv";

        public static TvResult Success(JToken result, int status = 200) => new TvResult { Ok = true, Result = result, HttpStatus = status };
        public static TvResult Failure(string code, string message, int status = 0) => new TvResult { Code = code, Message = message, HttpStatus = status };
    }

    /// playback.play arguments (docs/phone-api.md, section 4).
    public sealed class PlayArgs
    {
        public string Query { get; set; }         // the title id (tt…) or text
        public string Name { get; set; }          // for messages only; not sent
        public int? Season { get; set; }
        public int? Episode { get; set; }
        public double? PositionSeconds { get; set; }  // 0 = from the start; null = the TV's resume rules
        public string Mode { get; set; }          // single | binge; null = the TV's default

        public JObject ToArgs()
        {
            var args = new JObject { ["query"] = Query, ["confirmed"] = true };
            if (Season != null && Episode != null)
            {
                args["season"] = Season.Value;
                args["episode"] = Episode.Value;
            }
            if (PositionSeconds != null) args["positionSeconds"] = PositionSeconds.Value;
            if (!string.IsNullOrEmpty(Mode)) args["mode"] = Mode;
            return args;
        }

        public static PlayArgs FromTile(Tile tile)
        {
            if (tile == null) return null;
            // "open" tiles (your shows, an episode not out yet) play the show by the TV's own rules, not that episode.
            var exact = tile.HasEpisode && tile.Action != "open";
            return new PlayArgs
            {
                Query = tile.Id,
                Name = tile.Name,
                Season = exact ? tile.Season : null,
                Episode = exact ? tile.Episode : null,
                // "play" starts that episode from the beginning; "resume" and "open" leave it to the TV's resume rules.
                PositionSeconds = tile.Action == "play" ? 0 : (double?)null,
            };
        }

        /// "Next episode": the same show, episode + 1 (the contract gives no pointer to the next one).
        public static PlayArgs NextEpisode(TvSession session)
        {
            if (session == null || !session.IsSeries || string.IsNullOrEmpty(session.Id)) return null;
            return new PlayArgs { Query = session.Id, Name = session.Name, Season = session.Season, Episode = session.Episode + 1, PositionSeconds = 0 };
        }
    }

    public sealed class TvClient : IDisposable
    {
        public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(3);
        public static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(10);
        /// playback.play resolves sources on the TV before it answers.
        public static readonly TimeSpan PlayTimeout = TimeSpan.FromSeconds(60);

        private readonly HttpClient http;
        private readonly Func<DateTimeOffset> clock;

        public TvClient(PhoneKey key, Func<DateTimeOffset> clock = null, HttpMessageHandler handler = null)
        {
            Key = key;
            this.clock = clock ?? (() => DateTimeOffset.UtcNow);
            http = new HttpClient(handler ?? new SocketsHttpHandler
            {
                ConnectTimeout = ConnectTimeout,
                UseProxy = false,
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromSeconds(30),
            }) { Timeout = Timeout.InfiniteTimeSpan };
        }

        public PhoneKey Key { get; }
        public bool HasKey => Key != null;
        /// Why a request failed (for the platform's log); never carries secrets.
        public static event Action<string> Trace;
        /// Where the TV answers; null until discovery found it.
        public TvAddress Address { get; set; }

        public void Dispose() => http.Dispose();

        // ---- unsigned ----

        /// GET /hello; null when nothing answers like a Direct TV within the timeout.
        public async Task<TvHello> HelloAsync(TvAddress address, TimeSpan timeout, CancellationToken token)
        {
            if (address == null) return null;
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                cts.CancelAfter(timeout);
                try
                {
                    using (var response = await http.GetAsync(new Uri(address.Base, "hello"), cts.Token).ConfigureAwait(false))
                    {
                        if (!response.IsSuccessStatusCode) return null;
                        var hello = TvHello.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
                        if (hello == null || !hello.IsDirect) Trace?.Invoke("hello " + address + ": not a Direct TV");
                        return hello != null && hello.IsDirect ? hello : null;
                    }
                }
                catch (Exception error) when (!(error is OperationCanceledException) || !token.IsCancellationRequested)
                {
                    if (!(error is OperationCanceledException) && timeout > TvDiscovery.ProbeTimeout)
                        Trace?.Invoke("hello " + address + ": " + error.GetType().Name + " " + error.Message);
                    return null;
                }
            }
        }

        // ---- signed ----

        public Task<TvResult> StatusAsync(CancellationToken token) => SendAsync("GET", "/api/status", null, CommandTimeout, token);

        public Task<TvResult> CommandAsync(string command, JObject args, CancellationToken token) =>
            CommandAsync(command, args, CommandTimeout, token);

        public Task<TvResult> CommandAsync(string command, JObject args, TimeSpan timeout, CancellationToken token)
        {
            var body = new JObject { ["command"] = command };
            if (args != null && args.Count > 0) body["args"] = args;
            return SendAsync("POST", "/api", Encoding.UTF8.GetBytes(body.ToString(Formatting.None)), timeout, token);
        }

        /// One long poll (section 4.1). Returns at once when sinceSeq is null or differs from the TV's seq.
        public async Task<TvResult> StatusWaitAsync(int? sinceSeq, int timeoutMs, CancellationToken token)
        {
            timeoutMs = Math.Max(1000, Math.Min(25000, timeoutMs));
            var args = new JObject { ["timeoutMs"] = timeoutMs };
            if (sinceSeq != null) args["sinceSeq"] = sinceSeq.Value;
            return await CommandAsync("status.wait", args, TimeSpan.FromMilliseconds(timeoutMs + 5000), token).ConfigureAwait(false);
        }

        public Task<TvResult> SnapshotAsync(string sinceVersion, CancellationToken token)
        {
            var args = new JObject();
            if (!string.IsNullOrEmpty(sinceVersion)) args["sinceVersion"] = sinceVersion;
            return CommandAsync("sync.snapshot", args, TimeSpan.FromSeconds(15), token);
        }

        /// A series' seasons and one season's episodes (section 4.4); season null = the season of the episode Play means.
        public Task<TvResult> EpisodesAsync(string titleId, int? season, CancellationToken token)
        {
            var args = new JObject { ["titleId"] = titleId };
            if (season != null) args["season"] = season.Value;
            return CommandAsync("title.episodes", args, TimeSpan.FromSeconds(15), token);
        }

        /// kind: thumbs_up | thumbs_down | not_interested (section 4.3).
        public Task<TvResult> FeedbackAsync(string titleId, string type, string kind, CancellationToken token) =>
            CommandAsync("feedback.record", new JObject { ["titleId"] = titleId, ["type"] = type == "movie" ? "movie" : "series", ["kind"] = kind }, token);

        public Task<TvResult> PlayAsync(PlayArgs play, CancellationToken token) => CommandAsync("playback.play", play.ToArgs(), PlayTimeout, token);
        public Task<TvResult> PauseAsync(CancellationToken token) => CommandAsync("playback.pause", null, token);
        public Task<TvResult> ResumeAsync(CancellationToken token) => CommandAsync("playback.resume", null, token);
        public Task<TvResult> StopAsync(CancellationToken token) => CommandAsync("playback.stop", null, token);
        public Task<TvResult> SeekAsync(double positionSeconds, CancellationToken token) =>
            CommandAsync("playback.seek", new JObject { ["positionSeconds"] = Math.Max(0, Math.Round(positionSeconds, 1)) }, token);
        public Task<TvResult> StopAfterCurrentAsync(bool enabled, CancellationToken token) =>
            CommandAsync("playback.stop_after_current", new JObject { ["enabled"] = enabled }, token);
        public Task<TvResult> SelectAudioAsync(int index, CancellationToken token) =>
            CommandAsync("playback.select_audio", new JObject { ["index"] = index }, token);
        public Task<TvResult> SelectSubtitleAsync(int index, CancellationToken token) =>
            CommandAsync("playback.select_subtitle", new JObject { ["index"] = index }, token);
        public Task<TvResult> LibraryAddAsync(string id, CancellationToken token) =>
            CommandAsync("library.add", new JObject { ["queryOrId"] = id }, token);

        private async Task<TvResult> SendAsync(string method, string path, byte[] body, TimeSpan timeout, CancellationToken token)
        {
            if (Key == null) return TvResult.Failure("not_paired", "This phone has no key for the TV (not paired).");
            var address = Address;
            if (address == null) return TvResult.Failure("no_tv", "The TV hasn't been found on this network yet.");
            body = body ?? new byte[0];
            // A fresh time and nonce for every attempt, signed over exactly the bytes sent.
            var signed = RequestSigner.Sign(Key, method, path, body, clock());
            using (var request = new HttpRequestMessage(new HttpMethod(method), new Uri(address.Base, path.TrimStart('/'))))
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                if (method == "POST")
                {
                    request.Content = new ByteArrayContent(body);
                    request.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json; charset=utf-8");
                }
                request.Headers.TryAddWithoutValidation(ApiHeaders.Key, signed.Key);
                request.Headers.TryAddWithoutValidation(ApiHeaders.Time, signed.Time);
                request.Headers.TryAddWithoutValidation(ApiHeaders.Nonce, signed.Nonce);
                request.Headers.TryAddWithoutValidation(ApiHeaders.Signature, signed.Signature);
                cts.CancelAfter(timeout);
                string text;
                int status;
                try
                {
                    using (var response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false))
                    {
                        status = (int)response.StatusCode;
                        text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    return TvResult.Failure("timeout", "The TV took too long to answer.");
                }
                catch (HttpRequestException error) when (error.InnerException is SocketException || error.InnerException is System.IO.IOException)
                {
                    return TvResult.Failure("unreachable", "The TV isn't answering.");
                }
                catch (Exception error)
                {
                    Trace?.Invoke(method + " " + path + ": " + error.GetType().Name + " " + error.Message);
                    return TvResult.Failure("unreachable", "The TV isn't answering.");
                }
                return ReadEnvelope(text, status);
            }
        }

        /// {"ok": true, "result": ...} or {"ok": false, "error": {"code", "message"}}.
        public static TvResult ReadEnvelope(string text, int status)
        {
            JObject root;
            try { root = ApiJson.Parse(text ?? "") as JObject; }
            catch (Exception) { root = null; }
            if (root == null) return TvResult.Failure("bad_response", "The TV sent an answer the phone can't read.", status);
            if (TvPlayback.Bool(root["ok"])) return TvResult.Success(root["result"], status);
            var error = root["error"] as JObject;
            var code = TvPlayback.Text(error?["code"]) ?? (status == 401 ? "unauthorized" : "error");
            var message = TvPlayback.Text(error?["message"]) ?? "The TV couldn't do that.";
            if (code == "unauthorized") message = "The TV didn't accept this phone's key.";
            return TvResult.Failure(code, message, status);
        }
    }
}
