#!/usr/bin/env python3
"""A fake Direct TV for developing the phone app (contract: docs/phone-api.md). Python 3 standard library only.

It answers the LAN API (unsigned GET /hello; signed GET /api/status and POST /api with status.wait, sync.snapshot,
feedback.record, title.episodes, the playback commands and library.add/remove), checks every signature exactly like the TV
(core/Api/ApiAuth.cs: HMAC-SHA256, a 60 s window, each nonce once, lan keys only), and imitates Samsung's own TV API
on port 8001 and Wake-on-LAN on UDP, so Play on TV can be walked through from "TV off" to "Playing". UDP 9 and 7 are
privileged on macOS; without them (no sudo) the first knock on port 8001 while the TV is off wakes it instead.

    python3 phone/tools/stub-tv/stub_tv.py --keys /path/to/keys.json [--state playing]

The Android emulator reaches it at 10.0.2.2 (enter that address in the phone's TV sheet). Bind stays on 127.0.0.1.
Unsigned control endpoints for tests (curl from the Mac):

    curl -s localhost:45552/_stub/state -d '{"tv": "off"}'             # TV off: nothing answers until a magic packet
    curl -s localhost:45552/_stub/state -d '{"playback": "paused"}'    # what the TV remote would do
    curl -s localhost:45552/_stub/state -d '{"playback": "idle"}'      # playback ended
    curl -s localhost:45552/_stub/next                                 # the TV moved on to the next episode
    curl -s localhost:45552/_stub/log                                  # the last signed commands the stub received
"""
import argparse, base64, hashlib, hmac, json, re, socket, sys, threading, time
from datetime import datetime, timedelta, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

APP_ID = "org.dudi.ru7100probe"
STUB_MAC = "02:00:00:00:00:01"   # a locally administered placeholder, never a real device's
NONCE = re.compile(r"^[A-Za-z0-9_-]{16,64}$")
WINDOW = 60

# Allowed argument names per command, as core/Api/ApiRouter.cs registers them (unknown ones are rejected the same way).
COMMANDS = {
    "status": ["scope"],
    "status.wait": ["sinceSeq", "timeoutMs"],
    "sync.snapshot": ["sinceVersion"],
    "feedback.record": ["titleId", "type", "kind"],
    "title.episodes": ["titleId", "season"],
    "playback.play": ["query", "season", "episode", "confirmed", "mode", "quality", "maxSizeGb", "positionSeconds"],
    "playback.pause": [], "playback.resume": [], "playback.stop": [],
    "playback.seek": ["positionSeconds"],
    "playback.enable_binge": [], "playback.disable_binge": [],
    "playback.stop_after_current": ["enabled"],
    "playback.select_audio": ["index"], "playback.select_subtitle": ["index"],
    "playback.subtitle_size": ["size"], "playback.subtitle_offset": ["offsetMs"],
    "library.add": ["queryOrId"], "library.remove": ["queryOrId"],
}


def img(kind, imdb):
    return "https://images.metahub.space/%s/medium/%s/img" % (kind, imdb)


def episode_still(imdb, season, episode):
    return "https://episodes.metahub.space/%s/%d/%d/w780.jpg" % (imdb, season, episode)


def tile(imdb, name, kind="series", season=None, episode=None, **extra):
    t = {"id": imdb, "type": kind, "name": name, "poster": img("poster", imdb), "background": img("background", imdb),
         "logo": img("logo", imdb)}
    if season is not None:
        t.update({"videoId": "%s:%d:%d" % (imdb, season, episode), "season": season, "episode": episode})
    t.update(extra)
    return t


def day(offset):
    return (datetime.now().date() + timedelta(days=offset)).isoformat()


TITLES = {
    "tt14688458": ("Silo", 2940000), "tt11280740": ("Severance", 3060000), "tt0903747": ("Breaking Bad", 2820000),
    "tt5753856": ("Dark", 3180000), "tt5875444": ("Slow Horses", 2880000), "tt22202452": ("Pluribus", 3000000),
    "tt0804484": ("Foundation", 3300000), "tt15677150": ("Shrinking", 1800000), "tt10986410": ("Ted Lasso", 2100000),
    "tt14452776": ("The Bear", 1800000), "tt0386676": ("The Office", 1320000),
}


def home_rows():
    return [
        {"key": "continue", "title": "Continue watching", "items": [
            tile("tt14688458", "Silo", season=2, episode=3, progress=0.36, remainingMs=1870000, action="resume"),
            tile("tt0903747", "Breaking Bad", season=2, episode=4, episodeTitle="Down", progress=0.55, remainingMs=1260000, action="resume"),
            tile("tt5753856", "Dark", season=1, episode=2, progress=0.12, remainingMs=2640000, action="resume"),
        ]},
        {"key": "new", "title": "New episodes of your shows", "items": [
            tile("tt5875444", "Slow Horses", season=5, episode=3, badge="New Episode", released=day(-1), action="play"),
            tile("tt22202452", "Pluribus", season=2, episode=1, badge="New Season", released=day(-5), action="play"),
            tile("tt11280740", "Severance", season=2, episode=4, episodeTitle="Woe's Hollow", badge="New Episode", released=day(0), action="play"),
        ]},
        {"key": "your-shows", "title": "Your shows: new and coming up", "items": [
            tile("tt0804484", "Foundation", season=3, episode=8, action="open"),
            tile("tt11280740", "Severance", season=2, episode=5, action="open"),
        ]},
        {"key": "foryou", "title": "For you", "items": [
            tile("tt15677150", "Shrinking", action="play"), tile("tt10986410", "Ted Lasso", action="play"),
            tile("tt14452776", "The Bear", action="play"), tile("tt0386676", "The Office", action="play"),
        ]},
    ]


# title.episodes: seasons x episodes per series, and where the viewer is (season, episode, progress); the rest is made up.
SEASONS = {"tt14688458": (2, 10), "tt11280740": (2, 10), "tt0903747": (5, 8), "tt5753856": (3, 8), "tt5875444": (5, 6),
           "tt22202452": (2, 9), "tt0804484": (3, 10), "tt15677150": (2, 10), "tt10986410": (3, 12), "tt14452776": (3, 10),
           "tt0386676": (9, 22)}
WATCHING = {"tt14688458": (2, 3, 0.36), "tt0903747": (2, 4, 0.55), "tt5753856": (1, 2, 0.12)}
OVERVIEWS = ["Old loyalties are tested when a stranger arrives with news.", "A plan goes sideways and someone has to pay for it.",
             "Secrets surface at the worst possible moment.", "An unexpected ally changes the odds.",
             "Nothing is quite what it seemed a week ago."]


class StubError(Exception):
    def __init__(self, status, code, message):
        super().__init__(message)
        self.status, self.code = status, code


def episodes_for(imdb, season):
    count, per = SEASONS[imdb]
    seasons = list(range(1, count + 1))
    where = WATCHING.get(imdb)
    primary = (where[0], where[1]) if where else (1, 1)
    if season is None:
        season = primary[0]
    if season not in seasons:
        raise ValueError("Season %s has no episodes; seasons: %s" % (season, ", ".join(map(str, seasons))))
    duration = TITLES[imdb][1]
    eps = []
    for e in range(1, per + 1):
        current = where is not None and (season, e) == (where[0], where[1])
        watched = where is not None and (season, e) < (where[0], where[1])
        released = day(-400 + (season - 1) * 80 + e * 7) if (season, e) != (count, per) else day(4)
        eps.append({
            "videoId": "%s:%d:%d" % (imdb, season, e), "season": season, "episode": e, "title": "Episode %d" % e,
            "released": released + "T00:00:00Z", "isReleased": released <= day(0),
            "overview": OVERVIEWS[(season * 7 + e) % len(OVERVIEWS)],
            "thumbnail": "https://episodes.metahub.space/%s/%d/%d/w780.jpg" % (imdb, season, e),
            "watched": watched, "progress": where[2] if current else None,
            "remainingMs": int(duration * (1 - where[2])) if current else None, "isPrimary": (season, e) == primary,
        })
    ref = {"videoId": "%s:%d:%d" % (imdb, primary[0], primary[1]), "season": primary[0], "episode": primary[1],
           "resumeMs": int(duration * where[2]) if where else None}
    return {"id": imdb, "name": TITLES[imdb][0], "seasons": seasons, "season": season, "primary": ref, "episodes": eps}


HERO_RULES = [
    ("new-episode", tile("tt11280740", "Severance", season=2, episode=4, episodeTitle="Woe's Hollow", badge="New Episode", released=day(0), action="play")),
    ("continue", tile("tt0903747", "Breaking Bad", season=2, episode=4, episodeTitle="Down", badge="Continue", progress=0.55, remainingMs=1260000, action="resume")),
    ("for-you", tile("tt15677150", "Shrinking", badge="For you", action="play")),
]


class Tv:
    def __init__(self, args):
        self.args = args
        self.lock = threading.Condition()
        self.seq = 1
        self.tv_on = True
        self.app_running = True
        self.session = None
        self.last_session = None
        self.anchor_pos = 0
        self.anchor_time = time.time()
        self.nonces = {}
        self.log = []
        self.library = set()
        self.wol_listening = False
        self.waking = False
        if args.state == "off":
            self.tv_on = self.app_running = False
        elif args.state == "closed":
            self.app_running = False
        elif args.state in ("playing", "paused"):
            self.start("tt14688458", 2, 3, 1070000, "PLAYING" if args.state == "playing" else "PAUSED", bump=False)

    def wake(self):
        with self.lock:
            self.waking = False
            if not self.tv_on:
                self.tv_on = True
                print("  the TV is on (Direct not running)", flush=True)

    # ---- playback model ----
    def position(self):
        if not self.session:
            return 0
        pos = self.anchor_pos
        if self.session["state"] == "PLAYING":
            pos += int((time.time() - self.anchor_time) * 1000)
        return max(0, min(pos, self.session["durationMs"]))

    def anchor(self, pos=None):
        self.anchor_pos = self.position() if pos is None else pos
        self.anchor_time = time.time()

    def bump(self, why):
        self.seq += 1
        print("  seq %d (%s)" % (self.seq, why), flush=True)
        self.lock.notify_all()

    def start(self, imdb, season, episode, position, state="BUFFERING", bump=True):
        name, duration = TITLES.get(imdb, (imdb, 2700000))
        if self.session:
            self.end("replaced", bump=False)
        self.session = {
            "id": imdb, "name": name, "videoId": "%s:%s:%s" % (imdb, season, episode) if season is not None else imdb,
            "season": season, "episode": episode, "mode": "binge", "stopAfterCurrent": False, "state": state,
            "startedAt": datetime.now(timezone.utc).isoformat(), "endedAt": None, "endReason": None,
            "positionMs": position, "durationMs": duration, "markedWatched": False, "quality": "1080p", "maxSizeGb": None,
            "stream": None,
            "audioTracks": [{"index": 0, "language": "en", "label": "English"}, {"index": 1, "language": "es", "label": "Spanish"}],
            "subtitleTracks": [{"index": 0, "language": "en", "label": "English"}, {"index": 1, "language": "fr", "label": "French"}],
            "selectedAudio": 0, "selectedSubtitle": 0, "subtitleSize": 40, "subtitleOffsetMs": 0, "subtitleSync": None,
            "historyError": None, "traktError": None, "recovery": {"switches": 0, "lastError": None},
        }
        self.anchor(position)
        if bump:
            self.bump("start %s" % name)

    def end(self, reason, bump=True):
        if not self.session:
            return
        self.anchor()
        ended = dict(self.session, state="STOPPED", positionMs=self.anchor_pos,
                     endedAt=datetime.now(timezone.utc).isoformat(), endReason=reason)
        self.last_session, self.session = ended, None
        if bump:
            self.bump("end " + reason)

    def set_state(self, state):
        if self.session and self.session["state"] != state:
            self.anchor()
            self.session["state"] = state
            self.bump(state.lower())

    def playback(self):
        session = None
        if self.session:
            session = dict(self.session, positionMs=self.position())
        return {"active": session is not None, "session": session, "lastSession": self.last_session, "queue": None}

    def control(self, action):
        s = self.playback()["session"]
        return {"ok": True, "action": action, "state": s["state"] if s else "IDLE", "positionMs": s["positionMs"] if s else 0,
                "durationMs": s["durationMs"] if s else 0, "mode": s["mode"] if s else None, "session": s}

    def snapshot(self):
        playing = self.session["id"] if self.session else None
        hero = next(({"tile": t, "reason": r} for r, t in HERO_RULES if t["id"] != playing), None)
        body = {"hero": hero, "rows": home_rows(), "settings": {"uiLanguage": "en"}}
        version = hashlib.sha256(json.dumps(body, sort_keys=True).encode()).hexdigest()[:16]
        return version, body


class Api(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    tv = None
    keys = {}

    def log_message(self, fmt, *a):
        pass

    def send_json(self, status, obj):
        data = json.dumps(obj, separators=(",", ":")).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(data)))
        self.send_header("Connection", "close")
        self.end_headers()
        self.wfile.write(data)
        self.close_connection = True

    def fail(self, status, code, message):
        self.send_json(status, {"ok": False, "error": {"code": code, "message": message}})

    def drop(self):
        """What a switched-off TV does: nothing. The connection just closes."""
        self.close_connection = True
        try:
            self.connection.shutdown(socket.SHUT_RDWR)
        except OSError:
            pass

    def body(self):
        n = int(self.headers.get("Content-Length") or 0)
        return self.rfile.read(n) if n else b""

    def do_GET(self):
        self.route("GET")

    def do_POST(self):
        self.route("POST")

    def do_PUT(self):
        self.route("PUT")

    def route(self, method):
        path = self.path.split("?")[0]
        body = self.body()
        if path.startswith("/_stub/"):
            return self.stub_control(path, body)
        tv = self.tv
        with tv.lock:
            up = tv.tv_on and tv.app_running
        if not up:
            return self.drop()
        if method == "GET" and path == "/hello":
            # Like Tizen: no name of its own ("TV"; the phone reads Samsung's device.name) and no MAC.
            return self.send_json(200, {"app": "direct", "apiVersion": 1, "version": None, "platform": "tizen",
                                        "name": "TV", "mac": None})
        is_cmd = method == "POST" and path == "/api"
        is_status = method == "GET" and path == "/api/status"
        if not (is_cmd or is_status):
            return self.fail(404, "not_found", "Use POST /api or GET /api/status")
        why = self.check_signature(method, path, body)
        if why:
            print("! auth rejected: %s key=%s" % (why, self.headers.get("X-Ru7100-Key")), flush=True)
            return self.fail(401, "unauthorized", "Missing, stale, replayed or invalid request signature")
        if is_status:
            if body:
                return self.fail(400, "invalid_request", "GET /api/status takes no body")
            return self.run_command("status", {})
        try:
            req = json.loads(body.decode("utf-8"))
        except Exception:
            return self.fail(400, "invalid_request", "Body must be a JSON object {command, args}")
        if not isinstance(req, dict) or not isinstance(req.get("command"), str):
            return self.fail(400, "invalid_request", "command must be a string")
        extra = [k for k in req if k not in ("command", "args")]
        if extra:
            return self.fail(400, "invalid_request", "Unexpected field: " + ", ".join(extra))
        args = req.get("args") or {}
        if not isinstance(args, dict):
            return self.fail(400, "invalid_request", "args must be an object")
        self.run_command(req["command"], args)

    def check_signature(self, method, path, body):
        key_id = self.headers.get("X-Ru7100-Key")
        stamp = self.headers.get("X-Ru7100-Time") or ""
        nonce = self.headers.get("X-Ru7100-Nonce") or ""
        signature = self.headers.get("X-Ru7100-Signature") or ""
        if not key_id or not stamp.isdigit() or not NONCE.match(nonce) or not signature:
            return "missing_headers"
        secret = self.keys.get(key_id)
        if secret is None:
            return "unknown_key"
        now = int(time.time())
        if abs(int(stamp) - now) > WINDOW:
            return "stale"
        message = "\n".join([method, path, stamp, nonce, hashlib.sha256(body).hexdigest()]).encode()
        expected = base64.b64encode(hmac.new(secret, message, hashlib.sha256).digest()).decode()
        if not hmac.compare_digest(expected, signature):
            return "bad_signature"
        tv = self.tv
        with tv.lock:
            cache = key_id + "\n" + nonce
            if cache in tv.nonces:
                return "replay"
            tv.nonces = {k: v for k, v in tv.nonces.items() if v >= now - WINDOW}
            tv.nonces[cache] = int(stamp)
        return None

    def run_command(self, name, args):
        if name not in COMMANDS:
            return self.fail(404, "unknown_command", "Unknown command: " + name)
        extra = [k for k in args if k not in COMMANDS[name]]
        if extra:
            return self.fail(400, "irrelevant_argument", "Unexpected argument%s: %s" % ("" if len(extra) == 1 else "s", ", ".join(extra)))
        tv = self.tv
        if name != "status.wait":
            tv.log.append({"at": datetime.now().strftime("%H:%M:%S"), "command": name, "args": args})
            tv.log = tv.log[-50:]
            print("%s %s %s" % (datetime.now().strftime("%H:%M:%S"), name, json.dumps(args) if args else ""), flush=True)
        try:
            result = getattr(self, "cmd_" + name.replace(".", "_"))(args)
        except ValueError as e:
            return self.fail(400, "invalid_argument", str(e))
        except StubError as e:
            return self.fail(e.status, e.code, str(e))
        self.send_json(200, {"ok": True, "result": result})

    # ---- commands ----
    def cmd_status(self, a):
        with self.tv.lock:
            return {"api": {"version": "1", "commands": sorted(COMMANDS)}, "playback": self.tv.playback(), "account": {"authenticated": True}}

    def cmd_status_wait(self, a):
        tv = self.tv
        timeout = max(1000, min(25000, int(a.get("timeoutMs", 20000)))) / 1000.0
        since = a.get("sinceSeq")
        with tv.lock:
            if since is not None and since == tv.seq:
                tv.lock.wait_for(lambda: tv.seq != since, timeout)
            return {"seq": tv.seq, "playback": tv.playback()}

    def cmd_sync_snapshot(self, a):
        with self.tv.lock:
            version, body = self.tv.snapshot()
            if a.get("sinceVersion") == version:
                return {"version": version, "unchanged": True}
            out = {"version": version, "unchanged": False, "generatedAt": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")}
            out.update(body)
            out["nowPlaying"] = self.tv.playback() if self.tv.session else None
            return out

    def cmd_feedback_record(self, a):
        if a.get("kind") not in ("thumbs_up", "thumbs_down", "not_interested"):
            raise ValueError("kind must be thumbs_up, thumbs_down or not_interested")
        return {"recorded": True}

    def cmd_title_episodes(self, a):
        imdb = a.get("titleId")
        if not imdb or not re.match(r"^tt\d{5,10}$", imdb):
            raise ValueError("titleId must be an IMDb id like tt0903747")
        if imdb not in SEASONS:
            raise StubError(502, "upstream_unavailable", "The catalog has no episodes for " + imdb)
        season = a.get("season")
        return episodes_for(imdb, int(season) if season is not None else None)

    def cmd_playback_play(self, a):
        tv = self.tv
        query = a.get("query")
        if not query:
            raise ValueError("query is required")
        season, episode = a.get("season"), a.get("episode")
        if (season is None) != (episode is None):
            raise ValueError("Both season and episode are required")
        with tv.lock:
            imdb = query if query in TITLES else next((k for k, v in TITLES.items() if v[0].lower() == str(query).lower()), "tt14688458")
            if season is None and imdb != "tt15677150":
                season, episode = 1, 1
            position = int(float(a.get("positionSeconds") or 0) * 1000)
            if a.get("positionSeconds") is None:
                position = 600000   # the TV's resume rules would pick the saved spot
            tv.start(imdb, season, episode, position)
            session = tv.playback()["session"]
        threading.Timer(self.server.args.start_delay, self.started, args=(session["videoId"],)).start()
        return {"status": "starting", "series": session["name"], "video": {"id": session["videoId"], "season": season, "episode": episode},
                "resumeMs": position, "mode": a.get("mode", "single"), "state": "BUFFERING", "session": session}

    def started(self, video_id):
        tv = self.tv
        with tv.lock:
            if tv.session and tv.session["videoId"] == video_id and tv.session["state"] == "BUFFERING":
                tv.set_state("PLAYING")

    def cmd_playback_pause(self, a):
        with self.tv.lock:
            self.tv.set_state("PAUSED")
            return self.tv.control("pause")

    def cmd_playback_resume(self, a):
        with self.tv.lock:
            self.tv.set_state("PLAYING")
            return self.tv.control("resume")

    def cmd_playback_stop(self, a):
        with self.tv.lock:
            self.tv.end("stopped")
            return self.tv.control("stop")

    def cmd_playback_seek(self, a):
        if a.get("positionSeconds") is None:
            raise ValueError("positionSeconds is required")
        with self.tv.lock:
            if self.tv.session:
                self.tv.anchor(int(float(a["positionSeconds"]) * 1000))
                self.tv.bump("seek")
            return self.tv.control("seek")

    def flag(self, key, value, action):
        with self.tv.lock:
            if self.tv.session:
                self.tv.session[key] = value
                self.tv.bump(action)
            return self.tv.control(action)

    def cmd_playback_enable_binge(self, a):
        return self.flag("mode", "binge", "enable_binge")

    def cmd_playback_disable_binge(self, a):
        return self.flag("mode", "single", "disable_binge")

    def cmd_playback_stop_after_current(self, a):
        return self.flag("stopAfterCurrent", bool(a.get("enabled", True)), "stop_after_current")

    def cmd_playback_select_audio(self, a):
        return self.flag("selectedAudio", int(a["index"]), "select_audio")

    def cmd_playback_select_subtitle(self, a):
        return self.flag("selectedSubtitle", int(a["index"]), "select_subtitle")

    def cmd_playback_subtitle_size(self, a):
        return self.flag("subtitleSize", int(a["size"]), "subtitle_size")

    def cmd_playback_subtitle_offset(self, a):
        return self.flag("subtitleOffsetMs", int(a["offsetMs"]), "subtitle_offset")

    def cmd_library_add(self, a):
        self.tv.library.add(a.get("queryOrId"))
        return {"ok": True, "action": "add", "id": a.get("queryOrId")}

    def cmd_library_remove(self, a):
        self.tv.library.discard(a.get("queryOrId"))
        return {"ok": True, "action": "remove", "id": a.get("queryOrId")}

    # ---- test control (unsigned) ----
    def stub_control(self, path, body):
        tv = self.tv
        if path == "/_stub/log":
            return self.send_json(200, {"log": tv.log, "seq": tv.seq})
        try:
            req = json.loads(body.decode() or "{}")
        except Exception:
            req = {}
        with tv.lock:
            if path == "/_stub/next" and tv.session:
                s = tv.session
                tv.start(s["id"], s["season"], (s["episode"] or 0) + 1, 0, "PLAYING")
            elif path == "/_stub/state":
                if req.get("tv") == "off":
                    tv.end("tv off", bump=False)
                    tv.tv_on = tv.app_running = False
                    tv.bump("tv off")
                elif req.get("tv") == "on":
                    tv.tv_on = True
                if req.get("app") in ("running", "closed"):
                    tv.app_running = req["app"] == "running" and tv.tv_on
                p = req.get("playback")
                if p == "playing" and not tv.session:
                    tv.start("tt14688458", 2, 3, 1070000, "PLAYING")
                elif p in ("playing", "paused", "buffering"):
                    tv.set_state(p.upper())
                elif p in ("idle", "stopped"):
                    tv.end("ended")
                if "positionMs" in req and tv.session:
                    tv.anchor(int(req["positionMs"]))
                    tv.bump("seek")
            state = {"tv": tv.tv_on, "app": tv.app_running, "seq": tv.seq, "playback": tv.playback()}
        self.send_json(200, state)


class Samsung(BaseHTTPRequestHandler):
    """Samsung's TV API on port 8001: the device answer, and opening an app."""
    protocol_version = "HTTP/1.1"
    tv = None

    def log_message(self, fmt, *a):
        pass

    def answer(self, status, obj):
        data = json.dumps(obj).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.send_header("Connection", "close")
        self.end_headers()
        self.wfile.write(data)
        self.close_connection = True

    def handle_any(self, method):
        n = int(self.headers.get("Content-Length") or 0)
        if n:
            self.rfile.read(n)
        tv = self.tv
        with tv.lock:
            on = tv.tv_on
            if not on and not tv.wol_listening and not tv.waking:
                # The phone's real magic packet can't reach a stub that may not bind UDP 9/7 (privileged on macOS), so
                # the first knock on port 8001 while off stands in for it.
                tv.waking = True
                print("%s knock on 8001 while off: waking in %.0f s (stand-in for Wake-on-LAN)" % (datetime.now().strftime("%H:%M:%S"), self.server.args.wake_delay), flush=True)
                threading.Timer(self.server.args.wake_delay, tv.wake).start()
        if not on:
            self.close_connection = True
            try:
                self.connection.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass
            return
        path = self.path.split("?")[0]
        if method == "GET" and path == "/api/v2/":
            name = "[TV] " + self.server.args.name
            return self.answer(200, {"device": {"wifiMac": STUB_MAC, "PowerState": "on", "modelName": "STUB", "name": name},
                                     "name": name, "type": "Samsung SmartTV", "version": "2.0.25"})
        if path == "/api/v2/applications/" + APP_ID and method in ("POST", "PUT"):
            print("%s samsung: open %s (%s)" % (datetime.now().strftime("%H:%M:%S"), APP_ID, method), flush=True)
            threading.Timer(self.server.args.open_delay, self.opened).start()
            return self.answer(200, True)
        self.answer(404, {"error": "not found"})

    def opened(self):
        with self.tv.lock:
            self.tv.app_running = True
            print("  Direct is running", flush=True)

    def do_GET(self):
        self.handle_any("GET")

    def do_POST(self):
        self.handle_any("POST")

    def do_PUT(self):
        self.handle_any("PUT")


def wol_listener(tv, args):
    mac = bytes.fromhex(STUB_MAC.replace(":", ""))
    want = b"\xff" * 6 + mac * 16
    sock = None
    for port in dict.fromkeys([args.wol_port, 9, 7]):
        try:
            sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
            sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            sock.bind((args.bind, port))
            break
        except OSError as e:
            print("! Wake-on-LAN: can't listen on UDP %d (%s)" % (port, e), flush=True)
            sock = None
    if sock is None:
        print("! Wake-on-LAN: no UDP port; the first knock on the Samsung port while off wakes the stub instead", flush=True)
        return
    tv.wol_listening = True
    print("Wake-on-LAN: listening on UDP %s:%d" % (args.bind, sock.getsockname()[1]), flush=True)
    while True:
        data, peer = sock.recvfrom(2048)
        if want in data:
            print("%s magic packet from %s" % (datetime.now().strftime("%H:%M:%S"), peer[0]), flush=True)
            threading.Timer(args.wake_delay, tv.wake).start()


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--keys", required=True, help="key file {\"keys\": [{\"id\", \"secret\", \"scopes\", \"lan\": true}]}")
    p.add_argument("--bind", default="127.0.0.1")
    p.add_argument("--port", type=int, default=45552)
    p.add_argument("--samsung-port", type=int, default=8001)
    p.add_argument("--wol-port", type=int, default=9)
    p.add_argument("--name", default="Living room TV")
    p.add_argument("--state", choices=["playing", "paused", "idle", "closed", "off"], default="playing")
    p.add_argument("--wake-delay", type=float, default=3.0)
    p.add_argument("--no-episodes", action="store_true", help="act like a TV without title.episodes (not reinstalled yet)")
    p.add_argument("--open-delay", type=float, default=3.0)
    p.add_argument("--start-delay", type=float, default=3.0)
    args = p.parse_args()
    if args.no_episodes:
        COMMANDS.pop("title.episodes")

    with open(args.keys) as fh:
        entries = json.load(fh).get("keys", [])
    keys = {k["id"]: base64.b64decode(k["secret"]) for k in entries if k.get("lan") is True and "admin" not in k.get("scopes", [])}
    if not keys:
        sys.exit("no usable key: the file needs an entry with \"lan\": true (and no admin scope)")

    tv = Tv(args)
    Api.tv, Api.keys, Samsung.tv = tv, keys, tv
    api = ThreadingHTTPServer((args.bind, args.port), Api)
    api.args = args
    api.daemon_threads = True
    samsung = ThreadingHTTPServer((args.bind, args.samsung_port), Samsung)
    samsung.args = args
    samsung.daemon_threads = True
    threading.Thread(target=samsung.serve_forever, daemon=True).start()
    threading.Thread(target=wol_listener, args=(tv, args), daemon=True).start()
    print("stub TV: LAN API on %s:%d, Samsung API on :%d, keys: %s, state: %s"
          % (args.bind, args.port, args.samsung_port, ", ".join(keys), args.state), flush=True)
    try:
        api.serve_forever()
    except KeyboardInterrupt:
        pass


if __name__ == "__main__":
    main()
