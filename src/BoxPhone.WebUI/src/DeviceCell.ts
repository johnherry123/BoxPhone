// ===========================================================================
// BoxPhone WebUI — Device Cell Component
// 1 ô = 1 canvas + header + footer + input capture
// ===========================================================================
import { H264WebCodecsDecoder } from './H264WebCodecsDecoder.js';
import { CanvasRenderer }       from './CanvasRenderer.js';
import type { HubConnection }   from '@microsoft/signalr';

export interface DeviceSnapshot {
  serial:                 string;
  state:                  string;
  currentProxyIp:         string;
  currentProxyLatencyMs:  number;
  activeWorkflowId:       string;
  workflowStepIndex:      number;
  lastActivityUtc:        string;
  circuitBreakerTripCount: number;
}

export class DeviceCell {
  private serial:   string;
  private hub:      HubConnection;
  private decoder:  H264WebCodecsDecoder;
  private renderer: CanvasRenderer;
  private ws:       WebSocket | null = null;

  readonly element: HTMLDivElement;
  private canvas:   HTMLCanvasElement;
  private ipLabel:  HTMLSpanElement;
  private statusDot: HTMLSpanElement;
  private latLabel: HTMLSpanElement;

  // Input state
  private isMouseDown   = false;
  private lastNormX     = 0;
  private lastNormY     = 0;

  constructor(serial: string, hub: HubConnection, accessToken: string) {
    this.serial = serial;
    this.hub    = hub;

    // Build DOM
    this.element = document.createElement('div');
    this.element.className = 'device-cell';
    this.element.dataset['serial'] = serial;

    const header = document.createElement('div');
    header.className = 'device-header';

    const serialSpan = document.createElement('span');
    serialSpan.className   = 'device-serial';
    serialSpan.textContent = serial.slice(-8); // Hiện 8 ký tự cuối

    this.ipLabel = document.createElement('span');
    this.ipLabel.className   = 'device-ip';
    this.ipLabel.textContent = '---';

    this.statusDot = document.createElement('span');
    this.statusDot.className = 'status-dot';

    this.latLabel = document.createElement('span');
    this.latLabel.style.fontSize   = '0.65rem';
    this.latLabel.style.color      = '#8b949e';
    this.latLabel.textContent      = '';

    header.append(serialSpan, this.ipLabel, this.statusDot, this.latLabel);

    const wrapper = document.createElement('div');
    wrapper.className = 'canvas-wrapper';

    this.canvas = document.createElement('canvas');
    this.canvas.width  = 540; // Hiển thị 1/2 độ phân giải để tiết kiệm bandwidth
    this.canvas.height = 1110;
    wrapper.appendChild(this.canvas);

    const footer = document.createElement('div');
    footer.className = 'device-footer';
    footer.append(
      this.makeBtn('Rotate IP', () => hub.invoke('TriggerIpRotation', serial)),
      this.makeBtn('Stop', () => hub.invoke('StopWorkflow', serial)),
      this.makeBtn('Reset CB', () => hub.invoke('ResetCircuitBreaker', serial), true)
    );

    this.element.append(header, wrapper, footer);

    // Init decoder + renderer
    this.renderer = new CanvasRenderer(this.canvas);
    this.decoder  = new H264WebCodecsDecoder((frame) => this.renderer.onFrame(frame));

    // Connect video WebSocket
    this.connectVideo(accessToken);

    // Setup mouse input capture
    this.setupInputCapture();
  }

  // ---- Video stream -------------------------------------------------------

  private connectVideo(token: string): void {
    const wsUrl = `${location.protocol === 'https:' ? 'wss' : 'ws'}://${location.host}/ws/video/${this.serial}?access_token=${token}`;
    this.ws = new WebSocket(wsUrl);
    this.ws.binaryType = 'arraybuffer';

    this.ws.onopen    = () => console.log(`[${this.serial}] Video WS connected.`);
    this.ws.onclose   = () => { console.warn(`[${this.serial}] Video WS closed. Reconnecting...`); setTimeout(() => this.connectVideo(token), 2000); };
    this.ws.onerror   = (e) => console.error(`[${this.serial}] Video WS error`, e);
    this.ws.onmessage = (e: MessageEvent<ArrayBuffer>) => {
      this.decoder.pushNalBuffer(e.data);
    };
  }

  // ---- Input capture ------------------------------------------------------

  private setupInputCapture(): void {
    this.canvas.addEventListener('mousedown', (e) => {
      this.isMouseDown = true;
      const [nx, ny] = this.normalizeCoords(e);
      this.lastNormX = nx;
      this.lastNormY = ny;
      this.hub.invoke('SendTouch', this.serial, nx, ny, 'begin').catch(console.error);
      e.preventDefault();
    });

    this.canvas.addEventListener('mousemove', (e) => {
      if (!this.isMouseDown) return;
      const [nx, ny] = this.normalizeCoords(e);
      // Throttle: chỉ gửi nếu delta > 0.5% màn hình
      if (Math.abs(nx - this.lastNormX) > 0.005 || Math.abs(ny - this.lastNormY) > 0.005) {
        this.lastNormX = nx;
        this.lastNormY = ny;
        this.hub.invoke('SendTouch', this.serial, nx, ny, 'move').catch(console.error);
      }
      e.preventDefault();
    });

    const endTouch = (e: MouseEvent) => {
      if (!this.isMouseDown) return;
      this.isMouseDown = false;
      const [nx, ny] = this.normalizeCoords(e);
      this.hub.invoke('SendTouch', this.serial, nx, ny, 'end').catch(console.error);
      e.preventDefault();
    };

    this.canvas.addEventListener('mouseup',    endTouch);
    this.canvas.addEventListener('mouseleave', endTouch);

    // Keyboard shortcuts khi cell được focus
    this.canvas.setAttribute('tabindex', '0');
    this.canvas.addEventListener('keydown', (e) => {
      const keyMap: Record<string, number> = {
        'Escape':     4,  // Back
        'Home':       3,  // Home
        'ContextMenu': 82 // Menu
      };
      const kc = keyMap[e.key];
      if (kc !== undefined) {
        this.hub.invoke('SendKey', this.serial, kc, true).catch(console.error);
        setTimeout(() => this.hub.invoke('SendKey', this.serial, kc, false).catch(console.error), 50);
      }
    });
  }

  private normalizeCoords(e: MouseEvent): [number, number] {
    const rect = this.canvas.getBoundingClientRect();
    const nx   = Math.max(0, Math.min(1, (e.clientX - rect.left) / rect.width));
    const ny   = Math.max(0, Math.min(1, (e.clientY - rect.top)  / rect.height));
    return [nx, ny];
  }

  // ---- Status update -------------------------------------------------------

  updateSnapshot(snap: DeviceSnapshot): void {
    this.ipLabel.textContent  = snap.currentProxyIp || '---';
    this.latLabel.textContent = snap.currentProxyLatencyMs > 0 ? `${snap.currentProxyLatencyMs}ms` : '';

    // Status dot color
    this.statusDot.className = 'status-dot ' + this.stateToClass(snap.state);

    // Cell border color
    this.element.className = 'device-cell ' +
      (snap.state === 'CaptchaDetected' ? 'captcha' : '');
  }

  private stateToClass(state: string): string {
    switch (state) {
      case 'Ready': case 'Idle': case 'RunningWorkflow': return 'ready';
      case 'Faulted': case 'CaptchaDetected': return 'error';
      case 'WaitingForIpRotation': case 'Bootstrapping': return 'waiting';
      default: return '';
    }
  }

  // ---- Helper -------------------------------------------------------------

  private makeBtn(label: string, onClick: () => void, isDanger = false): HTMLButtonElement {
    const btn = document.createElement('button');
    btn.className   = 'btn-mini' + (isDanger ? ' danger' : '');
    btn.textContent = label;
    btn.addEventListener('click', (e) => { e.stopPropagation(); onClick(); });
    return btn;
  }

  destroy(): void {
    this.ws?.close();
    this.decoder.destroy();
    this.renderer.destroy();
  }
}

