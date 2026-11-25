/**
 * webrtc-share.js — Zero-Install WebRTC P2P Broadcaster for BoxPhone Studio
 *
 * Streams ONLY the specific Android phone(s) assigned to each customer link:
 *   • 0 third-party software installed on Windows PC
 *   • 0 router port forwarding (works behind VNPT / Viettel / FPT NAT)
 *   • 0đ/month cost using browser-native WebRTC + PeerJS signaling
 *   • Strict isolation: hides all unassigned phones, Proxy IPs, credentials, and settings
 *   • Live toggleable View-Only vs Interactive Touch/Key/Text Control per customer link
 */

const PEERJS_CDNS = [
  'https://unpkg.com/peerjs@1.5.4/dist/peerjs.min.js',
  'https://cdn.jsdelivr.net/npm/peerjs@1.5.4/dist/peerjs.min.js'
];

export const RTC_ICE_SERVERS = [
  { urls: 'stun:stun.cloudflare.com:3478' },
  { urls: 'stun:stun.l.google.com:19302' },
  { urls: 'stun:stun1.l.google.com:19302' },
  { urls: 'stun:stun2.l.google.com:19302' }
];

let peerScriptPromise = null;

function ensurePeerJsLoaded() {
  if (typeof window.Peer !== 'undefined') return Promise.resolve(window.Peer);
  if (peerScriptPromise) return peerScriptPromise;

  peerScriptPromise = new Promise((resolve, reject) => {
    let idx = 0;
    const tryLoad = () => {
      if (idx >= PEERJS_CDNS.length) {
        peerScriptPromise = null;
        reject(new Error('Không tải được thư viện WebRTC PeerJS'));
        return;
      }
      const s = document.createElement('script');
      s.src = PEERJS_CDNS[idx++];
      s.async = true;
      s.onload = () => resolve(window.Peer);
      s.onerror = () => { s.remove(); tryLoad(); };
      document.head.appendChild(s);
    };
    tryLoad();
  });
  return peerScriptPromise;
}

export class WebRtcShareHost {
  /**
   * @param {object} hooks
   * @param {(serial: string) => { canvas: HTMLCanvasElement, name: string, index: number } | null} hooks.getDeviceSurface
   * @param {(serial: string, op: number, x: number, y: number) => void} hooks.onRemoteTouch
   * @param {(serial: string, keyCode: number) => void} hooks.onRemoteKey
   * @param {(serial: string, text: string) => void} hooks.onRemoteText
   * @param {(serial: string) => void} hooks.onRemoteWake
   * @param {() => void} hooks.onViewerCountChanged
   */
  constructor(hooks) {
    this.hooks = hooks;
    /** @type {Map<string, { link: any, peer: any, viewers: Map<string, { conn: any, calls: any[], fallbackMode: boolean }>, reconnectTimer: any, online: boolean }>} */
    this.rooms = new Map();
    /** @type {Map<string, MediaStream>} */
    this.canvasStreams = new Map();
    this._keepAliveTimer = null;
  }

  /**
   * Synchronizes live WebRTC rooms with the database list of ShareLinks.
   */
  async syncLinks(shareLinks) {
    try {
      await ensurePeerJsLoaded();
    } catch (err) {
      console.warn('[WebRtcShareHost] PeerJS load warning:', err);
      return;
    }

    const activeIds = new Set();

    for (const link of shareLinks) {
      const shouldRun = Boolean(link.isActive && !link.isExpired && Array.isArray(link.serials) && link.serials.length > 0);
      if (!shouldRun) continue;

      activeIds.add(link.id);
      const existing = this.rooms.get(link.id);
      if (existing) {
        const prevSerials = (existing.link.serials || []).join(',');
        const nextSerials = (link.serials || []).join(',');
        existing.link = link;

        // Immediately push updated permissions / device list to all live viewers of this room
        this._broadcastManifest(existing);
        if (prevSerials !== nextSerials) {
          for (const v of existing.viewers.values()) {
            this._startCallsForViewer(existing, v);
          }
        }
      } else {
        this._openRoom(link);
      }
    }

    // Tear down any room that was paused, expired, or deleted
    for (const [id, room] of this.rooms.entries()) {
      if (!activeIds.has(id)) {
        this._closeRoom(id, room);
      }
    }

    this._ensureHeartbeatLoop();
    this._notifyCount();
  }

  /**
   * Call when fleet devices connect/disconnect or get renamed so live viewers update immediately.
   */
  notifyFleetUpdated() {
    for (const room of this.rooms.values()) {
      this._broadcastManifest(room);
      for (const v of room.viewers.values()) {
        this._startCallsForViewer(room, v);
      }
    }
  }

  getViewerCountForLink(linkId) {
    const r = this.rooms.get(linkId);
    return r ? r.viewers.size : 0;
  }

  getTotalViewerCount() {
    let sum = 0;
    for (const r of this.rooms.values()) sum += r.viewers.size;
    return sum;
  }

  isRoomOnline(linkId) {
    const r = this.rooms.get(linkId);
    return Boolean(r && r.online);
  }

  // ── Internal Room Lifecycle ───────────────────────────────────────────────

  _openRoom(link) {
    const peerId = `bp-live-${link.id}`;
    const peer = new window.Peer(peerId, {
      debug: 0,
      config: { iceServers: RTC_ICE_SERVERS }
    });

    const room = {
      link,
      peer,
      viewers: new Map(),
      reconnectTimer: null,
      online: false
    };
    this.rooms.set(link.id, room);

    peer.on('open', () => {
      room.online = true;
      this._notifyCount();
    });

    peer.on('connection', (conn) => this._handleIncomingConnection(room, conn));

    peer.on('disconnected', () => {
      room.online = false;
      this._notifyCount();
      if (this.rooms.has(link.id) && !peer.destroyed) {
        clearTimeout(room.reconnectTimer);
        room.reconnectTimer = setTimeout(() => {
          try { if (!peer.destroyed) peer.reconnect(); } catch (_) {}
        }, 2500);
      }
    });

    peer.on('error', (err) => {
      if (err?.type === 'unavailable-id') {
        // Previous tab/refresh still releasing ID on broker — retry cleanly after 3s
        room.online = false;
        clearTimeout(room.reconnectTimer);
        room.reconnectTimer = setTimeout(() => {
          if (!this.rooms.has(link.id)) return;
          try { peer.destroy(); } catch (_) {}
          this.rooms.delete(link.id);
          this._openRoom(room.link);
        }, 3000);
      }
    });
  }

  _closeRoom(id, room) {
    clearTimeout(room.reconnectTimer);
    for (const v of room.viewers.values()) {
      try { v.conn.send({ type: 'revoked', reason: 'Chủ máy đã tạm khóa hoặc thu hồi Link chia sẻ này.' }); } catch (_) {}
      for (const c of v.calls) { try { c.close(); } catch (_) {} }
      try { v.conn.close(); } catch (_) {}
    }
    room.viewers.clear();
    try { room.peer.destroy(); } catch (_) {}
    this.rooms.delete(id);
    this._notifyCount();
  }

  _handleIncomingConnection(room, conn) {
    let authenticated = false;

    const verifyAndActivate = (keyCandidate) => {
      if (authenticated) return;
      if (!room.link.isActive || room.link.isExpired) {
        try { conn.send({ type: 'auth-error', reason: 'Link xem này đã hết hạn hoặc đang tạm khóa.' }); } catch (_) {}
        setTimeout(() => { try { conn.close(); } catch (_) {} }, 250);
        return;
      }
      if (!keyCandidate || keyCandidate !== room.link.secretKey) {
        try { conn.send({ type: 'auth-error', reason: 'Mã bảo mật không hợp lệ.' }); } catch (_) {}
        setTimeout(() => { try { conn.close(); } catch (_) {} }, 250);
        return;
      }

      authenticated = true;
      const viewerEntry = { conn, calls: [], fallbackMode: false, calledSerials: new Set() };
      room.viewers.set(conn.peer, viewerEntry);
      this._notifyCount();

      this._sendManifestTo(room, conn);
      this._sendInitialPosters(room, conn);
      this._startCallsForViewer(room, viewerEntry);
    };

    conn.on('open', () => {
      if (conn.metadata && conn.metadata.key) {
        verifyAndActivate(conn.metadata.key);
      }
    });

    conn.on('data', (msg) => {
      if (!msg || typeof msg !== 'object') return;

      if (msg.type === 'hello') {
        verifyAndActivate(msg.key);
        return;
      }

      if (!authenticated) return;

      if (msg.type === 'request-fallback-frames') {
        const v = room.viewers.get(conn.peer);
        if (v) v.fallbackMode = Boolean(msg.enable);
        this._sendInitialPosters(room, conn);
        return;
      }

      if (msg.type === 'ping') {
        try { conn.send({ type: 'pong', t: msg.t }); } catch (_) {}
        return;
      }

      // ── Strict Customer Permission & Device Isolation Gate ───────────────
      if (!room.link.isActive || room.link.isExpired || !room.link.allowControl) return;
      const serial = String(msg.serial || '');
      if (!serial || !room.link.serials.includes(serial)) return;

      if (msg.type === 'touch') {
        const op = Number(msg.op);
        const x  = Number(msg.x);
        const y  = Number(msg.y);
        if ([1, 2, 3].includes(op) && Number.isFinite(x) && Number.isFinite(y)) {
          this.hooks.onRemoteTouch(serial, op, x, y);
        }
      } else if (msg.type === 'key') {
        const kc = Number(msg.keyCode);
        if (Number.isInteger(kc) && kc > 0) {
          this.hooks.onRemoteKey(serial, kc);
        }
      } else if (msg.type === 'wake') {
        this.hooks.onRemoteWake(serial);
      } else if (msg.type === 'text' && typeof msg.text === 'string' && msg.text.length > 0) {
        this.hooks.onRemoteText(serial, msg.text.slice(0, 500));
      }
    });

    const cleanup = () => {
      const v = room.viewers.get(conn.peer);
      if (v) {
        for (const c of v.calls) { try { c.close(); } catch (_) {} }
        room.viewers.delete(conn.peer);
        this._notifyCount();
      }
    };
    conn.on('close', cleanup);
    conn.on('error', cleanup);
  }

  _buildAllowedDevicesPayload(room) {
    const devices = [];
    let displayIdx = 1;
    for (const serial of (room.link.serials || [])) {
      const surf = this.hooks.getDeviceSurface(serial);
      if (surf && surf.canvas) {
        devices.push({
          serial,
          index: surf.index || displayIdx,
          name: surf.name || `Máy #${String(displayIdx).padStart(2, '0')}`,
          width: surf.canvas.width || 442,
          height: surf.canvas.height || 960,
          online: true
        });
      } else {
        devices.push({
          serial,
          index: displayIdx,
          name: `Máy #${String(displayIdx).padStart(2, '0')} (Đang chờ cáp USB)`,
          width: 442,
          height: 960,
          online: false
        });
      }
      displayIdx++;
    }
    return devices;
  }

  _sendManifestTo(room, conn) {
    try {
      conn.send({
        type: 'manifest',
        customerName: room.link.customerName,
        allowControl: Boolean(room.link.allowControl),
        devices: this._buildAllowedDevicesPayload(room)
      });
    } catch (_) {}
  }

  _broadcastManifest(room) {
    for (const v of room.viewers.values()) {
      this._sendManifestTo(room, v.conn);
    }
  }

  _sendInitialPosters(room, conn) {
    for (const serial of (room.link.serials || [])) {
      const surf = this.hooks.getDeviceSurface(serial);
      if (!surf || !surf.canvas) continue;
      try {
        const dataUrl = surf.canvas.toDataURL('image/jpeg', 0.68);
        conn.send({
          type: 'poster',
          serial,
          width: surf.canvas.width,
          height: surf.canvas.height,
          dataUrl
        });
      } catch (_) {}
    }
  }

  _getOrCreateCanvasStream(serial, canvas) {
    const cached = this.canvasStreams.get(serial);
    if (cached && cached.canvas === canvas && cached.stream.active) {
      return cached.stream;
    }
    const stream = canvas.captureStream(30);
    this.canvasStreams.set(serial, { canvas, stream });
    return stream;
  }

  _startCallsForViewer(room, viewerEntry) {
    const allowed = new Set(room.link.serials || []);
    for (const serial of allowed) {
      if (viewerEntry.calledSerials.has(serial)) continue;
      const surf = this.hooks.getDeviceSurface(serial);
      if (!surf || !surf.canvas) continue;

      try {
        const stream = this._getOrCreateCanvasStream(serial, surf.canvas);
        const call = room.peer.call(viewerEntry.conn.peer, stream, {
          metadata: { serial }
        });
        if (call) {
          viewerEntry.calls.push(call);
          viewerEntry.calledSerials.add(serial);
        }
        // Trigger an immediate canvas blit so WebRTC emits keyframe #1 within <50ms even on static screen!
        this._nudgeCanvasFrame(serial, surf.canvas);
      } catch (err) {
        console.warn('[WebRtcShareHost] Media call error:', err);
      }
    }
  }

  _nudgeCanvasFrame(serial, canvas) {
    try {
      const ctx = canvas.getContext('2d', { alpha: false });
      if (ctx && canvas.width > 0 && canvas.height > 0) {
        ctx.drawImage(canvas, 0, 0);
      }
      const entry = this.canvasStreams.get(serial);
      const track = entry?.stream?.getVideoTracks?.()?.[0];
      if (track && typeof track.requestFrame === 'function') {
        track.requestFrame();
      }
    } catch (_) {}
  }

  _ensureHeartbeatLoop() {
    if (this._keepAliveTimer) return;
    this._keepAliveTimer = setInterval(() => {
      if (this.getTotalViewerCount() === 0) return;

      const activeSerials = new Set();
      for (const room of this.rooms.values()) {
        if (room.viewers.size === 0) continue;
        for (const s of (room.link.serials || [])) activeSerials.add(s);

        // Push lightweight DataChannel JPEG frames ONLY to viewers whose network forced fallbackMode
        for (const v of room.viewers.values()) {
          if (v.fallbackMode) {
            this._sendInitialPosters(room, v.conn);
          }
        }
      }

      // Keep CanvasCaptureMediaStreamTrack emitting frames even if Android screen is completely idle
      for (const serial of activeSerials) {
        const surf = this.hooks.getDeviceSurface(serial);
        if (surf?.canvas) this._nudgeCanvasFrame(serial, surf.canvas);
      }
    }, 450);
  }

  _notifyCount() {
    if (typeof this.hooks.onViewerCountChanged === 'function') {
      this.hooks.onViewerCountChanged();
    }
  }
}
