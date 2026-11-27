# Android TV / Google TV target (plan)

Status: plan, not started. Branch `feat/android-tv`.

The same app on Android TV and Google TV televisions and sticks, next to the Tizen build. Same screens, same playback
engine, same agent API. Only the platform layer is new. The rules that hold on the RU7100 hold here too: the TV fetches
and plays media directly from the source, the Mac is never in the playback path, and the remote and the API drive the
same player.

## First device

TCL Smart TV Pro (Google TV built in), measured over adb:

| | |
|---|---|
| System | Android TV 14 (API 34) |
| Chip | MediaTek MT9689, 4 cores, **32-bit userland only** (`armeabi-v7a`) |
| Memory | 2.4 GB, ~0.9 GB available with the TV idle |
| Storage | 45 GB free |
| Screen | 3840 × 2160 at 60 Hz, HDR10 / HLG / Dolby Vision. Apps draw at 1920 × 1080, video plays at 4K |
| Video decoders (hardware) | H.264, HEVC, AV1, VP9, VVC, MPEG-2, VC-1, Dolby Vision |
| Audio output | PCM, AC3, E-AC3, E-AC3 JOC (Atmos), DTS, DTS-HD, AC4 accepted by the TV's audio path (passthrough) |
| Sideloading | `adb` over Wi-Fi with a pairing code; installs are permanent |

Compared with the RU7100, this device has more codecs (AV1, Dolby Vision, DTS), room for a disk cache and a stock
player stack (Media3) that reads MKV, but less spare RAM and a slower UI thread than a phone. The performance rules
for the UI apply unchanged.

## What carries over unchanged

Everything that already builds on plain .NET for `preview/` and `tests/`:

- `core/**` (imported with `core/Core.props`): view-models, layout, `UiAnimator`, playback session, source ranking,
  subtitles and alignment, add-ons, Stremio account and library, trailers lookup, agent API on `MiniHttpServer`,
  `FileKeyValueStore`, and discovery once `feat/tv-discovery` is merged.
- `probe/**` except `Program.cs` and `probe/Tizen/**` (the same exclusion `preview/Preview.csproj` and
  `tests/Core.Tests.csproj` use): MonoTorrent opener, managed uTP, rolling piece writer, deadline picking,
  `TorrentMediaServer`, web seeds, Stremio add-on client, text subtitles.
- `probe/shared/res/ui` glyph PNGs and `launch.wav`.

Constraints that stay: core keeps C# 8.0 with no default interface methods, because Tizen still compiles it. The
Android project uses the same Newtonsoft.Json 12.0.x as Tizen (it could take 13, but one version keeps behaviour the
same on both TVs).

## What is new

One project, `android/` (`net10.0-android`, `SupportedOSPlatformVersion` 26, `RuntimeIdentifiers` `android-arm`, with
`android-arm64` added for sticks that have a 64-bit userland). Each piece replaces a Tizen file:

| Android piece | Replaces | Notes |
|---|---|---|
| `MainActivity` + `AndroidUiHost` | `probe/Program.cs` composition, `TvUiHost` | Builds `AppHost` with an `AppPlatform`, runs the frame loop on `Choreographer` while `UiAnimator.IsAnimating`, posts work with a `Handler` (`IUiDispatcher`), pauses and saves on `onStop` like Home/Source on Tizen (`onPause` only hides the trailer: it also fires for overlays such as Assistant) |
| `CanvasFramePainter` | `ElmFramePainter` | A full-screen `View` drawing `UiFrame` nodes with `android.graphics` (Skia underneath): rounded rects, `LinearGradient`, bitmaps with crop/contain, tinted glyphs, shadows, text with `StaticLayout`. The view scales the 1920 × 1080 frame to the surface. Paint objects, text layouts and bitmaps are cached by node key and reused; nothing is created per frame for a node that did not change |
| `AndroidImageLoader` | EvasImage loading in the painter | Uses the shared `PosterCache` for downloads; decodes on a worker thread with `inSampleSize` to the node size, never on the UI thread during navigation |
| `AndroidKeys` | `RemoteKey.FromTizen` | `KeyEvent` codes → `RemoteKey` (D-pad, Center/Enter, Back, media keys, channel keys, colour keys). Back is consumed by the app; Home leaves it |
| `Media3PlayerBackend` | `TizenPlayerBackend` | ExoPlayer through the `Xamarin.AndroidX.Media3.*` bindings (1.11.x). Implements `IPlayerBackend`, `ISubtitleCapablePlayer`, `IVideoAreaPlayer`, `IInterruptiblePlayer`, `IVideoFormatSource`. Plays the same local `TorrentMediaServer` URL AVPlay plays today and direct HTTP sources. Embedded subtitle cues go through `onCues` into the app's own subtitle layer (never ExoPlayer's renderer), so style, size and ±30 s timing work as on Tizen. Audio passthrough comes from Media3's audio capabilities; tunnelled playback is tried for 4K |
| Video under the UI | Tizen video hole | A `SurfaceView` for the player below the transparent painter view, resized for `SetVideoArea` |
| `Media3TrailerPlayer` | `TizenTrailerPlayer` | A second ExoPlayer in its own surface for card and header trailers; same idle, sound and one-at-a-time rules. If the chip refuses two video decoders, the trailer yields while a title plays, as today |
| `AndroidLaunchSound` | `LaunchSound` | `SoundPool` with the same wav |
| Manifest and launcher | `tizen-manifest.xml`, icon | `LEANBACK_LAUNCHER` category, `android.software.leanback` and `touchscreen` not required, `INTERNET`. Android TV needs a 320 × 180 launcher banner built from the approved amber mark (shown as a mock before it ships) |
| `scripts/android-dev.sh` | `scripts/tv-dev.sh` | Build → install with `adb install -r` → launch → forward the API port → wait for the API |

Estimated size: about 2,500 lines, against ~3,500 for the Tizen layer (Canvas and Media3 do more for us than
ElmSharp and AVPlay).

## Storage and cache

App data lives in the app's internal files folder with the same layout (`store/`, `media/`, `posters/`). The rolling
RAM cache stays the default (160 MB). With 45 GB free, disk mode is allowed here: free space is checked first, and a
movie still never fills storage.

## Agent API and MCP

The API runs on `MiniHttpServer` inside the app process as on Tizen, so it is up while the app runs. On the LAN it is
reached directly; during development `adb forward tcp:45551 tcp:45551` gives the same loopback URL the MCP server
uses with the Tizen TV. No background service in v1.

## Phases

Each phase ends with a check on the TCL, not only on the Mac.

1. **Toolchain and skeleton.** Install the .NET `android` workload and a JDK 17 on the Mac (the Android SDK is
   already there). `android/` builds with core and the probe sources, launches from the Google TV home row, paints a
   test frame and logs startup time. Proves the 32-bit Mono runtime, MonoTorrent and `MiniHttpServer` start on the
   chip.
2. **Screens and remote.** `CanvasFramePainter`, image loading and keys. All screens from core render on the TV and
   match the Mac preview. Holding and flicking arrows across rows stays smooth, measured with frame timings
   (`dumpsys gfxinfo` and the app's own `UiPerf` counters).
3. **Playback.** `Media3PlayerBackend` and the video surface. Torrent and HTTP sources play from the TV with the
   Mac asleep: start under 10 s on a few real titles (target 3–5 s), an uncached seek, embedded and external
   subtitles in the app layer, audio track switching, resume, next episode.
4. **Trailers and finish.** Trailer player, launch sound, banner, settings parity, agent API and MCP against the
   TV.

## Open questions

- **Updates on a TV the developer can't reach.** Wireless debugging needs someone at the TV after a reboot or a
  network change. Options: an in-app updater that downloads a newer APK from a URL we control and asks for one press
  on Install, or reinstalling over adb on visits. Not needed until after phase 3.
- **Google TV home integration.** Publishing Continue watching to Google TV's own home row (Watch Next) is possible
  later. Out of v1.
- **64-bit sticks.** Chromecast with Google TV and most newer sticks have a 64-bit userland; the second runtime
  identifier covers them, but they are untested.
