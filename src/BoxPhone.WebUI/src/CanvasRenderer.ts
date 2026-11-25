// ===========================================================================
// BoxPhone WebUI — Canvas Renderer (rAF-based, GPU blit)
// ===========================================================================

export class CanvasRenderer {
  private canvas: HTMLCanvasElement;
  private ctx: CanvasRenderingContext2D | OffscreenCanvasRenderingContext2D | null = null;
  private pendingFrame: VideoFrame | null = null;
  private rafId: number | null = null;
  private lastFrameTs = 0;

  // Latency display
  public displayedFps  = 0;
  public displayedLatMs = 0;
  private frameCount = 0;
  private fpsTimer   = performance.now();

  constructor(canvas: HTMLCanvasElement) {
    this.canvas = canvas;
    this.ctx    = canvas.getContext('2d', { alpha: false, desynchronized: true });
    this.startRenderLoop();
  }

  /**
   * Nhận VideoFrame đã decode từ H264WebCodecsDecoder.
   * Thay thế frame cũ nếu chưa được render (drop frame cũ).
   */
  onFrame(frame: VideoFrame): void {
    // Drop frame cũ chưa được render
    if (this.pendingFrame) {
      this.pendingFrame.close();
    }
    this.pendingFrame = frame;
  }

  private startRenderLoop(): void {
    const render = () => {
      this.rafId = requestAnimationFrame(render);

      if (!this.pendingFrame || !this.ctx) return;

      const frame = this.pendingFrame;
      this.pendingFrame = null;

      // Resize canvas nếu cần
      if (this.canvas.width !== frame.displayWidth || this.canvas.height !== frame.displayHeight) {
        this.canvas.width  = frame.displayWidth;
        this.canvas.height = frame.displayHeight;
      }

      // GPU blit (VideoFrame → Canvas, hardware path)
      (this.ctx as CanvasRenderingContext2D).drawImage(frame as unknown as CanvasImageSource, 0, 0);
      frame.close(); // PHẢI close để tránh GPU memory leak

      // FPS counter
      this.frameCount++;
      const now = performance.now();
      if (now - this.fpsTimer >= 1000) {
        this.displayedFps  = this.frameCount;
        this.frameCount    = 0;
        this.fpsTimer      = now;
      }
    };

    this.rafId = requestAnimationFrame(render);
  }

  destroy(): void {
    if (this.rafId !== null) cancelAnimationFrame(this.rafId);
    if (this.pendingFrame) this.pendingFrame.close();
  }
}

