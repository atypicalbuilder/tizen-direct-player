# Samsung RU7100 (Tizen 5.0) Hardware & Runtime Capabilities

Practical engineering reference of verified hardware, OS, and SDK constraints on the Samsung RU7100 (2019 4K Smart TV, Tizen 5.0, 32-bit ARMv7, Mali GPU). Check this document before designing new TV-side features so we do not rediscover platform dead ends on device.

## Multimedia Decoding & Playback

- **Primary video playback (`AVPlay`):** Use Samsung's hardware `AVPlay` pipeline for main playback and trailers (`probe/Tizen/Player/TizenPlayerBackend.cs`, `probe/Tizen/Trailer/`). Casting, FFmpeg, transcoding, or remuxing on a host machine are outside the playback path.
- **No `Tizen.Multimedia.MediaCodec`:** Calling `MediaCodec` throws `PlatformNotSupportedException` on the RU7100. Do not design raw packet decoding or custom hardware-decoder pipelines around it.
- **`MetadataExtractor` is local-only:** `Tizen.Multimedia.MetadataExtractor` rejects HTTP URLs (it only accepts a local file path or `byte[]` buffer).
- **Seek-bar scene previews (`ThumbnailExtractor` + `JpegEncoder`):**
  - `ThumbnailExtractor.ExtractAsync(localPath, new Size(320, 180))` runs in a software decode path concurrently with `AVPlay` without stalling or contending with the hardware video decoder (`probe/Tizen/TizenSeekFrameDecoder.cs`).
  - Feed it a self-contained mini-MKV containing at least **4 video frames** starting at a keyframe (including B-frame reordering; built by `core/Playback/Matroska/MatroskaSeekIndex.cs`). Single-frame mini-MKVs are unreliable for B-frame H.264/HEVC streams.
  - Measured on-TV timings at 320×180: **~140 ms** while paused, **~580 ms** while AVPlay is actively playing; `JpegEncoder` (`ColorSpace.Rgb888`, quality 75) encodes the extracted thumbnail in **< 10 ms**.
- **Embedded subtitles:** AVPlay's embedded subtitle callback strips ASS/SSA formatting (no style table, cues truncated around ~110 characters) and only delivers cues at presentation time (so embedded tracks cannot be pre-read as a reference for subtitle alignment). Rich ASS/SSA tracks are parsed directly from the Matroska byte stream and rendered in the app's own subtitle layer.
- **Trailers:** Prefer direct H.264 + AAC MP4 streams (IMDb GraphQL `primaryVideos`, 1080p/720p, never below 480p) played directly by AVPlay.

## Packaging, Runtime & Networking Limits

- **No bundled native libraries or helper executables:** Under the developer signing profile, `DllImport` of a bundled `.so` (in `lib/` or `bin/`) fails with `"failed to map segment from shared object"`, bundled helper executables fail with `"Permission denied"`, and the package installer rejects managed assemblies that P/Invoke system libraries such as `libc.so.6`. All TV-side engines (including uTP / BEP 29, Matroska parsing, and ASS parsing) must be pure managed C#.
- **No `System.Net.HttpListener`:** Its managed accept loop crashes the process mid-playback with an unhandled `ArgumentNullException` in `HttpEndPointListener.ProcessAccept` on a thread-pool thread. All TV HTTP listeners (torrent media endpoint, agent API, trailer manifest server) must run on `core/Net/MiniHttpServer.cs` over raw sockets.
- **Compiler & dependency pins:**
  - Target framework: `tizen50` (`Tizen.NET.Sdk/1.2.1`, `TizenNetPackageVersion` `5.0.0.14629`).
  - Shared code must stay on **C# 8.0** with **no default interface methods**.
  - **Newtonsoft.Json 12.0.x** (`12.0.3` in `core/Core.props`): Tizen 5.0 ships `Newtonsoft.Json` 12.0.0.0 in the platform framework and always binds to it at runtime; building `probe/` against 13.x crashes at startup with `FileLoadException`.
- **No on-TV code hot reload:** Samsung's launcher only executes assemblies inside the signed, installed `.tpk` (`Assembly.Load(byte[])` and side-loaded DLLs are rejected). Iterate UI/logic in `preview/` on the Mac or with remote UI dev mode (`scripts/tv-dev.sh --remote-ui` + `devhost/`), and reinstall via `scripts/tv-dev.sh` when painter or player code changes.

## UI & Graphics (ElmSharp and NUI / DALi)

- **No WebP decoding:** The RU7100 cannot decode WebP images. Request JPEG/PNG variants (e.g. `?format=jpg` on Cinemeta's `images.metahub.space`); fall back to text cards when a host only returns WebP.
- **ElmSharp `Image` widget does not render:** ElmSharp's managed `Image` widget loads files silently without drawing pixels. The ElmSharp painter uses raw `EvasImage` for posters, shapes, and gradients.
- **NUI (`Tizen.NUI` / DALi OpenGL ES, `-p:UseNui=true`) 60 fps painter quirks (`probe/Tizen/Nui/NuiFramePainter.cs`):**
  - **Never show an unready `ImageView` on Mali:** Showing an `ImageView` whose `LoadingStatus != LoadingStatusType.Ready` samples whatever texture was last bound on GL texture unit 0, causing corrupted/wrong-image flashes. Wait for `ResourceReady` and check `LoadingStatus == Ready` before revealing.
  - **Hidden `ImageView` defers decode:** On Tizen 5.0, keeping a loading `ImageView` hidden (`Hide()`) can prevent DALi from uploading the texture or ever firing `ResourceReady`. Keep it attached and `Show()`n at `Opacity = 0f` until `ResourceReady` fires, with a timeout safety valve that releases launch accounting without revealing an unready texture.
  - **Fitting mode:** Use `FittingModeType.ShrinkToFit` with explicit aspect-preserving `DesiredWidth`/`DesiredHeight` (and `PixelArea` for cover crops); `ScaleToFill` crops wide logos down to their center strip.
  - **Single reusable GPU `Animation`:** Batch all moving views into one reusable `Animation` instance instead of allocating/disposing native `Animation` objects per paint, and never dispose it inside its `Finished` handler.
  - **Card video hole & letterbox bars:** To punch a transparent card-trailer hole through an opaque background, attach a custom `Shader` quad with `BlendMode = 0` (`BlendMode.Off` / COPY writing `vec4(0,0,0,0)`). On the full-screen player, paint explicit black letterbox bars behind all UI nodes so the transparent window does not reveal the TV launcher in the letterbox margins.
  - **Rounded corners:** Prefer a single hollow 9-patch `NPatchVisual` (`BorderOnly = true`) overlay per rounded card rather than 4 separate corner objects, and only show it once the card image is `Ready`.
  - **Navigation smoothness:** Reuse painter objects, never decode/load images on the UI thread during key repeats, and defer heavy work (backdrop swaps, trailers, popped cards) until focus rests.

## Storage & Network

- **App storage partition:** ~946 MB total with only **~100 MB free** on the RU7100. Disk caching of full torrents does not fit. Torrent streaming uses a bounded rolling **in-RAM cache (default 160 MB)** (`probe/Sources/RollingPieceWriter.cs`) that keeps a small window behind the playhead and buffer ahead, evicts played pieces, pauses downloads when buffered, and re-fetches on far seeks.
- **Network throughput & peers:** Even on a gigabit home WAN, the RU7100's own **~100 Mbps Ethernet** NIC and CPU are the bottleneck. Size source racing and quality selection to measured TV throughput, leave headroom under the NIC ceiling, and allow generous tit-for-tat upload.
- **uTP (BEP 29):** Implemented in pure managed C# and plugged into MonoTorrent (because native librqbit/libtorrent/Go engines cannot load on the TV).
