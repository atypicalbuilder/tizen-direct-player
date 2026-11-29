# Phone companion for Android (plan)

Status: plan, not started. It builds on `feat/android-tv`. The owner's phone is a Galaxy S26 (Android 16).

This is an Android phone app that works as a remote for the TV app. It never plays video, at least for now. Its jobs
are:
- tell you when your shows have new episodes;
- wake the TV and start an episode on it with one tap;
- take spoken or typed requests with AI from day one.

It works only on the home Wi-Fi the TV is on. The TV keeps doing all the playing, so the rules from `AGENTS.md` still
hold: media goes from the source to the TV, and the phone, like the Mac, only sends commands. The only service
outside the home is Google's Gemini, for the AI.

## Features

| # | Feature | Behaviour |
|---|---|---|
| 1 | New-episode notifications | Twice a day (default 09:00 and 19:00, configurable), the phone checks your Stremio library and posts one notification per show with a new episode, grouped when there are several. It shows the episode still, "S3:E4 · title", and a **Play on TV** button. A show is announced once per episode. |
| 2 | Play from a notification | **Play on TV** wakes or turns on the TV if needed, opens the TV app and plays that episode. Progress shows in the notification: "Waking the TV…", "Opening Direct…", "Playing". |
| 2b | Now-playing notification (a remote) | While the TV plays, the phone shows a native Android media notification, like Netflix's or a cast session's. It shows the episode still, title, "Living room TV", a progress bar you can drag, back 10 s, play/pause, forward 10 s and next episode. It also appears on the lock screen and in One UI's media panel. It stays in sync with the TV: pressing pause on the TV remote updates it, a new episode starting changes it, and it goes away when playback stops or you leave the home Wi-Fi. |
| 3 | Play from the app | Every Play and Resume button in the app does the same: it plays on the TV and wakes it first if needed. |
| 4 | Same look and feel | The app uses the same design language as the TV app: ink background, amber for your progress, white for focus and press, the same type ramp, glyphs, gradients and card art. Screens are laid out for touch rather than the remote. |
| 5 | Home Wi-Fi only | Controls work only on the Wi-Fi the TV is on. Away from home, the app shows "Not on your home Wi-Fi" and disables wake and play. |
| 6 | AI assistant | Speak or type: "resume Invincible", "play season 3 episode 4", "the new episode", "something light for tonight", "pause", "turn subtitles off". Gemini understands the request and calls the app's functions (see AI). |

## Play on TV, step by step

The phone runs this sequence, the same way from a notification, a button or the assistant:

1. **Home check.** Confirm the phone is on the Wi-Fi recorded when the TV was paired. If not, stop.
2. **Is the TV app answering?** Make a signed `status` call to the TV app's API on the LAN. If it answers, go to step 5.
3. **Is the TV on?** Call `GET http://<tv>:8001/api/v2/`, Samsung's own TV API. If it answers, ask it to open our app
   with Samsung's remote-control WebSocket on port 8002 (`ed.apps.launch`), which needs a one-time "Allow" on the TV.
   The REST launch (`POST :8001/api/v2/applications/<id>`) answers 404 on the RU7100 for apps installed outside the
   store. The launch is retried while a just-woken TV starts up; if Direct still doesn't open, the phone tells the
   viewer to open it with the remote and carries on once it answers (docs/phone-api.md, section 5).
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

## AI

### One set of functions, three callers

The app defines its abilities once, as functions with clear descriptions. Each maps to a command the TV app's API
already has; the right-hand column names it. Examples are what you might say.

| Function | Examples | TV API behind it |
|---|---|---|
| `resume(title?)` | "resume", "resume Invincible" (picks up at the exact point you stopped, from Stremio's progress) | `playback.play` with resume |
| `playEpisode(title?, season?, episode?, which?)` | "play season 3 episode 4", "episode 5", "the latest episode", "the next one", "the previous episode", "from the first episode", "start it over" | `playback.play` |
| `binge(title?, on)` | "binge Invincible", "keep going", "stop after this episode" | `playback.play` in binge mode, `playback.enable_binge` / `disable_binge`, `playback.stop_after_current` |
| `queue(items)` | "play episodes 2 and 3 of Invincible, then stop" | `queue.start`, `queue.status`, `queue.skip`, `queue.clear` |
| `seek(to or by)` | "go to 20 minutes", "skip 30 seconds", "back 10 seconds" | `playback.seek` |
| `controlPlayback(action)` | "pause", "continue", "stop", "next episode" | `playback.pause` / `resume` / `stop`, next |
| `audioAndSubtitles(...)` | "Japanese audio", "subtitles off", "Hebrew subtitles", "bigger subtitles", "subtitles are late by a second" | `playback.select_audio`, `select_subtitle`, `subtitle_size`, `subtitle_offset` |
| `newEpisodes(title?)` | "did anything new come out?", "is there a new Invincible?", "when is the next Dexter?" | `library.new_episodes`, the "Your shows: new and coming up" data |
| `whatToWatch(mood?)` | "something light tonight", "what's new for me?" | the TV's recommendation feed |
| `continueWatching()` / `whatsPlaying()` | "what was I watching?", "where am I in this episode?" | Continue watching, `status` |
| `library(action, title)` | "add Severance to my list", "mark episode 3 as watched", "stop notifying me about The Kardashians" | `library.add` / `remove`, `library.mark_watched`, `library.set_notifications` |
| `rate(title, verdict)` | "I loved it", "not interested" | recommendation feedback |
| `tv(action)` | "turn on the TV", "turn it off", "volume down" | Wake-on-LAN, Samsung's remote-control API |

The list grows with the TV app. Any new TV API command can become a function.

Inside each function, title matching is ordinary code, not the model. Your library comes first, ranked by recent
activity, then catalog search. Matching combines words, sound-alike and spelling-distance scores, so mis-heard
spellings like "invinsible" still find the show. The model only has to pass along what you said.

Three callers use the same functions:

1. **Inside the app, on the phone: Gemini Nano** through the ML Kit GenAI Prompt API.
   - The model is part of Android's AICore system service, not our app. Google lists the S26 series as supported, and
     our app adds only the ML Kit library.
   - Direct function calling needs Gemini Nano 4. Google's device page names newer foldables for it, but the phone
     updates Nano through AICore, so the list lags. The owner's S26 Ultra already has Nano 4 (see Phase 0 findings). The app therefore checks at runtime: ML Kit reports the base
     model name, whether function calling is available, and whether structured output is. With Nano 4 the app uses
     direct function calling; otherwise it asks Nano for a typed request object (structured output), checks it
     against the function list and runs it.
   - Phase 0 starts with a small check app on your S26 that prints exactly what it has.
2. **Inside the app, in the cloud: Gemini** through Firebase AI Logic, with real function calling over the same list.
   It handles:
   - anything Nano can't parse or isn't confident about;
   - open requests that need searching and judgement ("something light for tonight", "the superhero show with the
     kid");
   - all requests, if Nano isn't available.
3. **Outside the app: the Gemini assistant through Android AppFunctions** (see below), for "Hey Gemini, play
   Invincible on my TV" without opening our app.

**Routing:** try Nano first and act on a confident, valid result. Otherwise ask cloud Gemini. Firebase's hybrid
inference API can switch between on-device and cloud automatically, but its tool calling on the on-device path is
unconfirmed, so we keep our own two-step router.

**Confirmation:** a request that starts playback acts at once, with a "Playing Invincible S3:E4 on TV · Stop" chip.
An unclear one shows two or three choices to tap. The assistant can answer aloud through Android's text-to-speech.

**Speech:** Android's on-device speech recognizer (`SpeechRecognizer.createOnDeviceSpeechRecognizer`), which works
offline on Android 16. The Gemini models understand many languages, so Hebrew requests can work too. Any
Hebrew-specific strings, such as Hebrew prompts or labels, would follow the public/private split.

### Android AppFunctions, in short

- **What it is:** an Android 16 platform feature, the device's own version of MCP. An app marks Kotlin functions with
  `@AppFunction` and documents them. The Jetpack library (`androidx.appfunctions`, currently 1.0.0-beta01 from October
  2026) generates a schema that the system indexes, and AI agents discover and call the functions by those
  descriptions. Callers need the `EXECUTE_APP_FUNCTIONS` permission, which assistants like the Gemini app hold.
- **On the S26:** the Gemini app already uses AppFunctions for Google's own apps and Samsung's default apps, such as
  showing photos from Samsung Gallery.
- **The catch:** Gemini calls third-party apps' functions only through Google's Connected Apps Platform, a limited
  developer preview, US-only for now. A sideloaded personal app in Israel probably can't be reached from Gemini yet.
  We build the functions anyway, since they are the same ones the in-app assistant uses, and test them with
  `adb shell cmd app_function list-app-functions` and `execute-app-function`. They will work with Gemini once Google
  opens it up. Applying to the preview means sending details to Google, so that is your call.

### What it needs and costs

- **Cloud Gemini:**
  - A Firebase project under your Google account with the Gemini Developer API enabled. You create it; I don't
    create accounts.
  - Requests are a sentence plus the function list, so a personal app should fit Google's free tier. Check the
    current limits when setting up.
  - Your requests and the titles involved go to Google.
- **App Check,** Firebase's protection against other apps using our cloud access, assumes a Play Store app. For a
  sideloaded personal app, the API key is instead restricted to our package and signing certificate.
- **Gemini Nano** costs no app size. The phone may download or update the model in the background the first time.

## Phase 0 findings on the owner's phone (2026-11-28)

Measured with the check app (`phone/s26-check`) on a Galaxy S26 Ultra (SM-S948B) running Android 17 (API 37):

- **Gemini Nano:** the default and stable model is **`nano-v4-fast`** (Gemini Nano 4), with function calling,
  structured output, thinking mode, system prompt and prefix caching; token limit 16,384. Status at first run:
  "downloadable", meaning the phone offers the model but hasn't fetched it yet. The preview channel reports
  unavailable, since the phone isn't enrolled in the AICore developer preview, and doesn't need to be. So direct
  function calling is the main path on this phone; the structured-output route is only the fallback for other
  phones.
- **Speech:** on-device recognition is installed for English (en-US) and works offline. Hebrew (he-IL) is not
  available on-device, so Hebrew requests would need the online recognizer.
- **AppFunctions:** supported. The phone indexed the check app's function, and
  `adb shell cmd app_function execute-app-function` ran it and returned its reply.
- **TV:** Samsung's API on port 8001 answered in about 110 ms with the model (UE55RU7100), the MAC and "power state:
  on". The SSDP search for Samsung TVs got no answer, so finding the TV needs another method (the saved address,
  mDNS, or a subnet probe of port 8001).
- **Nano download:** requesting it made the model available within seconds. The phone most likely already had it
  for Samsung's own AI features.
- **Nano works only while our app is on screen.** Calls from the background fail with "Background usage is blocked"
  (ML Kit error 30). What that means for the design:
  - the in-app assistant is fine, since it is on screen;
  - the notification job and functions called by an outside agent (AppFunctions, Gemini) run in the background, so
    they can't use Nano. They don't need it: notifications follow rules, and an outside agent does its own
    understanding before calling our functions;
  - a voice request from a notification or a quick-settings tile has to bring the app to the front, or go to cloud
    Gemini.
- **AppFunctions in the background work:** the check app's status and download functions ran from adb while another
  app was in front.
- **Nano function calling works on the phone,** with the check app on screen:
  - "play invinsible season 3 episode 4" became `play_episode(title=Invincible, season=3, episode=4)` in about
    0.8 s. Nano also corrected the misspelling;
  - "resume watching" became `resume()` in about 0.26 s;
  - the first request of a session took 1.7 s, including warm-up.
- **Not run yet:** waking the TV and opening Direct from the phone (the TV was in use).

## Changes on the TV side (Tizen first, Android TV the same way)

- **API on the LAN.** Today the agent API listens only on `127.0.0.1:45551`, and the Mac reaches it through `sdb`.
  Add a second listener on the TV's LAN address. It accepts only phone keys, which carry the `playback` and `library`
  scopes and never `admin`. Requests stay signed with HMAC, timestamped and protected against replay
  (`core/Api/ApiAuth.cs`), as they are today.
- **No setup for the owner (user, 2026-11-28).** Both apps are the owner's own builds, used on his Wi-Fi, so pairing
  is not needed:
  - The owner's private builds of the TV app and the phone app carry the same phone key. Its secret is generated once
    and kept untracked in `artifacts/`, as the agent API keys are now. Requests are still signed, so nothing else on
    the Wi-Fi can drive the TV.
  - The phone finds the TV by itself. It uses the last known address first, then probes the home subnet for the TV
    app's API port (a small unsigned "who are you" answer: app name, version and MAC). Samsung's port 8001 answer
    also gives the MAC for Wake-on-LAN.
  - The phone's first launch just works: no QR code, no code to type.
- **Pairing by QR code, optional.** For giving the app to someone else on their own Wi-Fi with their own TV: a "Pair a
  phone" entry in Settings shows a QR code holding the TV's address, MAC, app ID, and a new key ID and secret. They
  scan it once with the phone, so the secret never crosses the network, and they can revoke the phone later from the
  same screen. Public builds, which carry no built-in key, use it. The owner's build can still use it, but doesn't
  need to. It is new UI, so it gets a mock first, and it comes after the owner's no-setup path.
- **Status stream.** A new long-lived API request that the TV answers whenever playback changes (play, pause, seek, new episode, stop), so the phone's now-playing notification follows the TV without polling.
- **No new playback commands.** `status`, `playback.play`, pause, resume, seek, next, stop and subtitle selection
  already cover the functions above.
- **Android TV (the TCL), later.** Google TV boxes ignore Wake-on-LAN in deep standby and have no Samsung port 8001.
  The Android TV Remote protocol (pairing with a code) can turn the TV on and open an app by link. It is unverified,
  so it gets its own spike once the Samsung path works.

## Staying in sync with the TV

The TV is the brain: it learns from what you watch, and the phone learns from the TV.

| What | Source of truth | How the phone gets it |
|---|---|---|
| Library, progress, watched episodes | Your Stremio account (the TV writes to it as you watch) | Read directly, so it works while the TV is off |
| Taste profile, in-app feedback (plays, completions, abandons, thumbs, "not interested") | The TV app | Synced from the TV |
| Recommendation rows, "Your shows: new and coming up" | The TV app (discovery runs there) | Synced from the TV |
| Per-show audio and subtitle choices, settings | The TV app | Synced from the TV |
| Now playing, position, binge and queue state | The TV app | Live, from `status` |

- **Pull.** Whenever the phone reaches the TV app on the home Wi-Fi (on opening the app, before each notification
  run, after each Play on TV), it pulls a snapshot of the TV's state since its last version. That needs one new TV
  command, `sync.snapshot`. Recommendations and feedback already have API commands (`recommendations.get`,
  `recommendations.feedback.list`).
- **Push.** What you do on the phone (thumbs, "not interested", My list, watched marks) goes to the TV right away, or
  is queued until the TV is reachable. The TV folds it into the same profile, so a "not interested" on the phone
  drops the title on the TV too.
- **TV off.** The phone works from its last snapshot plus Stremio. Because it runs the same code as the TV (below),
  the 09:00 new-episode check and the Continue watching order give the same answers the TV would.

## Phone app architecture

- **A .NET Android app sharing the TV's code,** in `phone/` next to `android/`. It reuses `core/` unchanged: the
  Stremio link and library, the new-episode rules, the Continue watching order, title matching, catalog search, the
  discovery and taste logic, strings, the API contract and the design tokens. One copy of the logic means the phone
  and the TV can't drift apart. It also reuses the drawing pieces from `android/Java` (glyphs, gradients, shadows,
  text nodes), so cards look exactly as they do on the TV.
- **A small Kotlin module for the Kotlin-only parts.** AppFunctions needs Kotlin and its KSP compiler, ML Kit's
  structured output is generated from Kotlin classes, and Firebase AI Logic is a Kotlin library. These live in one
  Gradle module inside the app. .NET for Android builds it with the `AndroidGradleProject` item (.NET 9+) and binds
  its small API: Microsoft's "native library interop" pattern. The module holds:
  - the `@AppFunction` declarations, each a one-line call into the C# function set through a Java interface that the
    C# side registers at start-up. If Gemini calls a function while the app is closed, Android starts the app process
    first, so the registration is always in place;
  - the Gemini Nano client (ML Kit) and the cloud Gemini client (Firebase AI Logic), each returning a request object
    to C#.

  Everything else, including title matching and what each function does, stays in C#.
- **Screens** are touch-native Android views written in C#: scrolling rows, bottom sheets, swipe back. The 10-foot
  focus layout doesn't fit a phone.
- **Now-playing notification.** While the TV plays, the phone runs a media session (`MediaSessionService`, a foreground service for media playback, the same kind cast apps use). Its notification is the remote, and its buttons call the TV API (`playback.pause`, `resume`, `seek`, next). To stay in sync without draining the battery, the TV app gets a status stream (one long-lived request that the TV answers whenever playback changes: play, pause, seek, new episode, stop) instead of the phone polling. The session starts when the phone sees playback (after its own Play on TV, on opening the app, or from the stream), and ends when playback stops or the phone leaves the home Wi-Fi.
- **Schedule.** Two daily WorkManager jobs, each needing the network: sync from the TV if reachable, check Stremio,
  work out the new episodes, skip ones already announced, post the notifications.
- **Home network.** The phone records the Wi-Fi network the first time it reaches the TV (or when pairing): its name
  and router ID, which needs the location permission once, "while using the app". The TV's address is refreshed from Samsung's 8001 answer, and its MAC is stored for
  Wake-on-LAN.
- **Merge gate.** `scripts/check-all.sh` gains the phone build when the Android SDK is present. The phone never
  touches the Tizen build, and shared code keeps the Tizen 5.0 limits as before.

## Screens (mocks first, for your approval)

Mocks (approved by the owner on 2026-11-28, after a polish pass and the notification and Home-card changes): `docs/design/phone/01-home.html`, `02-title.html`, `03-assistant.html`,
`04-remote.html` and `05-notification.html`.
- **Size:** drawn in dp for the owner's phone (384 × 832 dp) at its 115% text size.
- **How to view them:** they were checked on a phone emulator matched to it (1080 × 2340, 450 dpi). Serve
  `docs/design` and open a page with
  `adb shell am start -n org.dudi.direct.check/.MockActivity -e url http://10.0.2.2:8765/phone/01-home.html`; the
  check app shows the page full screen under the real system bars.
- **Proposed design-system additions:**
  - a phone type ramp: Title 24, Head 18, Prose 15, Meta 13, Label 11 sp, Display 30, scaled by the phone's font
    setting;
  - phone radii: card 10, panel 14, sheet 22.
- **Same as the TV:** the colours and their meanings (white for press, amber only for the viewer's state, green for
  watched).


- **Home:**
  - **The TV bar at the top** shows the TV's live state: off, on, or playing "Silo S2:E3 · 17:50", with its picture, pause and progress. It is the in-app twin of the now-playing notification.
  - **The big card under it is picked by rules,** using the same code and data as the TV, not a fixed choice. The first rule that matches wins:
    1. a new episode of a show you are following (watched within 30 days before the episode came out, as in Continue watching), newest first;
    2. otherwise, the show you watched most recently, with an episode you haven't finished or the next one up;
    3. otherwise, a "coming up" episode out today from your shows;
    4. otherwise, the top title in your recommendations.

    Its badge says why ("New Episode", "New Season", "Continue", "For you"), and the button matches: Play on TV, or Resume on TV with the time left. Whatever the TV is playing right now goes in the TV bar, never in the big card.
  - **Below:** Continue watching, New episodes of your shows, Your shows: new and coming up, For you.
- **Title page:** the backdrop, Play on TV / Resume on TV, and the episode list with watched ticks and progress.
- **Assistant sheet:** live transcript, the understood request, what happens next, and the Stop chip.
- **Remote sheet** (from the TV bar): play/pause, back and forward 10 s, next episode, subtitles.
- **Settings:** the paired TV, notification times, assistant (on-device only, or on-device plus cloud).

## Phases

0. **Spikes on real devices (no UI):**
   - Wake-on-LAN from the phone, then the Samsung launch of our sideloaded app ID on the RU7100, timing standby to
     app ready.
   - The TV API on the LAN with a phone key.
   - On the S26, a small check app reporting the offline speech recognizer and what ML Kit reports (Prompt API
     status, the Nano version, structured output, function calling).
   - A hello-world AppFunction listed and executed through adb.
   - A cloud Gemini call with function calling, once your Firebase project exists.
1. **TV side:** the LAN listener with the built-in owner key and the "who are you" answer, the wake-and-launch
   handshake, the status stream and `sync.snapshot`. The optional QR pairing screen (mock first) comes later.
2. **Phone core:** the .NET project with its Kotlin module, the Stremio link, TV sync (`sync.snapshot` on the TV,
   pull and push on the phone), new episodes, the twice-daily job, notifications with Play on TV, the full Play on TV
   sequence, and the function set (exposed as AppFunctions too).
3. **Assistant:** the Nano and cloud router, speech, the assistant sheet, and a list of about 100 recorded requests
   (exact commands and open ones). Targets: 95% or more of exact commands right; open ones judged by hand.
4. **Phone UI** from the approved mocks.
5. **Gemini from outside:** only if you decide to apply for Google's preview, and once it is open where you are.

## Open questions

1. ~~Which Samsung phone?~~ Answered (user, 2026-11-28): a Galaxy S26.
2. Notification times: 09:00 and 19:00?
3. Away from home: still notify, with Play on TV saying "not home" if tapped, or hold notifications until you're
   home?
4. Which shows: every series in your library with a new episode, or only those with notifications on in Stremio?
5. Cloud Gemini: should the assistant settings default to on-device plus cloud? Your requests and titles go to Google
   on the cloud path.

## Sources

- AppFunctions: [overview](https://developer.android.com/ai/appfunctions), [adding AppFunctions](https://developer.android.com/ai/appfunctions/add-appfunctions), [adb testing](https://developer.android.com/agents/skills/device-ai/appfunctions/references/adb-interaction-testing), [release page](https://developer.android.com/jetpack/androidx/releases/appfunctions), [9to5Google on Gemini and AppFunctions](https://9to5google.com/2026/02/25/android-appfunctions-gemini/), [Android Authority on Gemini controlling apps on the S26](https://www.androidauthority.com/gemini-galaxy-s26-pixel-10-control-other-apps-3643939/)
- Gemini Nano: [ML Kit GenAI overview and devices](https://developers.google.com/ml-kit/genai), [function calling (Nano 4)](https://developers.google.com/ml-kit/genai/prompt/android/function-calling), [structured output](https://developers.google.com/ml-kit/genai/prompt/android/structured-output)
- Cloud and hybrid: [Firebase AI Logic hybrid inference](https://firebase.google.com/docs/ai-logic/hybrid), [Android hybrid inference](https://developer.android.com/ai/hybrid)
- .NET with a Kotlin module: [AndroidGradleProject build item](https://learn.microsoft.com/dotnet/android/building-apps/build-items), [native library interop](https://learn.microsoft.com/en-us/dotnet/android/binding-libs/advanced-concepts/native-library-interop)
- Speech: [SpeechRecognizer reference](https://developer.android.com/reference/android/speech/SpeechRecognizer)
- Samsung launch endpoint (field reports, verify on the RU7100): [Samsung developer forum](https://forum.developer.samsung.com/t/does-samsung-tv-actually-support-dial/7478), [SmartThings community](https://community.smartthings.com/t/samsung-smart-tv-control-with-smartthings-webcore/166506/12)
