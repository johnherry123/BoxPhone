# tools/

| File | Tracked in git | Purpose |
|------|----------------|---------|
| `scrcpy-server.jar` | yes | Build input, copied next to the server (`tools/scrcpy-server.jar`) |
| `sockstun.apk` | yes | hev-socks5-tunnel helper for the *unrooted* VPN fallback only |
| `ffmpeg/*.dll` | **no** (`.gitignore`) | FFmpeg **7.1.x shared** build. FFmpeg.AutoGen only ships bindings, without these DLLs the vision pipeline runs in "stub mode" |
| `sing-box` | **no** | Root kernel-redirect tunnel binary (android-arm64) |

## FFmpeg (required for Vision / Shopee error detection)

Download `ffmpeg-7.1.1-full_build-shared.zip` from
<https://github.com/GyanD/codexffmpeg/releases/tag/7.1.1>, copy `bin/*.dll`
(`avcodec-61`, `avutil-59`, `swscale-8`, `swresample-5`, `avformat-61`, `avfilter-10`, `avdevice-61`, `postproc-58`)
into `tools/ffmpeg/`. The server csproj copies them to `bin/.../ffmpeg/` and the decoder searches, in order:

1. `BOXPHONE_FFMPEG_DIR` environment variable
2. `./ffmpeg` and `./runtimes/win-x64/native` next to the server
3. `<repo>/tools/ffmpeg`
4. any directory on `PATH`

The version **must be 7.1.x** (matches `FFmpeg.AutoGen 7.1.1`).
