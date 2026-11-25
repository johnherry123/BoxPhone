/**
 * control-center.js — BoxPhone Studio Controller
 *   1. Continuous Auto-Scan + 1-Click USB Device Discovery (including unauthorized alert)
 *   2. 1-Device Individual Mode vs Selected Multi-Device Simultaneous Sync Mode
 *   3. 100% PC-over-USB Networking (WiFi=OFF, 4G=OFF):
 *        • Direct PC Internet over USB
 *        • Per-Phone HTTP/SOCKS5 Rotating Proxies (MKVN Reset Link + Auto-Rotate Cron + Timezone Sync)
 *        • 1-Click SocksTun Full-App USB VPN Bridge
 */

import {
  H264Player, buildControlPacket,
  OP_TOUCH_BEGIN, OP_TOUCH_MOVE, OP_TOUCH_END, OP_KEY_PRESS
} from '/js/h264-player.js';

const STATE = {
  token: '',
  wsBase: '',
  apiBase: '',
  connection: null,
  players: new Map(), // serial → H264Player
  cards: new Map(), // serial → { el, index, netLabel }
  profiles: new Map(), // serial → DeviceEntity
  snapshots: new Map(),
  proxies: [],
  shares: [],
  viewerBaseUrl: '',
  shareHost: null,
  selectedSerials: new Set(),
  syncEnabled: false,     // false = 1 Máy lẻ, true = Đồng loạt các máy đã tick chọn
  focusSerial: null,
  focusPlayer: null,
  captchaSerial: null,
  captchaPlayer: null,
  searchQuery: '',
  scanIntervalId: null,
  appWired: false,
};

// ============================================================================
// ── Bootstrap (Instant Auto-Login on Localhost) ──────────────────────────────
// ============================================================================
document.addEventListener('DOMContentLoaded', async () => {
  initBaseUrls();

  const savedSize = localStorage.getItem('boxphone_wall_size');
  if (savedSize) applyPhoneSize(parseInt(savedSize, 10));

  const saved = sessionStorage.getItem('boxphone_token');
  const isLocal = ['localhost', '127.0.0.1', '::1'].includes(location.hostname);
  const candidate = saved || (isLocal ? 'dev-api-key-local' : '');

  if (candidate) {
    try {
      const res = await fetch(`${STATE.apiBase}/api/devices`, {
        headers: { 'X-Api-Key': candidate }
      });
      if (res.ok) {
        STATE.token = candidate;
        sessionStorage.setItem('boxphone_token', candidate);
        await launchApp();
        return;
      }
    } catch (_) { }
  }
  showLogin();
});

function initBaseUrls() {
  const proto = location.protocol === 'https:' ? 'wss' : 'ws';
  STATE.wsBase = `${proto}://${location.host}`;
  STATE.apiBase = `${location.protocol}//${location.host}`;
}

function showLogin() {
  document.getElementById('login-screen').hidden = false;
  document.getElementById('app').hidden = true;
}

document.getElementById('login-form').addEventListener('submit', async (e) => {
  e.preventDefault();
  const token = document.getElementById('api-token-input').value.trim();
  const errEl = document.getElementById('login-error');
  if (!token) return;
  errEl.hidden = true;

  try {
    const res = await fetch(`${STATE.apiBase}/api/devices`, { headers: { 'X-Api-Key': token } });
    if (!res.ok) throw new Error(`Khóa không hợp lệ (HTTP ${res.status})`);
    STATE.token = token;
    sessionStorage.setItem('boxphone_token', token);
    await launchApp();
  } catch (err) {
    errEl.textContent = err.message;
    errEl.hidden = false;
  }
});

document.getElementById('btn-toggle-pw').addEventListener('click', () => {
  const inp = document.getElementById('api-token-input');
  inp.type = inp.type === 'password' ? 'text' : 'password';
});

// ============================================================================
// ── Launch Workspace & Continuous Auto-Discovery ─────────────────────────────
// ============================================================================
async function launchApp() {
  document.getElementById('login-screen').hidden = true;
  document.getElementById('app').hidden = false;

  if (!STATE.appWired) {
    STATE.appWired = true;
    initWebRtcShareHost();
    wireNavigation();
    wireCommandBar();
    wireControlModeControls();
    wireProxyWizard();
    wireShareStudio();
    wireStudioModal();
    wireBatchModals();
    wireCaptchaModal();

    document.addEventListener('click', (e) => {
      if (!e.target.closest('.floating-net-pop') &&
        !e.target.closest('.card-btn-net') &&
        !e.target.closest('.phone-net-strip')) {
        document.querySelectorAll('.floating-net-pop').forEach(p => { p.hidden = true; });
      }
    });
  }

  await loadDeviceProfiles();
  try {
    const initial = await apiGet('/api/devices');
    if (Array.isArray(initial)) handleFleetStatus(initial);
  } catch (_) { }

  await Promise.all([connectSignalR(), loadProxies(), loadShares(), pollPendingAndProfiles()]);

  // Continuous background auto-discovery check every 3s (complements 500ms server USB hotplug)
  clearInterval(STATE.scanIntervalId);
  STATE.scanIntervalId = setInterval(() => {
    pollPendingAndProfiles();
  }, 3000);
}

document.getElementById('btn-logout').addEventListener('click', () => {
  sessionStorage.removeItem('boxphone_token');
  clearInterval(STATE.scanIntervalId);
  STATE.players.forEach(p => p.destroy());
  STATE.players.clear();
  STATE.cards.clear();
  if (STATE.connection) STATE.connection.stop();
  document.getElementById('device-grid').innerHTML = '';
  showLogin();
});

async function pollPendingAndProfiles() {
  try {
    const [pending, profiles, snapshots] = await Promise.all([
      apiGet('/api/devices/pending').catch(() => []),
      apiGet('/api/devices/profiles').catch(() => []),
      apiGet('/api/devices').catch(() => null),
    ]);

    if (Array.isArray(profiles)) {
      for (const p of profiles) STATE.profiles.set(p.serial, p);
    }
    if (Array.isArray(snapshots)) {
      handleFleetStatus(snapshots);
    }
    renderPendingBanner(Array.isArray(pending) ? pending : []);
  } catch (_) { }
}

function renderPendingBanner(pendingList) {
  const banner = document.getElementById('pending-usb-banner');
  if (!pendingList || pendingList.length === 0) {
    banner.hidden = true;
    banner.innerHTML = '';
    return;
  }

  const items = pendingList.map(d =>
    `<strong>${escHtml(d.serial)}</strong> (${d.state === 'unauthorized' ? 'Chờ bấm Cho phép Gỡ lỗi USB trên màn hình điện thoại' : escHtml(d.state)})`
  ).join(' · ');

  banner.innerHTML = `<span>⚡ Phát hiện thiết bị mới cắm cáp: ${items}</span>`;
  banner.hidden = false;
}

async function triggerManualScan() {
  const btn = document.getElementById('btn-scan-devices');
  btn.classList.add('scanning');
  try {
    const res = await apiPost('/api/devices/scan', {});
    await loadDeviceProfiles();
    if (Array.isArray(res?.connected)) handleFleetStatus(res.connected);
    renderPendingBanner(res?.pending || []);

    const readyCnt = res?.connected?.length || 0;
    const pendCnt = res?.pending?.length || 0;
    if (pendCnt > 0) {
      toast(`Quét xong: ${readyCnt} máy sẵn sàng, ${pendCnt} máy đang chờ bạn bấm 'Cho phép USB' trên điện thoại!`, 'warn', 4500);
    } else if (readyCnt > 0) {
      toast(`Quét hoàn tất: Đang kết nối trực tuyến ${readyCnt} điện thoại qua USB`, 'success');
    } else {
      toast('Chưa thấy điện thoại nào — Hãy kiểm tra cáp USB và bật Gỡ lỗi USB trong Cài đặt nhà phát triển', 'warn', 4500);
    }
  } catch (err) {
    toast(`Lỗi quét thiết bị: ${err.message}`, 'error');
  } finally {
    setTimeout(() => btn.classList.remove('scanning'), 450);
  }
}

async function loadDeviceProfiles() {
  try {
    const list = await apiGet('/api/devices/profiles');
    if (Array.isArray(list)) {
      for (const p of list) STATE.profiles.set(p.serial, p);
    }
  } catch (_) { }
}

function getFriendlyName(serial) {
  const p = STATE.profiles.get(serial);
  if (p?.displayName) return p.displayName;
  if (p?.model && p.model !== 'Unknown') return p.model;
  return serial;
}

function formatDeviceNetStatus(serial, snap) {
  const prof = STATE.profiles.get(serial);
  const hasProxy = !!(prof?.assignedProxyId);
  const ip = (snap?.currentProxyIp && snap.currentProxyIp !== '0.0.0.0')
    ? snap.currentProxyIp
    : (prof?.lastKnownIp || '');

  if (!hasProxy || !ip) {
    return {
      locked: true,
      label: hasProxy ? 'Proxy lỗi · Đã khóa chống lộ IP' : 'Khóa chống lộ IP · Bấm gắn Proxy'
    };
  }
  return {
    locked: false,
    label: `IP Fake: ${ip}`
  };
}

// ============================================================================
// ── SignalR Telemetry ────────────────────────────────────────────────────────
// ============================================================================
async function connectSignalR() {
  const pill = document.getElementById('signalr-pill');
  const pillLbl = pill.querySelector('.pill-label');

  const conn = new signalR.HubConnectionBuilder()
    .withUrl(`${STATE.apiBase}/hubs/telemetry`, {
      accessTokenFactory: () => STATE.token,
      headers: { 'X-Api-Key': STATE.token }
    })
    .withAutomaticReconnect([500, 1000, 2000, 5000])
    .configureLogging(signalR.LogLevel.Warning)
    .build();

  STATE.connection = conn;
  conn.on('OnFleetStatus', (snapshots) => handleFleetStatus(snapshots));
  conn.on('OnCaptchaDetected', (payload) => handleCaptchaEvent(payload));

  conn.onreconnecting(() => { pill.className = 'conn-badge conn-offline'; pillLbl.textContent = 'Đang nối lại…'; });
  conn.onreconnected(() => { pill.className = 'conn-badge conn-online'; pillLbl.textContent = 'Tự quét USB bật'; });
  conn.onclose(() => { pill.className = 'conn-badge conn-offline'; pillLbl.textContent = 'Mất kết nối'; });

  try {
    await conn.start();
    pill.className = 'conn-badge conn-online';
    pillLbl.textContent = 'Tự quét USB bật';
  } catch (_) {
    pill.className = 'conn-badge conn-offline';
    pillLbl.textContent = 'Ngoại tuyến';
  }
}

// ============================================================================
// ── Fleet Wall & Table Sync ──────────────────────────────────────────────────
// ============================================================================
function handleFleetStatus(snapshots) {
  if (!Array.isArray(snapshots)) return;
  const grid = document.getElementById('device-grid');
  const emptyEl = document.getElementById('empty-state');

  const seen = new Set();
  snapshots.forEach((snap, idx) => {
    seen.add(snap.serial);
    STATE.snapshots.set(snap.serial, snap);

    if (!STATE.cards.has(snap.serial)) {
      createPhoneUnit(snap.serial, idx + 1, grid);
      toast(`Đã tự động kết nối thiết bị mới: ${getFriendlyName(snap.serial)}`, 'success', 2600);
      loadDeviceProfiles().then(() => updatePhoneUnit(snap.serial, idx + 1, snap));
    }
    updatePhoneUnit(snap.serial, idx + 1, snap);
  });

  for (const serial of STATE.cards.keys()) {
    if (!seen.has(serial)) removePhoneUnit(serial);
  }

  emptyEl.hidden = STATE.cards.size > 0;
  document.getElementById('fleet-count').textContent = String(STATE.cards.size);
  updateSelectionCounter();
  syncVisualClasses();
  renderDeviceTable();
  STATE.shareHost?.notifyFleetUpdated();

  const sel = document.getElementById('select-log-serial');
  const existing = new Set(Array.from(sel.options).map(o => o.value));
  for (const s of STATE.cards.keys()) {
    if (!existing.has(s)) {
      const opt = document.createElement('option');
      opt.value = s;
      opt.textContent = `${getFriendlyName(s)} (${s})`;
      sel.appendChild(opt);
    }
  }
}

// ============================================================================
// ── Create Sleek Smartphone Unit on Wall ─────────────────────────────────────
// ============================================================================
const TPL = document.getElementById('device-card-tpl');

function createPhoneUnit(serial, index, grid) {
  const clone = TPL.content.cloneNode(true);
  const unit = clone.querySelector('.phone-unit');
  unit.dataset.serial = serial;

  grid.appendChild(clone);

  const el = grid.querySelector(`[data-serial="${CSS.escape(serial)}"]`);
  const canvas = el.querySelector('.device-canvas');
  const overlay = el.querySelector('.canvas-overlay-status');
  const overlayLbl = overlay.querySelector('.overlay-label');
  const typeBar = el.querySelector('.floating-type-bar');
  const typeInput = el.querySelector('.quick-text-input');
  const netPop = el.querySelector('.floating-net-pop');
  const netStrip = el.querySelector('.phone-net-strip');
  const btnRotate = el.querySelector('.net-strip-rotate');

  STATE.cards.set(serial, { el, index, netLabel: 'Mạng PC qua USB' });
  refreshCardTitle(serial);

  // Auto-select newly plugged device so batch/multi-control works immediately
  const cb = el.querySelector('.card-checkbox');
  cb.checked = true;
  STATE.selectedSerials.add(serial);

  // Start WebCodecs H264 Stream
  const player = new H264Player(canvas, serial, STATE.wsBase, STATE.token);
  player.onStateChange = (st) => {
    if (st === 'streaming') overlay.classList.add('hidden');
    else {
      overlay.classList.remove('hidden');
      overlayLbl.textContent = st === 'connecting' ? 'Đang mở màn hình…' : 'Đang kết nối lại…';
    }
  };
  player.start();
  STATE.players.set(serial, player);

  wireCanvasInteractive(canvas, serial);

  // Bottom Android Chin (Back / Home / Recent)
  el.querySelector('.card-btn-back').addEventListener('click', () => pressKey(serial, 4));
  el.querySelector('.card-btn-home').addEventListener('click', () => pressKey(serial, 3));
  el.querySelector('.card-btn-recent').addEventListener('click', () => pressKey(serial, 187));

  // Right-Side Emulator Dock
  el.querySelector('.card-btn-focus').addEventListener('click', () => openStudioModal(serial));
  el.querySelector('.card-btn-wake').addEventListener('click', () => wakeDevice(serial));
  el.querySelector('.card-btn-volup').addEventListener('click', () => pressKey(serial, 24));
  el.querySelector('.card-btn-voldown').addEventListener('click', () => pressKey(serial, 25));
  el.querySelector('.card-btn-shot').addEventListener('click', () => takeCanvasScreenshot(canvas, serial));
  el.querySelector('.card-btn-share')?.addEventListener('click', () => openShareDrawer([serial]));
  el.querySelector('.card-btn-rename').addEventListener('click', () => promptRenameDevice(serial));
  el.querySelector('.phone-title').addEventListener('dblclick', () => promptRenameDevice(serial));

  // Toggle floating Quick-Type bar
  const btnType = el.querySelector('.card-btn-type');
  btnType.addEventListener('click', () => {
    const show = typeBar.hidden;
    typeBar.hidden = !show;
    btnType.classList.toggle('active', show);
    if (show) setTimeout(() => typeInput.focus(), 30);
  });

  typeBar.addEventListener('submit', async (ev) => {
    ev.preventDefault();
    const val = typeInput.value;
    if (!val) return;
    typeInput.value = '';
    await sendTextToDevice(serial, val);
  });

  // Toggle PC-USB Network Popover from either Side Rail icon OR Sub-strip
  const toggleNetPop = (ev) => {
    ev.stopPropagation();
    const wasHidden = netPop.hidden;
    document.querySelectorAll('.floating-net-pop').forEach(p => { p.hidden = true; });
    if (wasHidden) syncCardProxySelect(serial, el);
    netPop.hidden = !wasHidden;
  };
  el.querySelector('.card-btn-net').addEventListener('click', toggleNetPop);
  netStrip.addEventListener('click', toggleNetPop);

  // Per-Device Exclusive 1:1 Proxy Selector right inside phone card popover
  const cardProxySel = el.querySelector('.card-proxy-select');
  cardProxySel?.addEventListener('click', (ev) => ev.stopPropagation());
  cardProxySel?.addEventListener('change', async (ev) => {
    ev.stopPropagation();
    netPop.hidden = true;
    await assignExclusiveProxyToDevice(serial, cardProxySel.value);
  });

  // 1-Click Rotate IP button right on card strip
  btnRotate.addEventListener('click', async (ev) => {
    ev.stopPropagation();
    await applyDeviceUsbNetwork(serial, 'rotate-now');
  });

  netPop.querySelectorAll('[data-net]').forEach(btn => {
    btn.addEventListener('click', async (ev) => {
      ev.stopPropagation();
      netPop.hidden = true;
      await applyDeviceUsbNetwork(serial, btn.dataset.net);
    });
  });

  // Selection Checkbox
  cb.addEventListener('change', () => {
    if (cb.checked) STATE.selectedSerials.add(serial);
    else STATE.selectedSerials.delete(serial);
    syncVisualClasses();
    updateSelectionCounter();
  });
}

function refreshCardTitle(serial) {
  const card = STATE.cards.get(serial);
  if (!card) return;
  card.el.querySelector('.phone-title').textContent = getFriendlyName(serial);
}

function updatePhoneUnit(serial, index, snap) {
  const card = STATE.cards.get(serial);
  if (!card) return;
  card.index = index;
  const { el } = card;

  el.querySelector('.phone-index').textContent = `#${String(index).padStart(2, '0')}`;
  refreshCardTitle(serial);

  const st = formatDeviceNetStatus(serial, snap);
  card.netLabel = st.label;
  const strip = el.querySelector('.phone-net-strip');
  strip.classList.toggle('is-locked', st.locked);
  el.querySelector('.net-strip-text').textContent = st.label;
  el.querySelector('.net-pop-current').textContent = st.label;

  const q = STATE.searchQuery.toLowerCase();
  const title = getFriendlyName(serial).toLowerCase();
  el.hidden = q.length > 0 && !title.includes(q) && !serial.toLowerCase().includes(q);
}

function removePhoneUnit(serial) {
  const card = STATE.cards.get(serial);
  if (card) card.el.remove();
  STATE.cards.delete(serial);
  STATE.snapshots.delete(serial);
  STATE.selectedSerials.delete(serial);
  STATE.players.get(serial)?.destroy();
  STATE.players.delete(serial);
  syncVisualClasses();
  updateSelectionCounter();
}

// ============================================================================
// ── Interactive Touch, Scroll & Keyboard (Supports 1-Device OR Multi-Sync!) ─
// ============================================================================
function shouldSyncFrom(serial) {
  return STATE.syncEnabled && STATE.selectedSerials.has(serial) && STATE.selectedSerials.size > 1;
}

function wireCanvasInteractive(canvas, serial) {
  canvas.addEventListener('contextmenu', e => e.preventDefault());

  const getPlayer = () => {
    if (STATE.focusPlayer && STATE.focusSerial === serial && canvas.id === 'focus-canvas') return STATE.focusPlayer;
    if (STATE.captchaPlayer && STATE.captchaSerial === serial && canvas.id === 'captcha-canvas') return STATE.captchaPlayer;
    return STATE.players.get(serial);
  };

  const toNorm = (e) => {
    const r = canvas.getBoundingClientRect();
    return {
      x: Math.max(0, Math.min(1, (e.clientX - r.left) / Math.max(1, r.width))),
      y: Math.max(0, Math.min(1, (e.clientY - r.top) / Math.max(1, r.height))),
    };
  };

  const send = (opCode, x, y) => {
    const pkt = buildControlPacket(opCode, x, y);
    getPlayer()?.sendControl(pkt);

    // Simultaneous Multi-Control: mirror to all other selected devices!
    if (shouldSyncFrom(serial)) {
      for (const target of STATE.selectedSerials) {
        if (target !== serial) STATE.players.get(target)?.sendControl(pkt);
      }
    }
  };

  let dragging = false;

  canvas.addEventListener('pointerdown', (e) => {
    canvas.focus({ preventScroll: true });
    canvas.setPointerCapture(e.pointerId);
    dragging = true;
    const { x, y } = toNorm(e);
    send(OP_TOUCH_BEGIN, x, y);
    e.preventDefault();
  }, { passive: false });

  canvas.addEventListener('pointermove', (e) => {
    if (!dragging || e.buttons === 0) return;
    const { x, y } = toNorm(e);
    send(OP_TOUCH_MOVE, x, y);
  });

  const stopDrag = (e) => {
    if (!dragging) return;
    dragging = false;
    const { x, y } = toNorm(e);
    send(OP_TOUCH_END, x, y);
  };
  canvas.addEventListener('pointerup', stopDrag);
  canvas.addEventListener('pointercancel', stopDrag);

  // Mouse wheel → smooth finger scroll
  let wheelLock = false;
  canvas.addEventListener('wheel', (e) => {
    e.preventDefault();
    if (wheelLock) return;
    wheelLock = true;
    const { x, y } = toNorm(e);
    const sy = Math.max(0.22, Math.min(0.78, y));
    const dy = e.deltaY > 0 ? -0.26 : 0.26;
    const steps = 6;
    send(OP_TOUCH_BEGIN, x, sy);
    for (let i = 1; i <= steps; i++) {
      setTimeout(() => send(OP_TOUCH_MOVE, x, Math.max(0.05, Math.min(0.95, sy + (dy * i / steps)))), i * 15);
    }
    setTimeout(() => {
      send(OP_TOUCH_END, x, Math.max(0.05, Math.min(0.95, sy + dy)));
      wheelLock = false;
    }, steps * 15 + 20);
  }, { passive: false });

  // Direct PC Keyboard typing on focused canvas
  canvas.setAttribute('tabindex', '0');
  canvas.addEventListener('keydown', async (e) => {
    if (e.ctrlKey && e.key.toLowerCase() === 'v') {
      e.preventDefault();
      try {
        const clip = await navigator.clipboard.readText();
        if (clip) await sendTextToDevice(serial, clip);
      } catch (_) { }
      return;
    }
    if (e.ctrlKey || e.altKey || e.metaKey) return;

    const keyMap = {
      Backspace: 67, Enter: 66, Escape: 4, Home: 3,
      ArrowUp: 19, ArrowDown: 20, ArrowLeft: 21, ArrowRight: 22, Tab: 61, Delete: 112,
    };
    if (keyMap[e.key] !== undefined) {
      e.preventDefault();
      await pressKey(serial, keyMap[e.key]);
      return;
    }
    if (e.key.length === 1) {
      e.preventDefault();
      await sendTextToDevice(serial, e.key, true);
    }
  });
}

// ============================================================================
// ── Single-Device vs Selected Multi-Device Control Switcher ──────────────────
// ============================================================================
function getTargetSerials() {
  if (STATE.selectedSerials.size > 0) return Array.from(STATE.selectedSerials);
  return Array.from(STATE.cards.keys());
}

function updateSelectionCounter() {
  const total = STATE.cards.size;
  const sel = STATE.selectedSerials.size;
  document.getElementById('selected-count-label').textContent = `Đã chọn (${sel}/${total})`;
  document.getElementById('multi-badge-count').textContent = String(sel);
  document.getElementById('chk-select-all').checked = total > 0 && sel === total;
}

function setSyncMode(enabled) {
  STATE.syncEnabled = enabled;
  if (enabled && STATE.selectedSerials.size === 0 && STATE.cards.size > 0) {
    // Convenience: if user turns on Multi-Sync with 0 checked, select all automatically
    STATE.cards.forEach(({ el }, s) => {
      STATE.selectedSerials.add(s);
      el.querySelector('.card-checkbox').checked = true;
    });
    updateSelectionCounter();
  }
  document.getElementById('sync-master-toggle').checked = enabled;
  document.getElementById('btn-mode-single').classList.toggle('active', !enabled);
  document.getElementById('btn-mode-multi').classList.toggle('active', enabled);
  syncVisualClasses();

  toast(enabled
    ? `Chế độ Đồng loạt: Thao tác đang đồng bộ trên ${STATE.selectedSerials.size} máy đã chọn!`
    : 'Chế độ 1 Máy lẻ: Chạm máy nào chỉ điều khiển riêng máy đó', 'info', 2500);
}

function syncVisualClasses() {
  const sub = document.getElementById('sync-status-sub');
  if (STATE.syncEnabled) {
    sub.textContent = `Đồng loạt (${STATE.selectedSerials.size} máy đã chọn)`;
  } else {
    sub.textContent = '1 Máy riêng lẻ';
  }

  STATE.cards.forEach(({ el }, serial) => {
    const isSynced = STATE.syncEnabled && STATE.selectedSerials.has(serial);
    el.classList.toggle('is-synced', isSynced);
    el.querySelector('.sync-pill').hidden = !isSynced;
  });
}

function wireControlModeControls() {
  document.getElementById('sync-master-toggle').addEventListener('change', (e) => {
    setSyncMode(e.target.checked);
  });
  document.getElementById('btn-mode-single').addEventListener('click', () => setSyncMode(false));
  document.getElementById('btn-mode-multi').addEventListener('click', () => setSyncMode(true));
}

// ============================================================================
// ── Top Command Bar & Batch Actions ──────────────────────────────────────────
// ============================================================================
function applyPhoneSize(px) {
  const clamped = Math.max(160, Math.min(420, px));
  document.documentElement.style.setProperty('--phone-width', `${clamped}px`);
  const slider = document.getElementById('phone-size-slider');
  if (slider) slider.value = String(clamped);
  localStorage.setItem('boxphone_wall_size', String(clamped));
}

function wireCommandBar() {
  document.getElementById('btn-scan-devices').addEventListener('click', triggerManualScan);
  document.getElementById('btn-empty-scan').addEventListener('click', triggerManualScan);
  document.getElementById('btn-table-scan').addEventListener('click', triggerManualScan);

  document.getElementById('phone-size-slider').addEventListener('input', (e) => {
    applyPhoneSize(parseInt(e.target.value, 10));
  });

  document.getElementById('chk-select-all').addEventListener('change', (e) => {
    const checked = e.target.checked;
    STATE.selectedSerials.clear();
    STATE.cards.forEach(({ el }, serial) => {
      el.querySelector('.card-checkbox').checked = checked;
      if (checked) STATE.selectedSerials.add(serial);
    });
    syncVisualClasses();
    updateSelectionCounter();
  });

  document.getElementById('search-device-input').addEventListener('input', (e) => {
    STATE.searchQuery = e.target.value.trim();
    STATE.snapshots.forEach((snap, s) => {
      const c = STATE.cards.get(s);
      if (c) updatePhoneUnit(s, c.index, snap);
    });
  });

  document.getElementById('btn-batch-wake').addEventListener('click', async () => {
    const targets = getTargetSerials();
    await Promise.all(targets.map(s => wakeDevice(s, true)));
    toast(`Đã bật sáng màn hình ${targets.length} máy`, 'success');
  });

  document.getElementById('btn-batch-home').addEventListener('click', () => {
    const targets = getTargetSerials();
    targets.forEach(s => pressKeySingle(s, 3));
    toast(`Đã đưa ${targets.length} máy về Màn hình chính`, 'success');
  });

  document.getElementById('btn-batch-open-app').addEventListener('click', () => {
    document.getElementById('open-app-modal').hidden = false;
  });

  document.getElementById('btn-batch-text').addEventListener('click', () => {
    document.getElementById('batch-text-modal').hidden = false;
    setTimeout(() => document.getElementById('batch-text-area').focus(), 40);
  });

  document.getElementById('btn-batch-usb-net').addEventListener('click', () => {
    document.getElementById('usb-net-modal').hidden = false;
  });

  const apkInput = document.getElementById('apk-file-input');
  document.getElementById('btn-batch-apk').addEventListener('click', () => apkInput.click());
  apkInput.addEventListener('change', async () => {
    const file = apkInput.files?.[0];
    apkInput.value = '';
    if (!file) return;
    const targets = getTargetSerials();
    toast(`Đang đẩy và cài "${file.name}" lên ${targets.length} máy…`, 'info', 6000);

    let okCount = 0;
    for (const serial of targets) {
      try {
        const fd = new FormData();
        fd.append('file', file);
        const res = await fetch(`${STATE.apiBase}/api/devices/${encodeURIComponent(serial)}/install-apk`, {
          method: 'POST',
          headers: { 'X-Api-Key': STATE.token },
          body: fd
        });
        if (res.ok) okCount++;
      } catch (_) { }
    }
    toast(`Đã cài xong APK cho ${okCount}/${targets.length} máy!`, okCount > 0 ? 'success' : 'error', 4500);
  });
}

function wireBatchModals() {
  document.querySelectorAll('[data-close-modal]').forEach(btn => {
    btn.addEventListener('click', () => {
      document.getElementById(btn.dataset.closeModal).hidden = true;
    });
  });

  document.querySelectorAll('[data-batch-quick]').forEach(btn => {
    btn.addEventListener('click', async () => {
      const action = btn.dataset.batchQuick;
      const targets = getTargetSerials();
      document.getElementById('open-app-modal').hidden = true;
      await Promise.all(targets.map(s => apiPost(`/api/devices/${encodeURIComponent(s)}/quick-action`, { action }).catch(() => { })));
      toast(`Đã thực hiện trên ${targets.length} máy`, 'success');
    });
  });

  document.getElementById('batch-url-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const inp = document.getElementById('batch-url-input');
    const url = inp.value.trim();
    if (!url) return;
    const targets = getTargetSerials();
    document.getElementById('open-app-modal').hidden = true;
    inp.value = '';
    await Promise.all(targets.map(s => apiPost(`/api/devices/${encodeURIComponent(s)}/open-url`, { url }).catch(() => { })));
    toast(`Đã mở đường dẫn trên ${targets.length} máy`, 'success');
  });

  document.getElementById('btn-send-text-same').addEventListener('click', async () => {
    const txt = document.getElementById('batch-text-area').value;
    if (!txt) return;
    const targets = getTargetSerials();
    document.getElementById('batch-text-modal').hidden = true;
    await Promise.all(targets.map(s => apiPost(`/api/devices/${encodeURIComponent(s)}/paste`, { text: txt }).catch(() => { })));
    toast(`Đã gửi văn bản vào ${targets.length} máy`, 'success');
  });

  document.getElementById('btn-send-text-lines').addEventListener('click', async () => {
    const lines = document.getElementById('batch-text-area').value.split('\n').map(l => l.trim()).filter(Boolean);
    if (!lines.length) return;
    const targets = getTargetSerials();
    document.getElementById('batch-text-modal').hidden = true;
    let sent = 0;
    for (let i = 0; i < targets.length && i < lines.length; i++) {
      await apiPost(`/api/devices/${encodeURIComponent(targets[i])}/paste`, { text: lines[i] }).catch(() => { });
      sent++;
    }
    toast(`Đã gửi riêng từng dòng cho ${sent} máy`, 'success');
  });

  // Batch Zero-Leak Proxy Modal buttons
  document.getElementById('btn-modal-open-proxy').addEventListener('click', () => {
    document.getElementById('usb-net-modal').hidden = true;
    document.getElementById('proxy-drawer').hidden  = false;
  });
  document.getElementById('btn-modal-usb-cable')?.addEventListener('click', async () => {
    document.getElementById('usb-net-modal').hidden = true;
    await batchUsbNetwork('pc-proxy');
  });
  document.getElementById('btn-modal-otg-lan')?.addEventListener('click', async () => {
    document.getElementById('usb-net-modal').hidden = true;
    await batchUsbNetwork('otg-lan');
  });
  document.getElementById('btn-modal-rotate')?.addEventListener('click', async () => {
    document.getElementById('usb-net-modal').hidden = true;
    await batchUsbNetwork('rotate-now');
  });
}

// ============================================================================
// ── Big Screen Studio Modal ──────────────────────────────────────────────────
// ============================================================================
function openStudioModal(serial) {
  STATE.focusSerial = serial;
  document.getElementById('focus-title').textContent = getFriendlyName(serial);
  document.getElementById('focus-serial-sub').textContent = STATE.syncEnabled && STATE.selectedSerials.has(serial)
    ? `Mã USB: ${serial} · Đang ĐỒNG BỘ thao tác với ${STATE.selectedSerials.size} máy đã chọn!`
    : `Mã USB: ${serial} · Điều khiển 1 máy riêng lẻ (gõ bàn phím máy tính trực tiếp)`;

  const focusProxySel = document.getElementById('focus-proxy-select');
  if (focusProxySel) focusProxySel.innerHTML = buildProxyOptionsHtml(serial);

  const oldCanvas = document.getElementById('focus-canvas');
  if (STATE.focusPlayer) { STATE.focusPlayer.destroy(); STATE.focusPlayer = null; }

  const freshCanvas = oldCanvas.cloneNode(false);
  oldCanvas.parentNode.replaceChild(freshCanvas, oldCanvas);

  const fp = new H264Player(freshCanvas, serial, STATE.wsBase, STATE.token);
  fp.start();
  STATE.focusPlayer = fp;

  wireCanvasInteractive(freshCanvas, serial);
  document.getElementById('focus-modal').hidden = false;
  wakeDevice(serial, true);
  setTimeout(() => freshCanvas.focus(), 60);
}

function closeStudioModal() {
  document.getElementById('focus-modal').hidden = true;
  if (STATE.focusPlayer) { STATE.focusPlayer.destroy(); STATE.focusPlayer = null; }
  STATE.focusSerial = null;
}

function wireStudioModal() {
  document.getElementById('btn-focus-close').addEventListener('click', closeStudioModal);
  document.getElementById('focus-modal').addEventListener('click', (e) => {
    if (e.target.id === 'focus-modal') closeStudioModal();
  });

  document.querySelectorAll('[data-focus-action="wake"]').forEach(b =>
    b.addEventListener('click', () => STATE.focusSerial && wakeDevice(STATE.focusSerial)));

  document.querySelectorAll('[data-focus-key]').forEach(b =>
    b.addEventListener('click', () => STATE.focusSerial && pressKey(STATE.focusSerial, parseInt(b.dataset.focusKey, 10))));

  document.querySelectorAll('[data-focus-quick]').forEach(b =>
    b.addEventListener('click', async () => {
      if (!STATE.focusSerial) return;
      const targets = shouldSyncFrom(STATE.focusSerial) ? Array.from(STATE.selectedSerials) : [STATE.focusSerial];
      await Promise.all(targets.map(s => apiPost(`/api/devices/${encodeURIComponent(s)}/quick-action`, { action: b.dataset.focusQuick }).catch(() => { })));
      toast(`Đã mở ứng dụng trên ${targets.length} máy`, 'success', 1800);
    }));

  document.querySelectorAll('[data-focus-net]').forEach(b =>
    b.addEventListener('click', () => STATE.focusSerial && applyDeviceUsbNetwork(STATE.focusSerial, b.dataset.focusNet)));

  document.getElementById('focus-proxy-select')?.addEventListener('change', async (e) => {
    if (!STATE.focusSerial) return;
    await assignExclusiveProxyToDevice(STATE.focusSerial, e.target.value);
  });

  document.getElementById('focus-text-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const inp = document.getElementById('focus-text-input');
    if (!inp.value || !STATE.focusSerial) return;
    const val = inp.value;
    inp.value = '';
    await sendTextToDevice(STATE.focusSerial, val);
  });

  document.getElementById('focus-url-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const inp = document.getElementById('focus-url-input');
    if (!inp.value.trim() || !STATE.focusSerial) return;
    const url = inp.value.trim();
    inp.value = '';
    const targets = shouldSyncFrom(STATE.focusSerial) ? Array.from(STATE.selectedSerials) : [STATE.focusSerial];
    await Promise.all(targets.map(s => apiPost(`/api/devices/${encodeURIComponent(s)}/open-url`, { url }).catch(() => { })));
    toast(`Đã mở đường dẫn trên ${targets.length} máy`, 'success');
  });
}

// ============================================================================
// ── Device Table View & Rename ───────────────────────────────────────────────
// ============================================================================
function buildProxyOptionsHtml(serial) {
  const prof = STATE.profiles.get(serial);
  const currentId = prof?.assignedProxyId || '';
  let html = `<option value="" ${!currentId ? 'selected' : ''}>🔒 Khóa mạng (Chưa gán Proxy riêng)</option>`;

  for (const p of STATE.proxies) {
    const sel = p.id === currentId ? 'selected' : '';
    const ipHint = p.lastPublicIp ? ` → ${p.lastPublicIp}` : '';
    let ownerHint = ' [Trống · Sẵn sàng]';
    if (p.assignedSerial) {
      ownerHint = p.assignedSerial === serial
        ? ' [Đang gắn máy này]'
        : ` [Đang ở: ${p.assignedDeviceName || p.assignedSerial} — Chọn sẽ chuyển sang đây]`;
    }
    html += `<option value="${escHtml(p.id)}" ${sel}>${escHtml(p.host)}:${p.port}${escHtml(ipHint)}${escHtml(ownerHint)}</option>`;
  }
  return html;
}

function syncCardProxySelect(serial, cardEl) {
  const sel = cardEl?.querySelector('.card-proxy-select');
  if (sel) sel.innerHTML = buildProxyOptionsHtml(serial);
}

async function assignExclusiveProxyToDevice(serial, proxyId) {
  const name = getFriendlyName(serial);
  try {
    if (!proxyId) {
      await apiPost(`/api/devices/${encodeURIComponent(serial)}/unassign-proxy`, {});
      toast(`Đã gỡ Proxy và khóa bảo vệ mạng trên ${name}`, 'warn', 3200);
    } else {
      toast(`Đang gắn Proxy riêng (1:1) và kiểm tra IP trên ${name}…`, 'info', 2500);
      const res = await apiPost(`/api/proxies/${encodeURIComponent(proxyId)}/assign/${encodeURIComponent(serial)}`, {});
      toast(res?.message || `Đã gán Proxy riêng cho ${name}`, res?.success === false ? 'warn' : 'success', 4500);
    }
    await Promise.all([loadProxies(), loadDeviceProfiles(), pollPendingAndProfiles()]);
    renderDeviceTable();
    if (STATE.focusSerial) {
      const fp = document.getElementById('focus-proxy-select');
      if (fp) fp.innerHTML = buildProxyOptionsHtml(STATE.focusSerial);
    }
  } catch (err) {
    toast(`Lỗi gán Proxy riêng: ${err.message}`, 'error', 4000);
  }
}

function renderDeviceTable() {
  const tbody = document.getElementById('device-table-tbody');
  if (!tbody) return;
  tbody.innerHTML = '';

  let idx = 1;
  for (const [serial, snap] of STATE.snapshots.entries()) {
    const prof = STATE.profiles.get(serial);
    const st = formatDeviceNetStatus(serial, snap);
    const isp = (!st.locked && prof?.lastKnownIsp) ? ` · ${prof.lastKnownIsp}` : '';

    const tr = document.createElement('tr');
    tr.innerHTML = `
      <td style="font-family:var(--font-mono);color:var(--primary-hi)">#${String(idx++).padStart(2, '0')}</td>
      <td style="font-weight:600">${escHtml(getFriendlyName(serial))}</td>
      <td style="color:var(--text-sec)">${escHtml(prof?.model || 'Android')}</td>
      <td style="font-family:var(--font-mono);color:var(--text-mute)">${escHtml(serial)}</td>
      <td>
        <select class="select-clean tbl-proxy-select" data-s="${escHtml(serial)}" style="max-width:290px;font-size:11.5px;padding:4px 8px">
          ${buildProxyOptionsHtml(serial)}
        </select>
      </td>
      <td style="color:${st.locked ? 'var(--amber)' : 'var(--emerald)'};font-family:var(--font-mono)">${escHtml(st.label)}${escHtml(isp)}</td>
      <td style="text-align:right;white-space:nowrap">
        <button class="btn-outline btn-xs btn-tbl-rot" data-s="${escHtml(serial)}">Xoay IP</button>
        <button class="btn-outline btn-xs btn-tbl-rename" data-s="${escHtml(serial)}">Đổi tên</button>
        <button class="btn-primary btn-xs btn-tbl-open" data-s="${escHtml(serial)}">Điều khiển</button>
      </td>`;
    tbody.appendChild(tr);
  }

  tbody.querySelectorAll('.tbl-proxy-select').forEach(sel =>
    sel.addEventListener('change', () => assignExclusiveProxyToDevice(sel.dataset.s, sel.value)));
  tbody.querySelectorAll('.btn-tbl-rot').forEach(b =>
    b.addEventListener('click', () => applyDeviceUsbNetwork(b.dataset.s, 'rotate-now')));
  tbody.querySelectorAll('.btn-tbl-rename').forEach(b =>
    b.addEventListener('click', () => promptRenameDevice(b.dataset.s)));
  tbody.querySelectorAll('.btn-tbl-open').forEach(b =>
    b.addEventListener('click', () => openStudioModal(b.dataset.s)));
}

async function promptRenameDevice(serial) {
  const current = getFriendlyName(serial);
  const next = prompt(`Đặt tên gợi nhớ cho máy (${serial}):`, current);
  if (next === null) return;
  try {
    await apiFetch('PUT', `/api/devices/${encodeURIComponent(serial)}/rename`, { displayName: next.trim() });
    await loadDeviceProfiles();
    refreshCardTitle(serial);
    renderDeviceTable();
    toast('Đã lưu tên máy', 'success');
  } catch (err) {
    toast(`Lỗi đổi tên: ${err.message}`, 'error');
  }
}

function takeCanvasScreenshot(canvas, serial) {
  try {
    const a = document.createElement('a');
    a.href = canvas.toDataURL('image/png');
    a.download = `boxphone-${serial}-${Date.now()}.png`;
    a.click();
    toast('Đã tải ảnh chụp màn hình', 'success', 2000);
  } catch (_) { }
}

// ============================================================================
// ── Core Device Actions & PC-over-USB Network / Proxy Engine ─────────────────
// ============================================================================
async function wakeDevice(serial, silent = false) {
  try {
    await apiPost(`/api/devices/${encodeURIComponent(serial)}/wake`);
    if (!silent) toast(`Đã bật sáng màn hình ${getFriendlyName(serial)}`, 'success', 1800);
  } catch (_) { }
}

function pressKeySingle(serial, keyCode) {
  const player = (STATE.focusSerial === serial && STATE.focusPlayer?.isConnected)
    ? STATE.focusPlayer
    : STATE.players.get(serial);
  if (player && player.isConnected) {
    player.sendControl(buildControlPacket(OP_KEY_PRESS, keyCode, 0));
    return;
  }
  apiPost(`/api/devices/${encodeURIComponent(serial)}/key`, { keyCode }).catch(() => { });
}

async function pressKey(serial, keyCode) {
  pressKeySingle(serial, keyCode);
  if (shouldSyncFrom(serial)) {
    for (const t of STATE.selectedSerials) {
      if (t !== serial) pressKeySingle(t, keyCode);
    }
  }
}

async function sendTextToDevice(serial, text, silent = false) {
  try {
    await apiPost(`/api/devices/${encodeURIComponent(serial)}/paste`, { text });
    if (shouldSyncFrom(serial)) {
      for (const t of STATE.selectedSerials) {
        if (t !== serial) apiPost(`/api/devices/${encodeURIComponent(t)}/paste`, { text }).catch(() => { });
      }
    }
    if (!silent) toast(`Đã gửi văn bản vào ${shouldSyncFrom(serial) ? `${STATE.selectedSerials.size} máy` : getFriendlyName(serial)}`, 'success', 1800);
  } catch (err) {
    if (!silent) toast(`Không gửi được chữ: ${err.message}`, 'error');
  }
}

async function applyDeviceUsbNetwork(serial, action) {
  if (action === 'open-proxy-drawer') {
    document.getElementById('proxy-drawer').hidden = false;
    return;
  }

  if (action === 'rotate-now' && STATE.proxies.length === 0) {
    document.getElementById('proxy-drawer').hidden = false;
    toast('Kho Proxy đang trống — Hãy dán Proxy Fake IP / Link Reset vào đây để mở mạng an toàn!', 'warn', 4500);
    return;
  }

  toast(action === 'rotate-now'
    ? `Đang gọi Link Reset đổi IP mới cho ${getFriendlyName(serial)}…`
    : `Đang áp dụng chế độ mạng cho ${getFriendlyName(serial)}…`, 'info', 2500);

  try {
    const res = await apiPost(`/api/devices/${encodeURIComponent(serial)}/network-mode`, { mode: action });
    await Promise.all([loadDeviceProfiles(), loadProxies()]);
    const snap = STATE.snapshots.get(serial);
    const card = STATE.cards.get(serial);
    if (card && snap) updatePhoneUnit(serial, card.index, snap);
    renderDeviceTable();
    toast(res?.message || 'Đã cập nhật cấu hình bảo vệ IP', res?.success === false ? 'warn' : 'success', 4500);
  } catch (err) {
    toast(`Lỗi cấu hình mạng: ${err.message}`, 'error', 4000);
  }
}

async function batchUsbNetwork(action) {
  const targets = getTargetSerials();
  if (!targets.length) return;
  if (action === 'rotate-now' && STATE.proxies.length === 0) {
    document.getElementById('proxy-drawer').hidden = false;
    toast('Hãy nạp danh sách Proxy Fake IP trước khi xoay IP', 'warn', 3800);
    return;
  }
  await Promise.all(targets.map(s => applyDeviceUsbNetwork(s, action)));
}

async function loadProxies() {
  try {
    const list = await apiGet('/api/proxies');
    STATE.proxies = Array.isArray(list) ? list : [];
    renderProxyTable();
  } catch (_) { }
}

function wireProxyWizard() {
  const drawer = document.getElementById('proxy-drawer');
  document.getElementById('btn-open-proxy-drawer').addEventListener('click', () => { drawer.hidden = false; });
  document.getElementById('btn-add-proxy').addEventListener('click', () => { drawer.hidden = false; });
  document.getElementById('btn-drawer-close').addEventListener('click', () => { drawer.hidden = true; });
  document.getElementById('btn-drawer-cancel').addEventListener('click', () => { drawer.hidden = true; });
  drawer.addEventListener('click', (e) => { if (e.target === drawer) drawer.hidden = true; });

  document.getElementById('btn-all-usb-cable')?.addEventListener('click', () => batchUsbNetwork('pc-proxy'));
  document.getElementById('btn-all-otg-lan')?.addEventListener('click', () => batchUsbNetwork('otg-lan'));
  document.getElementById('btn-rotate-selected')?.addEventListener('click', () => batchUsbNetwork('rotate-now'));

  document.getElementById('btn-detect-dcom').addEventListener('click', async () => {
    try {
      const res = await apiPost('/api/proxies/auto-detect-dcom');
      if (res.detected > 0) {
        toast(`Đã tự động tìm thấy ${res.detected} Dcom 4G trên máy tính!`, 'success');
        await loadProxies();
      } else {
        toast('Chưa thấy USB Dcom 4G nào cắm trên máy tính — Bạn có thể dùng Mạng Máy tính hoặc Proxy Xoay', 'warn', 4000);
      }
    } catch (err) {
      toast(`Lỗi dò Dcom 4G: ${err.message}`, 'error');
    }
  });

  document.getElementById('btn-proxy-import').addEventListener('click', async () => {
    const raw = document.getElementById('proxy-bulk-input').value.trim();
    const resetUrl = document.getElementById('proxy-reset-url-input').value.trim();
    const autoMins = parseInt(document.getElementById('proxy-autorotate-select').value, 10) || 0;
    if (!raw) return;

    try {
      const targets = getTargetSerials();
      const res = await apiPost('/api/proxies/smart-setup', {
        rawList: raw,
        defaultResetUrl: resetUrl || null,
        autoRotateMinutes: autoMins,
        protocol: 'auto',
        targetSerials: targets,
      });
      const warnExtra = res.lockedWithoutProxy > 0
        ? ` (Còn ${res.lockedWithoutProxy} máy đang khóa mạng vì chưa đủ Proxy riêng — hãy nạp thêm để đủ 1 máy 1 IP!)`
        : '';
      toast(`Đã nạp ${res.imported} Proxy riêng và cấp 1-1 cho ${res.assigned} máy!${warnExtra}`, res.lockedWithoutProxy > 0 ? 'warn' : 'success', 5000);
      document.getElementById('proxy-bulk-input').value = '';
      document.getElementById('proxy-reset-url-input').value = '';
      drawer.hidden = true;
      await Promise.all([loadProxies(), loadDeviceProfiles(), pollPendingAndProfiles()]);
      renderDeviceTable();
    } catch (err) {
      toast(`Lỗi nạp Proxy: ${err.message}`, 'error');
    }
  });
}

function renderProxyTable() {
  const tbody = document.getElementById('proxy-table-tbody');
  if (!tbody) return;
  tbody.innerHTML = '';

  const sub = document.getElementById('proxy-isolation-sub');
  const devCnt = STATE.cards.size;
  const prxCnt = STATE.proxies.length;
  if (sub) {
    sub.textContent = prxCnt < devCnt
      ? `⚠️ Đang có ${prxCnt} Proxy riêng / ${devCnt} Điện thoại — Còn thiếu ${devCnt - prxCnt} Proxy riêng (các máy thiếu đang tự khóa mạng để không dùng chung IP!)`
      : `✅ Đang có ${prxCnt} Proxy riêng / ${devCnt} Điện thoại — Đảm bảo 100% mỗi máy chạy 1 địa chỉ IP độc lập!`;
  }

  if (!STATE.proxies.length) {
    tbody.innerHTML = `
      <tr>
        <td colspan="7" style="text-align:center;padding:22px;color:var(--amber)">
          Kho Proxy đang trống — Hệ thống đang <strong>KHÓA CHỐNG LỘ &amp; CHỐNG TRÙNG IP 100%</strong>. Bấm <strong>+ Thêm danh sách Proxy riêng</strong> (mỗi dòng 1 Proxy cho 1 máy)!
        </td>
      </tr>`;
    return;
  }

  for (const p of STATE.proxies) {
    const rotUrl = p.rotationUrl || p.resetLinkUrl || '';
    const ipText = p.lastPublicIp ? `${p.lastPublicIp}${p.lastIsp ? ` · ${p.lastIsp}` : ''}` : 'Chưa kiểm tra';
    const cronTxt = p.autoRotateMinutes > 0 ? `Mỗi ${p.autoRotateMinutes} phút` : 'Bấm tay / Tự xoay';
    const ownerBadge = p.assignedSerial
      ? `<span class="pill-tag tag-green">📱 ${escHtml(p.assignedDeviceName || p.assignedSerial)}</span>`
      : '<span class="pill-tag tag-indigo">Trống · Sẵn sàng</span>';
    const health = p.isHealthy !== false
      ? '<span class="pill-tag tag-green">Hoạt động tốt</span>'
      : '<span class="pill-tag" style="background:rgba(239,68,68,0.16);color:#f87171">Rớt / Lỗi</span>';

    const tr = document.createElement('tr');
    tr.innerHTML = `
      <td style="font-family:var(--font-mono);font-weight:600">${escHtml(p.host)}:${p.port}</td>
      <td>${ownerBadge}</td>
      <td style="font-family:var(--font-mono);color:var(--emerald)">${escHtml(ipText)}</td>
      <td style="color:var(--text-sec);max-width:180px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap" title="${escHtml(rotUrl)}">
        ${rotUrl ? 'Có Link Reset' : 'Proxy tĩnh / Tự xoay'}
      </td>
      <td><span class="pill-tag tag-indigo">${escHtml(cronTxt)}</span></td>
      <td>${health}</td>
      <td style="text-align:right">
        <button class="btn-outline btn-xs btn-del-proxy" data-id="${escHtml(p.id)}">Xóa</button>
      </td>`;
    tbody.appendChild(tr);
  }

  tbody.querySelectorAll('.btn-del-proxy').forEach(b =>
    b.addEventListener('click', async () => {
      await apiFetch('DELETE', `/api/proxies/${encodeURIComponent(b.dataset.id)}`);
      await loadProxies();
    }));
}

// ============================================================================
// ── Navigation, Captcha & Logs ───────────────────────────────────────────────
// ============================================================================
function wireNavigation() {
  document.querySelectorAll('.nav-item[data-tab]').forEach(btn => {
    btn.addEventListener('click', () => {
      const tab = btn.dataset.tab;
      document.querySelectorAll('.nav-item').forEach(b => b.classList.remove('active'));
      btn.classList.add('active');
      document.querySelectorAll('.view-pane').forEach(p => { p.classList.remove('active'); p.hidden = true; });
      const pane = document.getElementById(`tab-${tab}`);
      pane.classList.add('active'); pane.hidden = false;
      if (tab === 'logs') loadIpLogs();
      if (tab === 'table') renderDeviceTable();
      if (tab === 'proxies') loadProxies();
      if (tab === 'shares') loadShares();
    });
  });
}

// ============================================================================
// ── Zero-Install Customer HTTPS Gateway Studio ───────────────────────────────
// ============================================================================
function initWebRtcShareHost() {
  // Poll live viewer counts & public HTTPS tunnel status every 4s
  setInterval(() => {
    loadShares(true);
  }, 4000);
}

async function loadShares(silent = false) {
  try {
    const data = await apiGet('/api/shares');
    STATE.shares = Array.isArray(data?.items) ? data.items : [];
    STATE.publicShareBaseUrl = data?.publicBaseUrl || '';
    STATE.tunnelOnline = Boolean(data?.tunnelOnline);
    STATE.viewerBaseUrl = data?.viewerBaseUrl || '';

    const badge = document.getElementById('live-viewers-count');
    if (badge) badge.textContent = String(data?.totalViewers || 0);

    const statusBox = document.getElementById('tunnel-status-box');
    if (statusBox) {
      if (STATE.publicShareBaseUrl) {
        statusBox.style.color = 'var(--emerald)';
        statusBox.textContent = `● Sẵn sàng: ${STATE.publicShareBaseUrl}`;
      } else {
        statusBox.style.color = 'var(--amber)';
        statusBox.textContent = data?.tunnelStatus || 'Đang mở đường truyền HTTPS từ xa (khoảng 3 giây)…';
      }
    }

    const urlInp = document.getElementById('viewer-base-url-input');
    if (!silent && urlInp && document.activeElement !== urlInp) {
      urlInp.value = STATE.viewerBaseUrl;
    }
    renderSharesTable();
  } catch (_) {}
}

function buildCustomerShareUrl(share) {
  const base = (STATE.publicShareBaseUrl || `${STATE.apiBase}`).replace(/\/+$/, '');
  return `${base}/s/${encodeURIComponent(share.id)}?k=${encodeURIComponent(share.secretKey)}`;
}

function openShareDrawer(preselectedSerials = null) {
  const listEl = document.getElementById('share-devices-checklist');
  const allSerials = Array.from(new Set([
    ...STATE.cards.keys(),
    ...STATE.profiles.keys()
  ]));

  const defaultChecked = new Set(
    Array.isArray(preselectedSerials) && preselectedSerials.length > 0
      ? preselectedSerials
      : (STATE.selectedSerials.size > 0 ? Array.from(STATE.selectedSerials) : allSerials.slice(0, 1))
  );

  if (allSerials.length === 0) {
    listEl.innerHTML = `<div style="color:var(--text-mute);font-size:12px;padding:6px">Chưa phát hiện điện thoại nào — hãy cắm cáp USB máy trước.</div>`;
  } else {
    listEl.innerHTML = allSerials.map((s, i) => {
      const checked = defaultChecked.has(s) ? 'checked' : '';
      const online = STATE.cards.has(s);
      const tag = online
        ? `<span style="color:var(--emerald);font-size:11px;margin-left:auto">● Trực tuyến</span>`
        : `<span style="color:var(--text-mute);font-size:11px;margin-left:auto">Ngoại tuyến</span>`;
      return `
        <label class="share-check-row">
          <input type="checkbox" class="share-serial-cb" value="${escHtml(s)}" ${checked} />
          <strong>#${String(i + 1).padStart(2, '0')} ${escHtml(getFriendlyName(s))}</strong>
          ${tag}
        </label>`;
    }).join('');
  }

  document.getElementById('share-customer-input').value = '';
  document.getElementById('share-permission-select').value = 'view';
  document.getElementById('share-expire-select').value = '0';
  document.getElementById('share-drawer').hidden = false;
  setTimeout(() => document.getElementById('share-customer-input').focus(), 40);
}

function renderSharesTable() {
  const tbody = document.getElementById('shares-table-tbody');
  if (!tbody) return;
  tbody.innerHTML = '';

  if (!STATE.shares.length) {
    tbody.innerHTML = `<tr><td colspan="6" style="text-align:center;color:var(--text-mute);padding:26px">Chưa có Link khách hàng nào — bấm <strong>+ Tạo Link Mới Cho Khách</strong> hoặc bấm biểu tượng Chia sẻ trên cạnh phải điện thoại!</td></tr>`;
    return;
  }

  for (const s of STATE.shares) {
    const tr = document.createElement('tr');
    const devLabels = (s.serials || []).map(ser => escHtml(getFriendlyName(ser))).join(', ');
    const viewers = s.liveViewers || 0;

    const permHtml = s.allowControl
      ? `<button type="button" class="perm-pill-btn perm-pill-ctrl btn-toggle-perm" data-id="${escHtml(s.id)}" title="Bấm để chuyển ngay sang Chỉ Xem">👆 Cho Điều Khiển</button>`
      : `<button type="button" class="perm-pill-btn perm-pill-view btn-toggle-perm" data-id="${escHtml(s.id)}" title="Bấm để chuyển ngay sang Cho Điều Khiển">👁️ Chỉ Xem</button>`;

    let liveHtml = `<span style="color:var(--text-sec);font-size:12px">Chờ khách mở Link</span>`;
    if (!s.isActive || s.isExpired) {
      liveHtml = `<span style="color:var(--text-mute);font-size:12px">Đã khóa</span>`;
    } else if (viewers > 0) {
      liveHtml = `<span style="color:var(--emerald);font-weight:700">● ${viewers} thiết bị đang xem</span>`;
    } else if (STATE.publicShareBaseUrl) {
      liveHtml = `<span style="color:#818cf8;font-size:12px">● Link HTTPS sẵn sàng</span>`;
    }

    let expText = 'Vô thời hạn';
    if (s.expiresUtc) {
      expText = s.isExpired
        ? 'Đã hết hạn'
        : `Hết hạn: ${new Date(s.expiresUtc).toLocaleString('vi-VN')}`;
    }

    const stateBadge = (!s.isActive || s.isExpired)
      ? `<span style="color:var(--danger);font-weight:600">🔒 Tạm khóa</span>`
      : `<span style="color:var(--emerald);font-weight:600">● Đang mở</span>`;

    const fullLink = buildCustomerShareUrl(s);

    tr.innerHTML = `
      <td><strong>${escHtml(s.customerName)}</strong><div style="font-size:11px;color:var(--text-mute);font-family:var(--font-mono);max-width:250px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap" title="${escHtml(fullLink)}">${escHtml(fullLink)}</div></td>
      <td>${devLabels || '—'}</td>
      <td>${permHtml}</td>
      <td>${liveHtml}</td>
      <td>${stateBadge}<div style="font-size:11px;color:var(--text-sec)">${escHtml(expText)}</div></td>
      <td style="text-align:right;white-space:nowrap">
        <button class="btn-primary btn-xs btn-copy-share" data-id="${escHtml(s.id)}" title="Copy đường dẫn HTTPS gửi qua Zalo/Messenger cho khách bấm vào xem ngay!">📋 Copy Link Gửi Khách</button>
        <button class="btn-outline btn-xs btn-preview-share" data-id="${escHtml(s.id)}" title="Mở xem thử đúng giao diện mà khách nhìn thấy">Xem thử</button>
        <button class="btn-outline btn-xs btn-toggle-active" data-id="${escHtml(s.id)}">${s.isActive ? 'Khóa' : 'Mở lại'}</button>
        <button class="btn-outline btn-xs btn-del-share" data-id="${escHtml(s.id)}" style="color:var(--danger)">Thu hồi</button>
      </td>`;
    tbody.appendChild(tr);
  }

  tbody.querySelectorAll('.btn-toggle-perm').forEach(btn =>
    btn.addEventListener('click', async () => {
      const item = STATE.shares.find(x => x.id === btn.dataset.id);
      if (!item) return;
      const next = !item.allowControl;
      await apiFetch('PUT', `/api/shares/${encodeURIComponent(item.id)}`, { allowControl: next });
      await loadShares(true);
      toast(next
        ? `Đã bật quyền Điều Khiển trực tiếp cho "${item.customerName}"`
        : `Đã chuyển "${item.customerName}" sang chế độ Chỉ Xem (khóa chạm)`, 'success');
    }));

  tbody.querySelectorAll('.btn-copy-share').forEach(btn =>
    btn.addEventListener('click', async () => {
      const item = STATE.shares.find(x => x.id === btn.dataset.id);
      if (!item) return;
      if (!STATE.publicShareBaseUrl) {
        await loadShares(true);
      }
      const url = buildCustomerShareUrl(item);
      await navigator.clipboard.writeText(url);
      if (url.includes('localhost') || url.includes('127.0.0.1')) {
        toast('Cổng HTTPS từ xa đang khởi tạo (chờ ~3 giây rồi bấm Copy lại để lấy Link https:// cho khách ở xa)!', 'warn', 4500);
      } else {
        toast(`Đã Copy Link HTTPS từ xa: ${url}`, 'success', 4200);
      }
    }));

  tbody.querySelectorAll('.btn-preview-share').forEach(btn =>
    btn.addEventListener('click', () => {
      const item = STATE.shares.find(x => x.id === btn.dataset.id);
      if (!item) return;
      const url = buildCustomerShareUrl(item);
      window.open(url, '_blank', 'noopener');
    }));

  tbody.querySelectorAll('.btn-toggle-active').forEach(btn =>
    btn.addEventListener('click', async () => {
      const item = STATE.shares.find(x => x.id === btn.dataset.id);
      if (!item) return;
      await apiFetch('PUT', `/api/shares/${encodeURIComponent(item.id)}`, { isActive: !item.isActive });
      await loadShares(true);
      toast(item.isActive ? `Đã tạm khóa & ngắt kết nối Link của "${item.customerName}"` : `Đã mở lại Link cho "${item.customerName}"`, 'info');
    }));

  tbody.querySelectorAll('.btn-del-share').forEach(btn =>
    btn.addEventListener('click', async () => {
      const item = STATE.shares.find(x => x.id === btn.dataset.id);
      if (!item) return;
      await apiFetch('DELETE', `/api/shares/${encodeURIComponent(item.id)}`);
      await loadShares(true);
      toast(`Đã thu hồi vĩnh viễn Link của "${item.customerName}"`, 'warn');
    }));
}

function wireShareStudio() {
  const closeDrawer = () => { document.getElementById('share-drawer').hidden = true; };
  document.getElementById('btn-open-share-drawer')?.addEventListener('click', () => openShareDrawer());
  document.getElementById('btn-open-share-drawer-2')?.addEventListener('click', () => openShareDrawer());
  document.getElementById('btn-share-drawer-close')?.addEventListener('click', closeDrawer);
  document.getElementById('btn-share-drawer-cancel')?.addEventListener('click', closeDrawer);

  document.getElementById('btn-refresh-tunnel')?.addEventListener('click', async () => {
    await apiPost('/api/shares/refresh-tunnel', {});
    toast('Đang làm mới đường truyền HTTPS công khai (chờ ~3 giây)…', 'info', 3500);
    setTimeout(() => loadShares(true), 3500);
  });

  document.getElementById('btn-share-create-submit')?.addEventListener('click', async () => {
    const customerName = document.getElementById('share-customer-input').value.trim();
    const serials = Array.from(document.querySelectorAll('.share-serial-cb:checked')).map(cb => cb.value);
    const allowControl = document.getElementById('share-permission-select').value === 'control';
    const expireHours = parseInt(document.getElementById('share-expire-select').value, 10) || 0;

    if (serials.length === 0) {
      toast('Vui lòng tick chọn ít nhất 1 điện thoại để cấp cho khách!', 'warn');
      return;
    }

    try {
      const created = await apiPost('/api/shares', {
        customerName,
        serials,
        allowControl,
        expireHours
      });
      closeDrawer();
      await loadShares(true);

      document.querySelector('.nav-item[data-tab="shares"]')?.click();
      const readyUrl = buildCustomerShareUrl(created);
      try { await navigator.clipboard.writeText(readyUrl); } catch (_) {}
      toast(`Đã tạo & tự động Copy Link gửi khách cho "${created.customerName}"!`, 'success', 4200);
    } catch (err) {
      toast(`Lỗi tạo Link: ${err.message}`, 'error');
    }
  });

  document.getElementById('viewer-url-form')?.addEventListener('submit', async (e) => {
    e.preventDefault();
    const val = document.getElementById('viewer-base-url-input').value.trim();
    await apiPost('/api/shares/viewer-config', { viewerBaseUrl: val });
    await loadShares();
    toast(val ? `Đã lưu tên miền riêng: ${val}` : 'Đã chuyển về Link HTTPS tự động miễn phí', 'success');
  });
}

function handleCaptchaEvent(payload) {
  const { serial, detail, label } = payload;
  STATE.captchaSerial = serial;
  document.getElementById('captcha-modal-title').textContent = `Cần giải Captcha: ${getFriendlyName(serial)}`;
  document.getElementById('captcha-detail').textContent = detail || label || '';
  const c = document.getElementById('captcha-canvas');
  if (STATE.captchaPlayer) STATE.captchaPlayer.destroy();
  STATE.captchaPlayer = new H264Player(c, serial, STATE.wsBase, STATE.token);
  STATE.captchaPlayer.start();
  wireCanvasInteractive(c, serial);
  document.getElementById('captcha-modal').hidden = false;
}

function wireCaptchaModal() {
  const close = () => {
    document.getElementById('captcha-modal').hidden = true;
    if (STATE.captchaPlayer) { STATE.captchaPlayer.destroy(); STATE.captchaPlayer = null; }
    STATE.captchaSerial = null;
  };
  document.getElementById('btn-captcha-close').addEventListener('click', close);
  document.getElementById('btn-captcha-reset').addEventListener('click', async () => {
    if (STATE.captchaSerial) await apiPost(`/api/devices/${encodeURIComponent(STATE.captchaSerial)}/reset-circuit-breaker`);
    close();
  });
  document.getElementById('btn-captcha-rotate-ip').addEventListener('click', async () => {
    if (STATE.captchaSerial) await applyDeviceUsbNetwork(STATE.captchaSerial, 'rotate-now');
    close();
  });
}

async function loadIpLogs() {
  const serial = document.getElementById('select-log-serial').value;
  const tbody = document.getElementById('log-tbody');
  tbody.innerHTML = '<tr><td colspan="5" style="text-align:center;color:var(--text-mute)">Đang tải…</td></tr>';
  try {
    let items = [];
    if (serial) {
      const data = await apiGet(`/api/devices/${encodeURIComponent(serial)}/ip-history?page=1&pageSize=100`);
      items = data.items || [];
    } else {
      for (const s of STATE.cards.keys()) {
        try {
          const data = await apiGet(`/api/devices/${encodeURIComponent(s)}/ip-history?page=1&pageSize=20`);
          items.push(...(data.items || []));
        } catch (_) { }
      }
      items.sort((a, b) => new Date(b.timestampUtc) - new Date(a.timestampUtc));
    }
    tbody.innerHTML = '';
    if (!items.length) {
      tbody.innerHTML = '<tr><td colspan="5" style="text-align:center;color:var(--text-mute)">Chưa có lịch sử kiểm tra IP</td></tr>';
      return;
    }
    for (const row of items) {
      const tr = document.createElement('tr');
      tr.innerHTML = `
        <td>${escHtml(getFriendlyName(row.deviceSerial))}</td>
        <td style="color:var(--emerald);font-family:var(--font-mono)">${escHtml(row.ip || '—')}</td>
        <td>${escHtml(row.isp || row.asn || '—')}</td>
        <td>${row.latencyMs}ms</td>
        <td style="color:var(--text-sec)">${new Date(row.timestampUtc).toLocaleString('vi-VN')}</td>`;
      tbody.appendChild(tr);
    }
  } catch (err) {
    tbody.innerHTML = `<tr><td colspan="5" style="color:var(--danger)">${escHtml(err.message)}</td></tr>`;
  }
}

document.getElementById('select-log-serial').addEventListener('change', loadIpLogs);

async function apiFetch(method, path, body) {
  const opts = {
    method,
    headers: { 'X-Api-Key': STATE.token, 'Content-Type': 'application/json' },
  };
  if (body !== undefined) opts.body = JSON.stringify(body);
  const res = await fetch(`${STATE.apiBase}${path}`, opts);
  if (!res.ok) {
    const txt = await res.text().catch(() => res.statusText);
    throw new Error(`${res.status}: ${txt}`);
  }
  const ct = res.headers.get('Content-Type') || '';
  if (ct.includes('application/json') && res.status !== 204) return res.json();
  return null;
}

const apiGet = (path) => apiFetch('GET', path);
const apiPost = (path, body) => apiFetch('POST', path, body ?? {});

function toast(msg, type = 'info', durationMs = 2800) {
  const container = document.getElementById('toast-container');
  const el = document.createElement('div');
  el.className = `toast toast-${type}`;
  el.textContent = msg;
  container.appendChild(el);
  setTimeout(() => el.remove(), durationMs);
}

function escHtml(str) {
  if (!str) return '';
  return String(str).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');
}
