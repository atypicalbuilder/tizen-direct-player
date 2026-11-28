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
| 3 | Play from the app | Every Play and Resume button in the app does the same: it plays on the TV and wakes it first if needed. |
| 4 | Same look and feel | The app uses the same design language as the TV app: ink background, amber for your progress, white for focus and press, the same type ramp, glyphs, gradients and card art. Screens are laid out for touch rather than the remote. |
| 5 | Home Wi-Fi only | Controls work only on the Wi-Fi the TV is on. Away from home, the app shows "Not on your home Wi-Fi" and disables wake and play. |
| 6 | AI assistant | Speak or type: "resume Invincible", "play season 3 episode 4", "the new episode", "something light for tonight", "pause", "turn subtitles off". Gemini understands the request and calls the app's functions (see AI). |

## Play on TV, step by step

The phone runs this sequence, the same way from a notification, a button or the assistant:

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

## AI

### One set of functions, three callers

The app defines its abilities once, as Kotlin functions with clear descriptions:

| Function | What it does |
|---|---|
| `playOnTv(title?, season?, episode?, mode)` | Runs Play on TV. `mode` is resume, episode, latest, next or restart. |
| `resumeLast()` | Resumes the last thing watched. |
| `searchShows(query)` | Searches the library first, then the catalogs. Returns candidates. |
| `newEpisodes()` | Lists the new episodes of your shows. |
| `continueWatching()` | Lists Continue watching. |
| `controlPlayback(action, seconds?)` | Pause, resume, stop, next episode, skip forward or back. |
| `setSubtitles(state)` | Subtitles on, off, or a language. |
| `tvStatus()` | Says whether the TV is off, on or playing, and what. |

Inside each function, title matching is ordinary code, not the model. Your library comes first, ranked by recent
activity, then catalog search. Matching combines words, sound-alike and spelling-distance scores, so mis-heard
spellings like "invinsible" still find the show. The model only has to pass along what you said.

Three callers use the same functions:

1. **Inside the app, on the phone: Gemini Nano** through the ML Kit GenAI Prompt API.
   - The model is part of Android's AICore system service, not our app. Google lists the S26 series as supported, and
     our app adds only the ML Kit library.
   - Direct function calling needs Gemini Nano 4. Google currently lists that for newer foldables, not for the S26. On
     the S26 we therefore ask Nano for a typed request object (ML Kit structured output), check it against the
     function list and run it.
   - Phase 0 confirms what the phone actually has. ML Kit reports feature status, the base model name and whether
     structured output is available.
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

## Changes on the TV side (Tizen first, Android TV the same way)

- **API on the LAN.** Today the agent API listens only on `127.0.0.1:45551`, and the Mac reaches it through `sdb`.
  Add a second listener on the TV's LAN address. It accepts only phone keys, which carry the `playback` and `library`
  scopes and never `admin`. Requests stay signed with HMAC, timestamped and protected against replay
  (`core/Api/ApiAuth.cs`), as they are today.
- **Pairing by QR code.** A new "Pair a phone" entry in Settings shows a QR code holding the TV's address, MAC, app ID,
  and a new key ID and secret. You scan it once with the phone, so the secret never crosses the network, and you can
  revoke the phone later from the same screen. This is new UI, so it gets a mock first.
- **No new playback commands.** `status`, `playback.play`, pause, resume, seek, next, stop and subtitle selection
  already cover the functions above.
- **Android TV (the TCL), later.** Google TV boxes ignore Wake-on-LAN in deep standby and have no Samsung port 8001.
  The Android TV Remote protocol (pairing with a code) can turn the TV on and open an app by link. It is unverified,
  so it gets its own spike once the Samsung path works.

## Phone app architecture

- **Kotlin with Jetpack Compose,** in `phone/` (a Gradle project). The earlier choice was a .NET app reusing `core/`.
  AI from day one changes that, because the pieces it needs are Kotlin-first:
  - AppFunctions needs Kotlin source and its KSP compiler;
  - ML Kit's structured output is also generated from annotated Kotlin classes;
  - Firebase AI Logic and Compose are Kotlin libraries.

  Gluing those into a .NET app would mean a separate Kotlin library, a binding layer and calls back into C#.
- **What is ported from `core/`.** The phone only reads Stremio; watching, and with it every watch-state write,
  happens on the TV. So the port is a small read-only subset:
  - the Stremio link-code sign-in and library read;
  - the new-episode rule behind the TV's "New episodes of your shows" row;
  - the Continue watching order;
  - catalog search on Cinemeta and the installed add-ons.

  Shared test fixtures run against both the C# core and the Kotlin port, so the two can't drift apart unnoticed.
- **Look and feel.** A Kotlin theme file is generated from `UiTheme`/`UiScale`, so there is one source for colours and
  type. The glyph PNGs in `probe/shared/res/ui` are reused as they are.
- **Schedule.** Two daily WorkManager jobs, each needing the network. Each job checks the library, works out the new
  episodes, skips ones already announced and posts the notifications.
- **Home network.** Pairing records the Wi-Fi network: its name and router ID, which needs the location permission
  once, "while using the app". The TV's address is refreshed from Samsung's 8001 answer, and its MAC is stored for
  Wake-on-LAN.
- **Merge gate.** `scripts/check-all.sh` gains a phone build and test step when the Android SDK is present. The Tizen
  build is untouched.

## Screens (mocks first, for your approval)

- **Home:** Continue watching, New episodes, Your shows, For you. A slim TV bar at the top shows the TV's state (off,
  on, or playing "Invincible S3:E3 · 17:50") with play/pause. A mic and search field open the assistant.
- **Title page:** the backdrop, Play on TV / Resume on TV, and the episode list with watched ticks and progress.
- **Assistant sheet:** live transcript, the understood request, what happens next, and the Stop chip.
- **Remote sheet** (from the TV bar): play/pause, back and forward 10 s, next episode, subtitles.
- **Settings:** the paired TV, notification times, assistant (on-device only, or on-device plus cloud).

## Phases

0. **Spikes on real devices (no UI):**
   - Wake-on-LAN from the phone, then the Samsung launch of our sideloaded app ID on the RU7100, timing standby to
     app ready.
   - The TV API on the LAN with a phone key.
   - On the S26: the offline speech recognizer, and what ML Kit reports (Prompt API status, the Nano version,
     structured output, function calling).
   - A hello-world AppFunction listed and executed through adb.
   - A cloud Gemini call with function calling, once your Firebase project exists.
1. **TV side:** the LAN listener, the pairing screen (mock first), and the wake-and-launch handshake.
2. **Phone core:** the Kotlin project, the Stremio read and its fixtures, new episodes, the twice-daily job,
   notifications with Play on TV, the full Play on TV sequence, and the function set (exposed as AppFunctions too).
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
- Speech: [SpeechRecognizer reference](https://developer.android.com/reference/android/speech/SpeechRecognizer)
- Samsung launch endpoint (field reports, verify on the RU7100): [Samsung developer forum](https://forum.developer.samsung.com/t/does-samsung-tv-actually-support-dial/7478), [SmartThings community](https://community.smartthings.com/t/samsung-smart-tv-control-with-smartthings-webcore/166506/12)
