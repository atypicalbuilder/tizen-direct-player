# Phone ↔ TV contract (v1)

Status: contract for milestone 1, 2026-11-28. Plan and product rules: `docs/phone-companion.md`.

The phone companion talks to the TV app (Tizen first, Android TV the same) over the home network. Media never
passes through the phone. This document fixes the wire format, so the TV side and the phone side can be built at
the same time. If either side needs a change, edit this document first, then both sides.

## 1. Transport

| | |
|---|---|
| Agent API (unchanged) | `http://127.0.0.1:45551/` on the TV, reached from the Mac through `sdb`; all scopes |
| **LAN API (new)** | `http://0.0.0.0:45552/` on the TV; phone keys only (see 2) |
| Requests | `POST /api` with body `{"command": "<name>", "args": {...}}`, and `GET /api/status`: the same router, envelope and signing as the agent API (`core/Api/ApiHttpServer.cs`, `ApiRouter`) |
| Responses | `{"ok": true, "result": ...}` or `{"ok": false, "error": {"code": "...", "message": "..."}}`, with the HTTP status as today |
| Unsigned | `GET /hello` on the LAN API only (see 3); everything else is signed |

The LAN listener is a second `ApiHttpServer` (its own `MiniHttpServer`, its own connection limit), built from
`MiniHttpServer.FromPrefix("http://+:45552/")` by `ApiHttpServer.ForLan`. Never `HttpListener` (see `AGENTS.md`). The
TV opens it only when its embedded key file has at least one `lan` key, so public builds keep port 45552 closed.

## 2. Keys and signing

- **Signing is unchanged** (`core/Api/ApiAuth.cs`):
  - headers `X-Ru7100-Key`, `X-Ru7100-Time` (unix seconds), `X-Ru7100-Nonce`, `X-Ru7100-Signature`;
  - `signature = base64(HMAC-SHA256(secret, METHOD \n PATH \n TIME \n NONCE \n hex(sha256(body))))`; the phone
    uses `ApiAuthenticator.Sign` from `core/`;
  - window ±60 s, and each nonce is accepted once.
- **The key file gains one optional field:**
  `{"keys": [{"id": "phone-owner", "secret": "<base64, ≥32 bytes>", "scopes": ["playback", "library"], "lan": true}]}`.
  - `ApiKey.Lan` defaults to false.
  - The LAN listener accepts only keys with `lan: true`.
  - A `lan` key that lists `admin` is rejected when the file is parsed.
  - The loopback listener keeps accepting every key, as today.
- **The owner's built-in key** (no pairing, see `docs/phone-companion.md`):
  - `scripts/phone-key.sh` adds a `phone-owner` entry with `lan: true` and a fresh 32-byte secret to the untracked
    `artifacts/ru7100-api-keys.json` (mode 600), unless one exists. It finds `artifacts/` as `scripts/tv-dev.sh`
    does (`RU7100_ARTIFACTS`, else the main checkout's), keeps the other keys, prints no secret, and stops when the
    key file does not exist yet (the TV build scripts create it with the agent keys).
  - The TV package already embeds that file (`scripts/package-probe.sh`, `-p:ApiKeysPath`).
  - The phone build embeds the same entry: its id and secret only, through `-p:PhoneKeyPath`. A build without it has
    no key and shows "Not paired".
- **Public builds** carry no key. QR pairing (later, optional) will mint `phone-<random>` keys on the TV. It is not
  in v1.

## 3. Discovery: `GET /hello` (LAN API, unsigned)

The answer must be cheap and reveal nothing private:

```json
{"app": "direct", "apiVersion": 1, "version": "0.2.0", "platform": "tizen", "name": "Living room TV", "mac": "AA:BB:CC:00:11:22"}
```

- `platform` is `tizen` or `android`.
- `version` is the installed package's version, or null when it cannot be read.
- `name` is the TV's own name when the platform gives one, else "TV". Tizen needs a platform-level privilege for the
  device name, so the Samsung answers "TV"; the phone can take `device.name` from Samsung's 8001 answer instead.
  Android TV gives the name from its settings.
- `mac` is always present and may be null when the platform doesn't expose it. Tizen reports the MAC of the interface
  that carries the LAN (read through .NET's `NetworkInterface`; not yet checked on the RU7100); Android hides it from
  apps, so it is null there. The phone also reads it from Samsung's `GET http://<tv>:8001/api/v2/`
  (`device.wifiMac`).
- The phone looks for the TV in this order:
  1. the cached address;
  2. probing every host of its own /24 subnet on port 45552 with a 400 ms timeout, up to 64 at once;
  3. a manually entered address (Settings; also used for the emulator).
- An answer with `app == "direct"` and `apiVersion == 1` is the TV.

## 4. Commands the phone uses

The phone key's scopes are `playback` and `library`.

**Existing commands, unchanged:**
- `status` (`GET /api/status`);
- `playback.play` (`query`, `season`, `episode`, `confirmed: true`, `mode`, `positionSeconds`);
- `playback.pause`, `playback.resume`, `playback.stop`, `playback.seek` (`positionSeconds`);
- `playback.enable_binge`, `playback.disable_binge`, `playback.stop_after_current` (`enabled`);
- `playback.select_audio`, `playback.select_subtitle`, `playback.subtitle_size`, `playback.subtitle_offset`;
- `queue.start`, `queue.status`, `queue.skip`, `queue.clear`;
- `library.list`, `library.search`, `library.new_episodes`, `library.add`, `library.remove`,
  `library.mark_watched`, `library.set_notifications`.

"Next episode" is `playback.play` with the next `season`/`episode`, taken from the snapshot's `nowPlaying`.
`positionSeconds: 0` means from the start.

### 4.1 `status.wait` (new; scope playback or library)

A long poll that drives the now-playing notification and the TV bar without the phone polling.

- **Args:** `{"sinceSeq": <int >= 0, optional>, "timeoutMs": <int, default 20000, 1000-25000>}`.
- **Result:** `{"seq": <int>, "playback": <the same object as status.playback>}`.
- **Behaviour:**
  - it returns at once when `sinceSeq` is missing or differs from the current `seq`;
  - otherwise it waits until `seq` changes or the timeout passes, and then returns the current state.
- **`seq` starts at 1 per app run** and increases by 1 on each of these:
  - a session starts or ends;
  - a player state change (playing, paused, buffering, ended, error);
  - a change of video or episode;
  - a seek (a position jump of more than 5 s): the position is more than 5 s away from where steady playback since
    the last status would have put it, so a stall the player did not report counts too, and the phone's estimate is
    corrected;
  - an audio or subtitle change;
  - a binge, stop-after or queue change.

  Plain position progress does not count. The phone moves the position forward itself from `positionMs` and the
  time it received the answer, while `state` is playing. Several changes close together may show as one step, or as
  more than one; the phone only compares `seq` for equality (it restarts with each app run).
- The phone keeps one `status.wait` open while it shows the now-playing notification or the app is open. On an error
  it waits 2 s and retries; after 3 failures it treats the TV as unreachable.

### 4.2 `sync.snapshot` (new; scope library)

What the phone learns from the TV: the Home it should show, and what is playing.

- **Args:** `{"sinceVersion": <string, optional>}`.
- **Result when nothing changed:** `{"version": "<same>", "unchanged": true}`.
- **Otherwise:**

```json
{
  "version": "<content hash>",
  "unchanged": false,
  "generatedAt": "2026-11-28T19:00:00Z",
  "hero": { "tile": <Tile>, "reason": "new-episode" },
  "rows": [
    { "key": "continue",   "title": "Continue watching",           "items": [<Tile>, ...] },
    { "key": "new",        "title": "New episodes of your shows",  "items": [...] },
    { "key": "your-shows", "title": "Your shows: new and coming up", "items": [...] },
    { "key": "foryou",     "title": "For you",                     "items": [...] }
  ],
  "nowPlaying": <the same object as status.playback, or null>,
  "settings": { "uiLanguage": "en" }
}
```

- **`Tile` fields:**
  `{"id", "type": "series"|"movie", "name", "poster", "background", "logo", "videoId", "season", "episode", "episodeTitle", "progress": 0..1, "remainingMs", "badge", "released", "action": "resume"|"play"|"open"}`.
  - `badge` is the TV's label ("New Episode", "New Season", "Up next", ...).
  - `action` says what the phone's main button does.
  - Absent fields are omitted.
  - Image URLs are the TV's own (Cinemeta and friends), with no rewriting.
- **Rows** follow the TV's Home rules, in this order; empty rows are omitted:
  - `continue`: Continue watching in the TV's order (latest activity, with the `FollowingWindow` rule for new
    episodes), with its labels;
  - `new`: shows with new episodes that are not in Continue watching (those carry their label there), then shows
    with an episode due within a week;
  - `your-shows`: the TV's "Your shows: new and coming up" row, its reasons as badges;
  - `foryou`: the TV's other recommendation rows, in their order, hidden titles left out, up to 40 titles.
- **`action` by row:** `continue` is `resume` (stopped part-way) or `play` (the next episode is up); `new` is `play`
  for an episode that is out and `open` for one still to come; `your-shows` is `open`; `foryou` is `play`.
  `episodeTitle` and `released` (ISO UTC, `2026-11-28T08:00:00Z`) come with `new` and episode hero tiles, where the TV
  has the episode's metadata; `progress` and `remainingMs` with titles stopped part-way.
- **`hero` is picked by the first rule that matches** (`docs/phone-companion.md`, Screens):
  1. `new-episode`: a new episode of a followed show, newest first;
  2. `continue`: the most recent Continue watching title;
  3. `out-today`: an episode of the viewer's shows out today;
  4. `for-you`: the top recommendation.

  A `new-episode` hero points at the first new episode (`play`), as the TV's New episodes card does, even when the
  viewer stopped part-way through an earlier one; that show's `continue` card still resumes it. A `continue` hero is
  that title's Continue watching card.

  The title playing on the TV right now is never the hero (it is in `nowPlaying`): a rule whose best title is
  playing moves to its next title before the next rule. "Today" is the calendar day in the TV's time zone, and "the
  top recommendation" is the first title of `foryou`. The hero tile's `badge` says why it was picked ("New Episode" or
  "New Season", "Continue", "Next episode · today", "For you"). `hero` is null when no rule matches. The rule lives
  in a pure, unit tested `core/` function (`HomeHero.Pick`), so the phone can run the same code later when the TV is
  off.
- **`nowPlaying`** is `status.playback` while a session is active (`active: true`), and null when nothing plays.
- **`version`** is a stable hash (32 hex characters) of everything above except `generatedAt` and `nowPlaying`.

### 4.3 `feedback.record` (new; scope library)

What the viewer does on the phone feeds the same taste profile as on the TV.

- **Args:** `{"titleId": "tt…", "type": "series"|"movie", "kind": "thumbs_up"|"thumbs_down"|"not_interested"}`.
  `titleId` and `kind` are required; `type` is optional and checked when present. A bad value is a 400.
- **Result:** `{"recorded": true}`.
- It is written through the TV's existing `IFeedbackSink`, just as the TV's Rate dialog does, and the TV's Home then
  reloads its recommendation rows, so a title hidden on the phone leaves the TV at once. My list stays
  `library.add` / `library.remove`.

### 4.4 `title.episodes` (new; scope library)

This command feeds the phone's season picker and episode list. The phone never calls catalogs itself.

- **Args:** `{"titleId": "tt…", "season": 2}`. `titleId` is required. `season` is optional; without it, the TV lists
  the season of the episode its Play button means.
- **Result:**

  ```json
  {"id": "tt…", "name": "Breaking Bad", "seasons": [1, 2, 3, 0], "season": 2,
   "primary": {"videoId": "tt…:2:4", "season": 2, "episode": 4, "resumeMs": 1250000},
   "episodes": [{"videoId": "tt…:2:4", "season": 2, "episode": 4, "title": "Down", "released": "2009-03-29T00:00:00Z",
                 "isReleased": true, "overview": "…", "thumbnail": "https://…", "watched": false,
                 "progress": 0.55, "remainingMs": 1260000, "isPrimary": true}]}
  ```

  - `seasons` lists the numbered seasons in order, then `0` (specials) when there are any.
  - `primary` is the TV title page's own rule for the episode Play means (`core/Ui/EpisodePick.cs`): resume, else
    the next episode, else the first. It can be in another season than the one listed, and is null when nothing
    is released.
  - `progress` and `remainingMs` are set only on the library's current episode.
  - `overview` and `thumbnail` come from the Cinemeta extras and may be null.
- **Errors:**
  - A bad id, or a season with no episodes, is a 400 (`invalid_argument`).
  - A catalog without the title is a 502 (`upstream_unavailable`).
- **Older TV:** a TV without this command answers `unknown_command`, and the phone shows a short note instead of the
  list.
- **Playing an episode:** use `playback.play` with `season` and `episode`, and with `positionSeconds: 0` unless it is
  the resume episode.

## 5. Waking the TV and opening the app (phone side, Samsung's own API)

1. **Wake-on-LAN** to the MAC: the magic packet (6 × `FF` + 16 × MAC) over UDP to 255.255.255.255 and to the TV's
   last address, ports 9 and 7.
2. **Wait for the TV's own API:** poll `GET http://<tv>:8001/api/v2/` every 1 s, for up to 30 s.
3. **Open Direct:** Samsung's remote socket,
   `wss://<tv>:8002/api/v2/channels/samsung.remote.control?name=<base64 "Direct Phone">[&token=<token>]` (the TV's
   certificate is self-signed). Wait for `ms.channel.connect`, keep the `token` it carries, then send
   `{"method":"ms.channel.emit","params":{"event":"ed.apps.launch","to":"host","data":{"appId":"org.dudi.ru7100probe","action_type":"DEEP_LINK"}}}`.
   The REST launch (`POST :8001/api/v2/applications/<id>`) answers 404 on the RU7100 for apps installed outside
   the store, so it isn't used. The first connection makes the TV ask the viewer to Allow "Direct Phone"; the RU7100
   sends `ms.channel.connect` anywhere from at once to 17 s later even with a token, so the phone waits up to 20 s
   (40 s without a token). `ms.channel.unauthorized` means the phone was denied in the TV's Device Connection Manager.
4. **Wait for Direct:** poll `GET http://<tv>:45552/hello` every 1 s, up to 20 s after a launch went through
   (about 10 s from cold on the RU7100). A TV just woken may not take the launch yet: the phone sends it again
   until Direct answers, for up to 60 s.
5. **If the phone can't open Direct** (no socket, nobody chose Allow, or denied): it says "The TV is on. Open Direct
   with the remote." and keeps polling `/hello` for 2 minutes, then carries on from step 6 when Direct answers.
6. **Play:** call `playback.play` and watch `status.wait` until `state` is playing.

Progress is reported to the user as "Waking the TV…", "Opening Direct…" (with "If the TV asks, choose Allow." before the
first Allow), "Playing". Android TV boxes come later (a
different launch path).

## 6. Milestone 1 scope

- **TV side** (branch `feat/phone-tv-api`):
  - `ApiKey.Lan`, and the LAN listener on Tizen (`probe/Program.cs`) and Android TV (`android/App/AppProcess.cs`);
  - `/hello`, `status.wait`, `sync.snapshot` with `HomeHero.Pick`, and `feedback.record`;
  - `scripts/phone-key.sh`;
  - tests.
- **Phone side** (branch `feat/phone-app`):
  - a `.NET` Android app in `phone/` reusing `core/`;
  - discovery, the signed client, the built-in key, and wake/open/play;
  - Home (TV bar, hero, rows) from `sync.snapshot` per the approved mocks, with the remote sheet;
  - the now-playing media notification synced by `status.wait`;
  - a contract stub server for the emulator;
  - tests.
- **Not in M1:**
  - the Stremio sign-in on the phone, and new-episode notifications while the TV is off;
  - the title page, search and the assistant;
  - the Kotlin module (AppFunctions, Gemini Nano, cloud Gemini);
  - QR pairing.
