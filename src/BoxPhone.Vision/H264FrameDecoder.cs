// ===========================================================================
// BoxPhone.Vision — H264FrameDecoder
//
// Giải mã luồng NAL H.264 từ ScrcpySession sang OpenCvSharp.Mat sử dụng
// FFmpeg.AutoGen (avcodec + swscale).
//
// Thiết kế:
//   • Double-buffer: slot A và B xoay nhau; Vision Engine luôn đọc slot mới nhất.
//   • ReaderWriterLockSlim: N readers (Vision Engine threads) + 1 writer (decoder).
//   • Giải mã có kiểm soát nhịp: chỉ chạy khi có reader yêu cầu (pull-based).
//   • Raw H.264 SPS/PPS + IDR keyframe replay buffer: lưu để phát lại qua WebSocket.
//   • Không decode sang Mat mỗi frame — chỉ khi VisionEngine gọi GetLatestFrameMat().
//
// Thread-safety:
//   • _codecCtx chỉ được truy cập trong decoder thread (single-threaded write).
//   • Mat slots được bảo vệ bởi ReaderWriterLockSlim.
//   • SPS/PPS buffer được bảo vệ bởi separate lock.
//
// IMPORTANT: unsafe methods are NOT async (C# restriction). The decode loop
// is a regular async Task that calls non-async unsafe helpers synchronously.
// ===========================================================================
using FFmpeg.AutoGen;
using OpenCvSharp;

namespace BoxPhone.Vision;

public enum VideoDecodePolicy
{
    FullRealtime,
    KeyframeThrottled,
    Paused
}

/// <summary>
/// Giải mã luồng raw H.264 NAL units sang khung hình OpenCV Mat (BGR24).
/// Implements IAsyncDisposable — phải gọi await DisposeAsync() để giải phóng
/// tất cả tài nguyên unmanaged (AVCodecContext, AVFrame, SwsContext).
/// </summary>
public sealed class H264FrameDecoder : IAsyncDisposable
{
    private readonly ILogger<H264FrameDecoder>  _log;
    private readonly Channel<H264NalUnit>       _inputChannel;
    private readonly string                     _deviceSerial;

    // ── FFmpeg unmanaged resources (accessed only in non-async methods) ───────
    private IntPtr  _codecCtxPtr;        // AVCodecContext*
    private IntPtr  _yuv420FramePtr;     // AVFrame*
    private IntPtr  _bgrFramePtr;        // AVFrame*
    private IntPtr        _swsCtxPtr;          // SwsContext*
    private int           _swsSrcW;
    private int           _swsSrcH;
    private AVPixelFormat _swsSrcFmt = AVPixelFormat.AV_PIX_FMT_NONE;
    private IntPtr  _packetPtr;          // AVPacket*
    private bool    _stubMode;           // true when codec DLLs unavailable

    // ── Double-buffer Mat (decoded BGR frames) ────────────────────────────────
    private readonly Mat[]               _matSlots        = [new Mat(), new Mat()];
    private volatile int                 _writeSlot       = 0;
    private readonly ReaderWriterLockSlim _frameLock      = new();
    private long                         _decodedFrameCount;

    // ── SPS/PPS + IDR keyframe replay buffer ─────────────────────────────────
    private readonly Lock            _keyframeLock  = new();
    private byte[]?                  _spsPpsBuffer;         // codec extradata (set when SPS/PPS NAL arrives)
    private byte[]?                  _lastIdrBuffer;        // last IDR NAL
    private long                     _lastIdrPts;

    // ── Lifecycle ─────────────────────────────────────────────────────────────
    private CancellationTokenSource?  _cts;
    private Task?                     _decodeLoop;
    private int                       _disposed;

    // Target decode resolution (downscaled for AI — saves CPU on N devices)
    public  int TargetWidth  { get; init; } = 720;
    public  int TargetHeight { get; init; } = 1600;

    // Decode-on-demand throttle: only decode at this FPS for Vision Engine
    public  int VisionFps    { get; init; } = 8;

    /// <summary>
    /// Live decoding policy: FullRealtime (all frames), KeyframeThrottled (SPS/PPS + 1 IDR/3s),
    /// or Paused (no decode — saves ~85-100% CPU when dozens of devices idle on live streams).
    /// </summary>
    public VideoDecodePolicy DecodePolicy { get; set; } = VideoDecodePolicy.FullRealtime;
    private long _lastIdrDecodedTick;

    public bool IsStubMode => _stubMode;
    public static bool IsFfmpegAvailable => _ffmpegLibsLoaded || ResolveFfmpegDirectory() is not null;

    public long DecodedFrameCount => Interlocked.Read(ref _decodedFrameCount);

    public H264FrameDecoder(
        ILogger<H264FrameDecoder> log,
        Channel<H264NalUnit>      inputChannel,
        string                    deviceSerial)
    {
        _log           = log;
        _inputChannel  = inputChannel;
        _deviceSerial  = deviceSerial;
    }

    // -------------------------------------------------------------------------
    // Lifecycle
    // -------------------------------------------------------------------------

    public void Start(CancellationToken externalCt = default)
    {
        if (_decodeLoop is not null) return;

        InitializeFfmpeg();

        _cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        CancellationToken ct = _cts.Token;
        _decodeLoop = Task.Run(() => DecodeLoopAsync(ct), CancellationToken.None);
        _log.LogInformation("[{S}] H264FrameDecoder started (target={W}x{H}, visionFps={F}, stub={Stub}).",
            _deviceSerial, TargetWidth, TargetHeight, VisionFps, _stubMode);
    }

    // -------------------------------------------------------------------------
    // Public read API
    // -------------------------------------------------------------------------

    /// <summary>
    /// Trả về bản sao khung hình BGR mới nhất (thread-safe, non-blocking).
    /// Trả về null nếu chưa có khung hình nào được giải mã.
    /// Caller phải Dispose() Mat sau khi dùng xong.
    /// </summary>
    public Mat? GetLatestFrameMat()
    {
        if (Volatile.Read(ref _disposed) != 0) return null;
        try
        {
            _frameLock.EnterReadLock();
        }
        catch (ObjectDisposedException)
        {
            return null;
        }

        try
        {
            int readSlot = 1 - _writeSlot; // Đọc slot không đang ghi
            var src = _matSlots[readSlot];
            if (src.Empty()) return null;
            return src.Clone(); // Clone để caller sở hữu độc lập
        }
        finally
        {
            _frameLock.ExitReadLock();
        }
    }

    /// <summary>
    /// Encodes the latest decoded BGR frame into a JPEG byte array in memory (thread-safe).
    /// Returns <c>null</c> if no decoded frame is currently available.
    /// </summary>
    public byte[]? TryEncodeLatestJpeg(int quality = 85)
    {
        using var mat = GetLatestFrameMat();
        if (mat is null || mat.Empty()) return null;

        int clampedQuality = Math.Clamp(quality, 30, 100);
        Cv2.ImEncode(".jpg", mat, out byte[] jpgBytes, new ImageEncodingParam(ImwriteFlags.JpegQuality, clampedQuality));
        return jpgBytes is { Length: > 0 } ? jpgBytes : null;
    }

    /// <summary>
    /// Converts raw PNG screenshot bytes (e.g. from <c>screencap -p</c>) into compact JPEG bytes.
    /// </summary>
    public static byte[]? ConvertPngToJpeg(byte[] pngBytes, int quality = 85)
    {
        if (pngBytes is not { Length: > 8 }) return null;
        try
        {
            using var mat = Cv2.ImDecode(pngBytes, ImreadModes.Color);
            if (mat.Empty()) return null;
            int clampedQuality = Math.Clamp(quality, 30, 100);
            Cv2.ImEncode(".jpg", mat, out byte[] jpg, new ImageEncodingParam(ImwriteFlags.JpegQuality, clampedQuality));
            return jpg is { Length: > 0 } ? jpg : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Computes the average BGR channel color standard deviation of the latest decoded frame.
    /// Used in Step 5 of session reset to detect hung solid black/white screens (StdDev ≈ 0).
    /// Returns <c>null</c> if no decoded frame is currently buffered.
    /// </summary>
    public double? TryComputeLatestFrameColorStdDev()
    {
        using var mat = GetLatestFrameMat();
        if (mat is null || mat.Empty()) return null;
        Cv2.MeanStdDev(mat, out _, out Scalar stdDev);
        return (stdDev.Val0 + stdDev.Val1 + stdDev.Val2) / 3.0;
    }

    /// <summary>
    /// Computes the average BGR channel color standard deviation from encoded PNG/JPEG image bytes.
    /// </summary>
    public static double? ComputeImageColorStdDev(byte[] imageBytes)
    {
        if (imageBytes is not { Length: > 8 }) return null;
        try
        {
            using var mat = Cv2.ImDecode(imageBytes, ImreadModes.Color);
            if (mat.Empty()) return null;
            Cv2.MeanStdDev(mat, out _, out Scalar stdDev);
            return (stdDev.Val0 + stdDev.Val1 + stdDev.Val2) / 3.0;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Trả về SPS/PPS + IDR buffer để phát lại qua WebSocket.
    /// Caller KHÔNG cần dispose — buffer là managed byte[].
    /// </summary>
    public (byte[]? SpsPps, byte[]? LastIdr, long IdrPts) GetKeyframeReplayBuffer()
    {
        lock (_keyframeLock)
        {
            return (_spsPpsBuffer?.ToArray(), _lastIdrBuffer?.ToArray(), _lastIdrPts);
        }
    }

    /// <summary>
    /// Byte-level H.264 Annex-B filter for low-CPU farm mode (40-100 devices on TikTok/Shopee Live).
    /// Always keeps SPS(7)/PPS(8), throttles IDR(5) to once every 3000ms, and drops P-frames(1).
    /// </summary>
    public bool ShouldDecodeNalPacket(
        ReadOnlySpan<byte> annexBPacket,
        VideoDecodePolicy policy,
        ref long lastIdrDecodedTick)
    {
        if (annexBPacket.Length < 4) return false;
        if (policy == VideoDecodePolicy.Paused) return false;
        if (policy == VideoDecodePolicy.FullRealtime) return true;

        bool hasIdr = false;
        for (int i = 0; i <= annexBPacket.Length - 4; i++)
        {
            int nalOffset = (annexBPacket[i] == 0 && annexBPacket[i + 1] == 0 && annexBPacket[i + 2] == 1) ? i + 3
                          : (annexBPacket[i] == 0 && annexBPacket[i + 1] == 0 && annexBPacket[i + 2] == 0 && annexBPacket[i + 3] == 1) ? i + 4
                          : -1;
            if (nalOffset == -1 || nalOffset >= annexBPacket.Length) continue;

            int nalType = annexBPacket[nalOffset] & 0x1F;
            if (nalType is 7 or 8) return true;
            if (nalType == 5) hasIdr = true;
        }

        if (hasIdr)
        {
            long now = Environment.TickCount64;
            if (lastIdrDecodedTick == 0 || now - lastIdrDecodedTick >= 3000)
            {
                lastIdrDecodedTick = now;
                return true;
            }
        }
        return false;
    }

    private static bool ContainsSpsOrPps(ReadOnlySpan<byte> annexBPacket)
    {
        for (int i = 0; i <= annexBPacket.Length - 4; i++)
        {
            int nalOffset = (annexBPacket[i] == 0 && annexBPacket[i + 1] == 0 && annexBPacket[i + 2] == 1) ? i + 3
                          : (annexBPacket[i] == 0 && annexBPacket[i + 1] == 0 && annexBPacket[i + 2] == 0 && annexBPacket[i + 3] == 1) ? i + 4
                          : -1;
            if (nalOffset == -1 || nalOffset >= annexBPacket.Length) continue;

            int nalType = annexBPacket[nalOffset] & 0x1F;
            if (nalType is 7 or 8) return true;
        }
        return false;
    }

    // -------------------------------------------------------------------------
    // Decode loop (runs in background Task — NOT unsafe)
    // -------------------------------------------------------------------------

    private async Task DecodeLoopAsync(CancellationToken ct)
    {
        // Throttle: Vision engine needs ~8 FPS, decoder reads all NALs but only
        // converts to Mat every (1000ms / VisionFps) ms.
        long nextDecodeMs = 0;
        long startMs      = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        try
        {
            await foreach (H264NalUnit nal in _inputChannel.Reader.ReadAllAsync(ct))
            {
                if (nal.Data.IsEmpty) continue;

                // Always cache SPS/PPS config packets and IDR keyframes for instant WebSocket replay,
                // even when FFmpeg native libraries are running in stub mode.
                if (nal.IsKeyFrame || nal.PresentationTimestampUs < 0 || ContainsSpsOrPps(nal.Data.Span))
                    CacheIdrFrame(nal);

                if (_stubMode)
                {
                    // Drain NAL units without FFmpeg Mat conversion — stub mode
                    continue;
                }

                if (!ShouldDecodeNalPacket(nal.Data.Span, DecodePolicy, ref _lastIdrDecodedTick))
                {
                    continue;
                }

                // Always feed into codec (needed for keyframe state machine) and drain FFmpeg frame queue
                FeedNalToDecoder(nal);

                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - startMs;
                bool shouldConvert = nowMs >= nextDecodeMs;
                if (ReceiveAndConvertFrame(shouldConvert) && shouldConvert)
                {
                    nextDecodeMs = nowMs + (1000L / Math.Max(1, VisionFps));
                }
            }
        }
        catch (OperationCanceledException) { /* normal shutdown */ }
        catch (Exception ex)
        {
            _log.LogError(ex, "[{S}] H264FrameDecoder loop crashed.", _deviceSerial);
        }
    }

    // -------------------------------------------------------------------------
    // FFmpeg pipeline — these methods are NOT async (C# disallows await+unsafe)
    // -------------------------------------------------------------------------

    // -------------------------------------------------------------------------
    // Native library resolution (FFmpeg.AutoGen ships bindings only, NOT the DLLs)
    // -------------------------------------------------------------------------
    private static readonly object FfmpegInitLock = new();
    private static bool           _ffmpegLibsLoaded;

    internal static string? ResolveFfmpegDirectory(string? baseDir = null, string? envOverride = null)
    {
        baseDir     ??= AppContext.BaseDirectory;
        envOverride ??= Environment.GetEnvironmentVariable("BOXPHONE_FFMPEG_DIR");

        // Match FFmpeg 7.1 ABI (avcodec 61) specifically so incompatible versions on PATH
        // (e.g. scrcpy's avcodec-63.dll without swscale) are never loaded by mistake.
        static bool HasLibs(string? dir) =>
            !string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir) &&
            (File.Exists(Path.Combine(dir, "avcodec-61.dll")) ||
             Directory.GetFiles(dir, "libavcodec*.so.61*").Length > 0 ||
             Directory.GetFiles(dir, "libavcodec.61*.dylib").Length > 0);

        var candidates = new List<string?>
        {
            envOverride,
            Path.Combine(baseDir, "ffmpeg"),
            Path.Combine(baseDir, "runtimes", "win-x64", "native"),
            baseDir,
        };

        // Walk up from the executable looking for <repo>/tools/ffmpeg
        var probe = new DirectoryInfo(baseDir);
        for (int i = 0; i < 8 && probe is not null; i++, probe = probe.Parent)
            candidates.Add(Path.Combine(probe.FullName, "tools", "ffmpeg"));

        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            candidates.Add(dir);

        return candidates.FirstOrDefault(HasLibs);
    }

    internal static void EnsureFfmpegLibrariesLoaded(ILogger log, string serial)
    {
        lock (FfmpegInitLock)
        {
            if (_ffmpegLibsLoaded) return;

            string? dir = ResolveFfmpegDirectory();
            if (dir is null)
                throw new DllNotFoundException(
                    "FFmpeg 7.x shared libraries (avcodec-61.dll, avutil-59.dll, swscale-8.dll, ...) not found. " +
                    "Put them in <repo>/tools/ffmpeg, next to the server in ./ffmpeg, or set BOXPHONE_FFMPEG_DIR.");

            ffmpeg.RootPath = dir;
            DynamicallyLoadedBindings.Initialize();
            _ffmpegLibsLoaded = true;
            log.LogInformation("[{S}] FFmpeg native libraries loaded from {Dir}.", serial, dir);
        }
    }

    private unsafe void InitializeFfmpeg()
    {
        if (TargetWidth <= 0 || TargetHeight <= 0)
        {
            _log.LogWarning("[{S}] Invalid decoder target size {W}x{H} — stub mode.",
                _deviceSerial, TargetWidth, TargetHeight);
            _stubMode = true;
            return;
        }

        // Set FFmpeg binary directory (binaries shipped by FFmpeg.AutoGen NuGet
        // expect ffmpeg DLLs in the same folder as the executable on Windows)
        try
        {
            EnsureFfmpegLibrariesLoaded(_log, _deviceSerial);

            AVCodec* codec = ffmpeg.avcodec_find_decoder(AVCodecID.AV_CODEC_ID_H264);
            if (codec == null)
            {
                _log.LogWarning("[{S}] H.264 codec not found in FFmpeg — stub mode.", _deviceSerial);
                _stubMode = true;
                return;
            }

            AVCodecContext* ctx = ffmpeg.avcodec_alloc_context3(codec);
            if (ctx == null)
            {
                _log.LogWarning("[{S}] avcodec_alloc_context3 failed — stub mode.", _deviceSerial);
                _stubMode = true;
                return;
            }

            // Low-latency flags: single thread, no delay
            ctx->flags        |= ffmpeg.AV_CODEC_FLAG_LOW_DELAY;
            ctx->thread_count  = 1;
            ctx->thread_type   = 0;

            int ret = ffmpeg.avcodec_open2(ctx, codec, null);
            if (ret < 0)
            {
                _log.LogWarning("[{S}] avcodec_open2 failed: {E} — stub mode.", _deviceSerial, AvErr(ret));
                ffmpeg.avcodec_free_context(&ctx);
                _stubMode = true;
                return;
            }

            _codecCtxPtr    = new IntPtr(ctx);
            _yuv420FramePtr = new IntPtr(ffmpeg.av_frame_alloc());
            _bgrFramePtr    = new IntPtr(ffmpeg.av_frame_alloc());
            _packetPtr      = new IntPtr(ffmpeg.av_packet_alloc());

            if (_yuv420FramePtr == IntPtr.Zero || _bgrFramePtr == IntPtr.Zero || _packetPtr == IntPtr.Zero)
            {
                _log.LogWarning("[{S}] Failed to allocate FFmpeg frame/packet buffers — stub mode.", _deviceSerial);
                FreeFfmpegResources();
                _stubMode = true;
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "[{S}] FFmpeg initialization failed — stub mode.", _deviceSerial);
            FreeFfmpegResources();
            _stubMode = true;
        }
    }

    private unsafe void FeedNalToDecoder(H264NalUnit nal)
    {
        if (nal.Data.IsEmpty || _codecCtxPtr == IntPtr.Zero || _packetPtr == IntPtr.Zero) return;

        AVCodecContext* ctx    = (AVCodecContext*)_codecCtxPtr;
        AVPacket*       packet = (AVPacket*)_packetPtr;

        ReadOnlySpan<byte> span = nal.Data.Span;
        fixed (byte* pData = span)
        {
            packet->data = pData;
            packet->size = span.Length;
            packet->pts  = nal.PresentationTimestampUs;
            packet->dts  = nal.PresentationTimestampUs;

            int ret = ffmpeg.avcodec_send_packet(ctx, packet);
            if (ret < 0 && ret != ffmpeg.AVERROR(ffmpeg.EAGAIN))
                _log.LogDebug("[{S}] avcodec_send_packet: {E}", _deviceSerial, AvErr(ret));
        }
        ffmpeg.av_packet_unref(packet);
    }

    private unsafe bool ReceiveAndConvertFrame(bool convertToBgr)
    {
        if (_codecCtxPtr == IntPtr.Zero || _yuv420FramePtr == IntPtr.Zero || _bgrFramePtr == IntPtr.Zero)
            return false;

        AVCodecContext* ctx      = (AVCodecContext*)_codecCtxPtr;
        AVFrame*        yuv420   = (AVFrame*)_yuv420FramePtr;
        AVFrame*        bgrFrame = (AVFrame*)_bgrFramePtr;

        bool convertedAny = false;
        while (true)
        {
            int ret = ffmpeg.avcodec_receive_frame(ctx, yuv420);
            if (ret == ffmpeg.AVERROR(ffmpeg.EAGAIN) || ret == ffmpeg.AVERROR_EOF) break;
            if (ret < 0)
            {
                _log.LogDebug("[{S}] avcodec_receive_frame: {E}", _deviceSerial, AvErr(ret));
                break;
            }

            if (!convertToBgr || convertedAny)
            {
                ffmpeg.av_frame_unref(yuv420);
                continue;
            }

            int srcW   = yuv420->width;
            int srcH   = yuv420->height;
            int rawFmt = yuv420->format;
            if (srcW <= 0 || srcH <= 0 || rawFmt < 0)
            {
                ffmpeg.av_frame_unref(yuv420);
                continue;
            }

            InitOrUpdateSwsContext(srcW, srcH, (AVPixelFormat)rawFmt);

            SwsContext* swsCtx = (SwsContext*)_swsCtxPtr;
            if (swsCtx == null)
            {
                ffmpeg.av_frame_unref(yuv420);
                continue;
            }

            bgrFrame->format = (int)AVPixelFormat.AV_PIX_FMT_BGR24;
            bgrFrame->width  = TargetWidth;
            bgrFrame->height = TargetHeight;
            int bufRet = ffmpeg.av_frame_get_buffer(bgrFrame, 0);
            if (bufRet < 0 || bgrFrame->data[0] == null)
            {
                _log.LogError("[{S}] av_frame_get_buffer failed: {E}", _deviceSerial, AvErr(bufRet));
                ffmpeg.av_frame_unref(yuv420);
                ffmpeg.av_frame_unref(bgrFrame);
                continue;
            }

            ffmpeg.sws_scale(
                swsCtx,
                yuv420->data, yuv420->linesize,
                0, srcH,
                bgrFrame->data, bgrFrame->linesize);

            int bgrStride = bgrFrame->linesize[0];
            WriteBgrToSlot((byte*)bgrFrame->data[0], TargetWidth, TargetHeight, bgrStride);

            ffmpeg.av_frame_unref(yuv420);
            ffmpeg.av_frame_unref(bgrFrame);

            Interlocked.Increment(ref _decodedFrameCount);
            convertedAny = true;
        }

        return convertedAny;
    }

    private unsafe void InitOrUpdateSwsContext(int srcW, int srcH, AVPixelFormat srcFmt)
    {
        SwsContext* existing = (SwsContext*)_swsCtxPtr;

        if (existing != null)
        {
            if (_swsSrcW == srcW && _swsSrcH == srcH && _swsSrcFmt == srcFmt) return;

            ffmpeg.sws_freeContext(existing);
            _swsCtxPtr = IntPtr.Zero;
        }

        SwsContext* newCtx = ffmpeg.sws_getContext(
            srcW, srcH, srcFmt,
            TargetWidth, TargetHeight, AVPixelFormat.AV_PIX_FMT_BGR24,
            ffmpeg.SWS_BICUBIC, null, null, null);

        if (newCtx == null)
        {
            _log.LogError("[{S}] sws_getContext failed (src={W}x{H} {Fmt}).", _deviceSerial, srcW, srcH, srcFmt);
            return;
        }

        _swsSrcW   = srcW;
        _swsSrcH   = srcH;
        _swsSrcFmt = srcFmt;
        _swsCtxPtr = new IntPtr(newCtx);
    }

    private unsafe void WriteBgrToSlot(byte* bgrData, int w, int h, int stride)
    {
        _frameLock.EnterWriteLock();
        try
        {
            var mat = _matSlots[_writeSlot];
            if (mat.Width != w || mat.Height != h)
                mat.Create(h, w, MatType.CV_8UC3);

            long rowBytes = w * 3L;
            long matStep  = mat.Step();
            for (int row = 0; row < h; row++)
            {
                byte* src  = bgrData + row * stride;
                nint  dest = mat.Data + (nint)(row * matStep);
                Buffer.MemoryCopy(src, (void*)dest, rowBytes, rowBytes);
            }

            _writeSlot = 1 - _writeSlot;
        }
        finally
        {
            _frameLock.ExitWriteLock();
        }
    }

    internal void CacheIdrFrame(H264NalUnit nal)
    {
        if (nal.Data.IsEmpty) return;
        byte[] data = nal.Data.ToArray();
        lock (_keyframeLock)
        {
            if (nal.PresentationTimestampUs < 0)
            {
                // Standalone SPS/PPS config packet
                _spsPpsBuffer = data;
                return;
            }

            if (ContainsSpsOrPps(data) && !nal.IsKeyFrame)
            {
                _spsPpsBuffer = data;
                return;
            }

            if (nal.IsKeyFrame)
            {
                _lastIdrBuffer = data;
                _lastIdrPts    = nal.PresentationTimestampUs;
            }
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static unsafe string AvErr(int code)
    {
        byte* buf = stackalloc byte[256];
        ffmpeg.av_strerror(code, buf, 256);
        return new string((sbyte*)buf);
    }

    // -------------------------------------------------------------------------
    // IAsyncDisposable — NOT unsafe; uses helper to free unmanaged resources
    // -------------------------------------------------------------------------

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        if (_cts is not null)
            await _cts.CancelAsync();

        if (_decodeLoop is not null)
        {
            try { await _decodeLoop.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }

        _cts?.Dispose();

        // Free unmanaged FFmpeg resources via non-async unsafe helper
        FreeFfmpegResources();

        // Free managed Mat slots
        _frameLock.EnterWriteLock();
        try
        {
            foreach (var mat in _matSlots) mat.Dispose();
        }
        finally
        {
            _frameLock.ExitWriteLock();
        }
        _frameLock.Dispose();

        _log.LogInformation("[{S}] H264FrameDecoder disposed. Total frames decoded: {N}.",
            _deviceSerial, DecodedFrameCount);
    }

    /// <summary>
    /// Frees all FFmpeg unmanaged pointers. Called synchronously from DisposeAsync
    /// after the decode loop has terminated.
    /// </summary>
    private unsafe void FreeFfmpegResources()
    {
        if (_packetPtr != IntPtr.Zero)
        {
            AVPacket* p = (AVPacket*)_packetPtr;
            ffmpeg.av_packet_free(&p);
            _packetPtr = IntPtr.Zero;
        }
        if (_yuv420FramePtr != IntPtr.Zero)
        {
            AVFrame* f = (AVFrame*)_yuv420FramePtr;
            ffmpeg.av_frame_free(&f);
            _yuv420FramePtr = IntPtr.Zero;
        }
        if (_bgrFramePtr != IntPtr.Zero)
        {
            AVFrame* f = (AVFrame*)_bgrFramePtr;
            ffmpeg.av_frame_free(&f);
            _bgrFramePtr = IntPtr.Zero;
        }
        if (_swsCtxPtr != IntPtr.Zero)
        {
            ffmpeg.sws_freeContext((SwsContext*)_swsCtxPtr);
            _swsCtxPtr = IntPtr.Zero;
        }
        if (_codecCtxPtr != IntPtr.Zero)
        {
            AVCodecContext* ctx = (AVCodecContext*)_codecCtxPtr;
            ffmpeg.avcodec_free_context(&ctx);
            _codecCtxPtr = IntPtr.Zero;
        }
    }
}
