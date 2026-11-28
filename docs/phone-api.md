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
`MiniHttpServer.FromPrefix("http://+:45552/")`. Never `HttpListener` (see `AGENTS.md`).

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
    `artifacts/ru7100-api-keys.json` (mode 600), unless one exists.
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
- `name` is the TV's own name when the platform gives one, else "TV".
- `mac` is optional (null when the platform doesn't expose it). The phone also reads it from Samsung's
  `GET http://<tv>:8001/api/v2/` (`device.wifiMac`).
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

- **Args:** `{"sinceSeq": <int, optional>, "timeoutMs": <int, default 20000, 1000-25000>}`.
- **Result:** `{"seq": <int>, "playback": <the same object as status.playback>}`.
- **Behaviour:**
  - it returns at once when `sinceSeq` is missing or differs from the current `seq`;
  - otherwise it waits until `seq` changes or the timeout passes, and then returns the current state.
- **`seq` starts at 1 per app run** and increases by 1 on each of these:
  - a session starts or ends;
  - a player state change (playing, paused, buffering, ended, error);
  - a change of video or episode;
  - a seek (a position jump of more than 5 s);
  - an audio or subtitle change;
  - a binge, stop-after or queue change.

  Plain position progress does not count. The phone moves the position forward itself from `positionMs` and the
  time it received the answer, while `state` is playing.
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
- **Rows** follow the TV's Home rules: Continue watching ordered by latest activity, the `FollowingWindow` rule for
  new episodes, and so on. Empty rows are omitted.
- **`hero` is picked by the first rule that matches** (`docs/phone-companion.md`, Screens):
  1. `new-episode`: a new episode of a followed show, newest first;
  2. `continue`: the most recent Continue watching title;
  3. `out-today`: an episode of the viewer's shows out today;
  4. `for-you`: the top recommendation.

  The title playing on the TV right now is never the hero (it is in `nowPlaying`). The rule lives in a pure, unit
  tested `core/` function (`HomeHero.Pick`), so the phone can run the same code later when the TV is off.
- **`version`** is a stable hash of everything above except `generatedAt` and `nowPlaying`.

### 4.3 `feedback.record` (new; scope library)

What the viewer does on the phone feeds the same taste profile as on the TV.

- **Args:** `{"titleId": "tt…", "type": "series"|"movie", "kind": "thumbs_up"|"thumbs_down"|"not_interested"}`.
- **Result:** `{"recorded": true}`.
- It is written through the TV's existing `IFeedbackSink`, just as the TV's Rate dialog does. My list stays
  `library.add` / `library.remove`.

## 5. Waking the TV and opening the app (phone side, Samsung's own API)

1. **Wake-on-LAN** to the MAC: the magic packet (6 × `FF` + 16 × MAC) over UDP to 255.255.255.255 and to the TV's
   last address, ports 9 and 7.
2. **Wait for the TV's own API:** poll `GET http://<tv>:8001/api/v2/` every 1 s, for up to 30 s.
3. **Open Direct:** `POST http://<tv>:8001/api/v2/applications/org.dudi.ru7100probe` (empty body). If it fails,
   `PUT` the same URL.
4. **Wait for Direct:** poll `GET http://<tv>:45552/hello` every 1 s, for up to 30 s.
5. **Play:** call `playback.play` and watch `status.wait` until `state` is playing.

Progress is reported to the user as "Waking the TV…", "Opening Direct…", "Playing". Android TV boxes come later (a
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
