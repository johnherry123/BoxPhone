# tools/

All large or binary device/native runtime assets in `tools/` are excluded from Git tracking via `.gitignore` (see `.gitignore` lines for `tools/ffmpeg/`, `tools/sockstun.apk`, `tools/scrcpy-server.jar`, and `tools/apks/`) so the repository stays lightweight and free of unverified third-party binaries.

| File | Tracked in git | `.gitignore` status | Purpose |
|------|----------------|---------------------|---------|
| `scrcpy-server.jar` | **no** | ignored | Patched scrcpy 5.0.1 server binary required next to server at build/runtime (`tools/scrcpy-server.jar`) |
| `sockstun.apk` | **no** | ignored | `hev-socks5-tunnel` helper for the *unrooted* VPN fallback only |
| `apks/*.apk` | **no** | ignored | Optional helper APKs placed manually on local operator machines |
| `ffmpeg/*.dll` | **no** | ignored | FFmpeg **7.1.x shared** build. `FFmpeg.AutoGen` only ships bindings; without these DLLs, video decode/vision runs in stub mode (`H264FrameDecoder.IsFfmpegAvailable == false`) |
| `sing-box` | **no** | manual binary | Root kernel-redirect tunnel binary (`android-arm64`) |

## FFmpeg (required for Vision / live JPEG frame extraction)

Download `ffmpeg-7.1.1-full_build-shared.zip` from
<https://github.com/GyanD/codexffmpeg/releases/tag/7.1.1>, verify the publisher archive checksum before extracting, and copy `bin/*.dll`
(`avcodec-61`, `avutil-59`, `swscale-8`, `swresample-5`, `avformat-61`, `avfilter-10`, `avdevice-61`, `postproc-58`)
into `tools/ffmpeg/`. The server `.csproj` copies them to `bin/.../ffmpeg/` and the decoder searches, in order:

1. `BOXPHONE_FFMPEG_DIR` environment variable
2. `./ffmpeg` and `./runtimes/win-x64/native` next to the server
3. `<repo>/tools/ffmpeg`
4. any directory on `PATH`

The version **must be 7.1.x** (matches `FFmpeg.AutoGen 7.1.1`). Only place DLLs from verified release archives because native binaries execute directly in the server process address space (`AllowUnsafeBlocks` is scoped strictly to `BoxPhone.Vision`).
