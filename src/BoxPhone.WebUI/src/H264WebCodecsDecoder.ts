// ===========================================================================
// BoxPhone WebUI — H.264 WebCodecs Decoder (GPU decode, OffscreenCanvas)
// ===========================================================================

export interface FrameReadyCallback {
  (frame: VideoFrame): void;
}

/**
 * Decodes H.264 NAL units using the WebCodecs VideoDecoder API (GPU).
 * Consumer registers onFrame callback, runs on a Worker for OffscreenCanvas support.
 */
export class H264WebCodecsDecoder {
  private decoder: VideoDecoder | null = null;
  private onFrame: FrameReadyCallback;
  private initialized = false;
  private pendingFrames: EncodedVideoChunk[] = [];

  constructor(onFrame: FrameReadyCallback) {
    this.onFrame = onFrame;
  }

  async init(): Promise<void> {
    if (this.initialized) return;

    const config: VideoDecoderConfig = {
      codec: 'avc1.42E01E',          // H.264 Baseline — scrcpy default
      hardwareAcceleration: 'prefer-hardware', // GPU decode
      optimizeForLatency: true,       // Giảm latency buffer
    };

    // Kiểm tra support
    const support = await VideoDecoder.isConfigSupported(config);
    if (!support.supported) {
      // Fallback: try High profile
      config.codec = 'avc1.640028';
    }

    this.decoder = new VideoDecoder({
      output: (frame) => {
        this.onFrame(frame);
        // QUAN TRỌNG: close frame sau khi vẽ để giải phóng GPU memory
        // Frame sẽ được close trong CanvasRenderer
      },
      error: (err) => {
        console.error('[H264Decoder] Error:', err);
        // Reset decoder khi lỗi (thường sau key frame sẽ hồi phục)
        this.reset();
      }
    });

    await this.decoder.configure(config);
    this.initialized = true;

    // Drain pending frames
    for (const chunk of this.pendingFrames) {
      this.decoder.decode(chunk);
    }
    this.pendingFrames = [];
  }

  /**
   * Nhận binary frame từ WebSocket.
   * Frame format: [8 bytes timestamp uint64 LE] [1 byte isKeyFrame] [N bytes NAL data]
   */
  pushNalBuffer(buffer: ArrayBuffer): void {
    if (buffer.byteLength < 9) return;

    const view      = new DataView(buffer);
    // Timestamp: uint64 → JavaScript BigInt → Number (đủ dùng vì PTS nhỏ)
    const ptsBigInt = view.getBigUint64(0, true); // little-endian
    const pts       = Number(ptsBigInt);
    const isKey     = view.getUint8(8) === 1;
    const nalData   = new Uint8Array(buffer, 9);

    const chunk = new EncodedVideoChunk({
      type:      isKey ? 'key' : 'delta',
      timestamp: pts,
      data:      nalData,
    });

    if (!this.initialized || this.decoder?.state !== 'configured') {
      if (isKey) {
        // Chờ init xong rồi gửi key frame đầu tiên
        this.pendingFrames.push(chunk);
        this.init().catch(console.error);
      }
      return;
    }

    try {
      this.decoder!.decode(chunk);
    } catch (e) {
      console.warn('[H264Decoder] decode error:', e);
    }
  }

  reset(): void {
    try { this.decoder?.close(); } catch { /* ignore */ }
    this.decoder      = null;
    this.initialized  = false;
    this.pendingFrames = [];
  }

  destroy(): void {
    this.reset();
  }
}

