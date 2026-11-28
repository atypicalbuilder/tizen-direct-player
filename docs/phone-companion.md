# Phone companion for Android (plan)

Status: plan, not started. It builds on `feat/android-tv`, which provides the Android layer and the English default.

This is an Android phone app that works as a remote for the TV app. It never plays video, at least for now. Its jobs
are:
- tell you when your shows have new episodes;
- wake the TV and start an episode on it with one tap;
- take spoken requests ("resume Invincible").

It works only on the home Wi-Fi the TV is on. There is no cloud relay and no server of ours. The TV keeps doing all
the playing, so the rules from `AGENTS.md` still hold: media goes from the source to the TV, and the phone, like the
Mac, only sends commands.

## Features

| # | Feature | Behaviour |
|---|---|---|
| 1 | New-episode notifications | Twice a day (default 09:00 and 19:00, configurable), the phone checks your Stremio library and posts one notification per show with a new episode, grouped when there are several. It shows the episode still, "S3:E4 · title", and a **Play on TV** button. A show is announced once per episode. |
| 2 | Play from a notification | **Play on TV** wakes or turns on the TV if needed, opens the TV app and plays that episode. Progress shows in the notification: "Waking the TV…", "Opening Direct…", "Playing". |
| 3 | Play from the app | Every Play and Resume button in the app does the same: it plays on the TV and wakes it first if needed. |
| 4 | Same look and feel | The app uses the same design language as the TV app: ink background, amber for your progress, white for focus and press, the same type ramp, glyphs, gradients and card art. Screens are laid out for touch rather than the remote. |
| 5 | Home Wi-Fi only | Controls work only on the Wi-Fi the TV is on. Away from home, the app shows "Not on your home Wi-Fi" and disables wake and play. |
| 6 | Voice mode | Hold the mic and speak: "resume watching", "resume Invincible", "play Invincible season 3 episode 4", "play the last episode of Invincible". Speech recognition plus a fixed command grammar does the work, with no AI model in v1 (see Voice). |

## Play on TV, step by step

The phone runs this sequence, the same way from a notification, a button or voice:

1. **Home check.** Confirm the phone is on the Wi-Fi recorded when the TV was paired. If not, stop.
2. **Is the TV app answering?** Make a signed `status` call to the TV app's API on the LAN. If it answers, go to step 5.
3. **Is the TV on?** Call `GET http://<tv>:8001/api/v2/`, Samsung's own TV API. If it answers, ask it to open our app
   with `POST http://<tv>:8001/api/v2/applications/<tizen app id>`. If that fails, use Samsung's remote-control
   WebSocket on port 8002 (`ed.apps.launch`), which needs a one-time "Allow" on the TV.
4. **Wake it.** Send a Wake-on-LAN packet to the TV's MAC address (we already wake the RU7100 this way from the Mac).
   Wait for port 8001, then open the app as in step 3.
5. **Play.** Call `playback.play` (it already exists) with the show, season and episode, or "resume". The phone shows
   "Playing" once `status` reports the episode with its position moving.

Expected time until the picture shows, measured on the RU7100 today:
- TV in standby: about 10 s for the TV's network, about 6 s for the app's API, then the usual 3–10 s playback start.
  About 20–25 s in total.
- TV on with the app already running: just the playback start.

On the TV, "Power On with Mobile" must stay enabled (Settings > General > Network > Expert Settings). It is enabled
now, because Wake-on-LAN works.

## Changes on the TV side (Tizen first, Android TV the same way)

- **API on the LAN.** Today the agent API listens only on `127.0.0.1:45551`, and the Mac reaches it through `sdb`.
  Add a second listener on the TV's LAN address. It accepts only phone keys, which carry the `playback` and `library`
  scopes and never `admin`. Requests stay signed with HMAC, timestamped and protected against replay
  (`core/Api/ApiAuth.cs`), as they are today.
- **Pairing by QR code.** A new "Pair a phone" entry in Settings shows a QR code holding the TV's address, MAC, app ID,
  and a new key ID and secret. You scan it once with the phone, so the secret never crosses the network, and you can
  revoke the phone later from the same screen. This is new UI, so it gets a mock first.
- **No new playback commands.** `status`, `playback.play`, pause, resume, seek, next and stop already cover v1. The
  phone reads the library and new episodes from its own Stremio session, so it still works while the TV is off.
- **Android TV (the TCL), later.** Google TV boxes ignore Wake-on-LAN in deep standby and have no Samsung port 8001.
  The Android TV Remote protocol (pairing with a code) can turn the TV on and open an app by link. It is unverified,
  so it gets its own spike once the Samsung path works.

## Phone app architecture

- **A .NET Android app**, `phone/`, next to `android/`. It reuses `core/` unchanged, which gives it:
  - the Stremio account link and library;
  - the new-episode rules behind the TV's "New episodes of your shows" row;
  - catalog search, discovery rows and strings;
  - the design tokens (`UiTheme`, `UiScale`).

  It also reuses the drawing pieces from `android/Java` (glyphs, gradients, shadows, text nodes), so cards and glyphs
  render exactly as they do on the TV. Screens are touch-native: scrolling rows, bottom sheets, swipe back. The
  10-foot focus layout doesn't fit a phone.
- **Why not Kotlin and Compose:** that would mean a second copy of the Stremio library and new-episode logic, which
  has to give the same answers as the TV. Two copies drift apart.
- **Stremio sign-in.** The phone links its own Stremio session with the same link-code flow the TV uses. You approve
  it on Stremio's page, and the app never asks for your Stremio password.
- **Schedule.** Two daily WorkManager jobs, each needing the network. Each job checks the library, works out the new
  episodes, skips ones already announced (kept in a small local store) and posts the notifications. WorkManager may
  run a job a few minutes late, which is fine for this.
- **Home network.** Pairing records the Wi-Fi network: its name and router ID, which needs the location permission
  once, "while using the app". The TV's address is refreshed from Samsung's 8001 answer, and its MAC is stored for
  Wake-on-LAN.

## Screens (mocks first, for your approval)

- **Home:** Continue watching (sorted by latest activity, as on the TV), New episodes, Your shows, For you. A slim TV
  bar at the top shows the TV's state (off, on, or playing "Invincible S3:E3 · 17:50") with play/pause.
- **Title page:** the backdrop, Play on TV / Resume on TV, and the episode list with watched ticks and progress.
- **Search**, typed or by voice.
- **Voice sheet:** live transcript, then the understood request ("Invincible · S3:E4") and what happens next.
- **Remote sheet** (from the TV bar): play/pause, back and forward 10 s, next episode, subtitles on/off. These are
  existing API commands.
- **Settings:** the paired TV, notification times, the voice language.

## Voice

**Recognition.** Android's on-device speech recognizer, `SpeechRecognizer.createOnDeviceSpeechRecognizer`, with a
`checkRecognitionSupport` check first. If the phone lacks an on-device model, it uses the standard Google recognizer;
the app is only used at home, so a network connection is available. English comes first. Hebrew requests would live
in the private add-on, under the public/private split.

**Understanding: a fixed grammar, no model.** Every request maps to one of a small set of intents:

| Intent | Example requests |
|---|---|
| Resume the last show | "resume watching", "continue", "what was I watching" |
| Resume a title | "resume Invincible", "continue watching Invincible" |
| Play an episode | "play Invincible season 3 episode 4", "Invincible S3E4", "season three episode four of Invincible" |
| Play the latest episode | "play the last episode of Invincible", "the new Invincible" |
| Play the next episode | "next episode", "play the next Invincible" |
| Start over | "start Invincible from the beginning" |
| Control playback | "pause", "resume", "stop", "skip 30 seconds", "subtitles off" |

Numbers work as digits or words. The title is matched against your library first, ranked by recent activity, then
against catalog search. Matching combines words, sound-alike and spelling-distance scores, so mis-heard spellings
like "invinsible" still find the show. If you correct a match, the app remembers the alias. A confident match plays
at once, with a Stop chip. An unclear one shows two or three choices to tap.

**Is that a good experience?** For these requests, yes. The answer is ready a fraction of a second after you stop
speaking, it works offline, and the same words always do the same thing. A model only adds value for open requests
("something light tonight", "the superhero show with the kid"), and costs download size, memory, a second or more of
delay, and answers that aren't predictable.

**An optional on-device model, later and only as a fallback.** It would handle requests the grammar can't parse, and
it may only return one of the intents above. Candidates, smallest first:

| Model | Size | Runs on | Fit for this job |
|---|---|---|---|
| FunctionGemma 270M (Gemma 3 270M tuned for function calling) | about 0.3 GB | any recent phone; Google measured it on a Galaxy S25 Ultra | **Best fit.** It turns a sentence into a call to one of our commands. It needs a short fine-tune on our intents (Google reports 58% → 85% on its own mobile-actions set after fine-tuning). |
| Gemini Nano through the ML Kit GenAI Prompt API | no download (built into the phone) | only the newest Galaxy models (S26 series, Z Fold7 and later) | Good if your phone is on the list; no app size cost. |
| Gemma 4 E2B (LiteRT-LM) | 2.58 GB download; about 1.7 GB peak RAM on CPU, about 0.7 GB on GPU (Galaxy S26 Ultra) | phones with 8 GB+ RAM | Works, but heavy for picking one of eight commands. |
| Gemma 4 E4B | 3.65 GB | flagships | Too heavy for this. |

**On the owner's phone, a Galaxy S26:** all four would run. Google's Gemma 4 benchmarks were measured on an S26
Ultra: E2B decodes at about 47 tokens/s on CPU and 52 on GPU. The S26 series is also on the Gemini Nano list, so
the fallback order for this phone is:
1. **Gemini Nano** through ML Kit. It adds nothing to the app size and lives in the phone's system service.
2. **FunctionGemma**, if Nano's answers prove less predictable, since it is the most constrained choice.
3. **Gemma 4 E2B** only if both fall short.

The grammar alone still covers your examples. LiteRT-LM and ML Kit are Kotlin/Java libraries, so using either from
the .NET app needs a binding library.

On Android 16 (which the S26 runs), the built-in on-device speech recognizer also works offline.

## Phases

0. **Spikes on real devices (no UI):**
   - Wake-on-LAN from the phone, then the Samsung launch of our sideloaded app ID on the RU7100, timing standby to
     app ready.
   - The TV API on the LAN with a phone key.
   - The on-device recognizer on your phone.
1. **TV side:** the LAN listener, the pairing screen (mock first), and the wake-and-launch handshake.
2. **Phone core:** the .NET Android project, the Stremio link, new episodes, the twice-daily job, notifications with
   Play on TV, and the full Play on TV sequence.
3. **Phone UI** from the approved mocks.
4. **Voice:** the grammar, the title matcher and the voice sheet. It is checked against a list of about 100 recorded
   requests, with a target of 95% or more understood correctly.
5. **Optional model fallback,** only if phase 4's misses show a need. FunctionGemma first.

## Open questions

1. ~~Which Samsung phone?~~ Answered (user, 2026-11-28): a Galaxy S26. It has Gemini Nano and room for Gemma 4 E2B.
2. Notification times: 09:00 and 19:00?
3. Away from home: still notify, with Play on TV saying "not home" if tapped, or hold notifications until you're
   home?
4. Which shows: every series in your library with a new episode, or only those with notifications on in Stremio?
5. Voice language: English only, or Hebrew too?

## Sources

- Gemma 4 mobile builds and benchmarks: [Gemma 4 E2B model card](https://huggingface.co/litert-community/gemma-4-E2B-it-litert-lm), [E4B model card](https://huggingface.co/litert-community/gemma-4-E4B-it-litert-lm), [LiteRT-LM Gemma 4 page](https://ai.google.dev/edge/litert-lm/models/gemma-4)
- FunctionGemma: [Google blog](https://blog.google/technology/developers/functiongemma/), [model card](https://ai.google.dev/gemma/docs/functiongemma/model_card)
- Gemini Nano devices: [ML Kit GenAI overview](https://developers.google.com/ml-kit/genai)
- Speech: [SpeechRecognizer reference](https://developer.android.com/reference/android/speech/SpeechRecognizer)
- Samsung launch endpoint (field reports, verify on the RU7100): [Samsung developer forum](https://forum.developer.samsung.com/t/does-samsung-tv-actually-support-dial/7478), [SmartThings community](https://community.smartthings.com/t/samsung-smart-tv-control-with-smartthings-webcore/166506/12)
