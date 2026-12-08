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
} from '/js/h264-player.js?v=ant-m8';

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
  shareSecrets: new Map(), // shareId → secretKey (kept only in memory on Admin session)
  orders: [],
  ordersPagination: { page: 1, pageSize: 50, totalCount: 0, totalPages: 1 },
  orderAccounts: new Map(), // serial → username
  t3Tokens: [],
  templates: [],
  apkPackages: [],
  resetProgress: new Map(), // serial → SessionResetProgressDto
  authSessions: new Map(),  // serial → ShopeeAuthSessionSnapshot
  viewerBaseUrl: '',
  selectedSerials: new Set(),
  syncEnabled: false,     // false = 1 Máy lẻ, true = Đồng loạt các máy đã tick chọn
  focusSerial: null,
  focusPlayer: null,
  captchaSerial: null,
  captchaPlayer: null,
  searchQuery: '',
  scanIntervalId: null,
  shareIntervalId: null,
  appWired: false,
};

// ============================================================================
// ── Bootstrap & Ant Design Theme Switcher ────────────────────────────────────
// ============================================================================
function syncThemeButton() {
  const btn = document.getElementById('btn-theme-toggle');
  if (!btn) return;
  const isDark = document.documentElement.classList.contains('dark');
  btn.textContent = isDark ? '☀️ Sáng' : '🌙 Tối';
}

const INFLIGHT_ACTIONS = new Set();
async function withActionLock(lockKey, buttonEl, fn) {
  if (INFLIGHT_ACTIONS.has(lockKey)) return;
  INFLIGHT_ACTIONS.add(lockKey);
  if (buttonEl) buttonEl.disabled = true;
  try {
    return await fn();
  } finally {
    INFLIGHT_ACTIONS.delete(lockKey);
    if (buttonEl) buttonEl.disabled = false;
  }
}

document.addEventListener('DOMContentLoaded', async () => {
  initBaseUrls();
  syncThemeButton();

  document.getElementById('btn-theme-toggle')?.addEventListener('click', () => {
    const nextDark = !document.documentElement.classList.contains('dark');
    document.documentElement.classList.toggle('dark', nextDark);
    localStorage.setItem('bp_ant_theme', nextDark ? 'dark' : 'light');
    syncThemeButton();
  });

  const savedSize = localStorage.getItem('boxphone_wall_size');
  if (savedSize) applyPhoneSize(parseInt(savedSize, 10));

  const candidate = sessionStorage.getItem('boxphone_token') || '';

  if (candidate) {
    try {
      const res = await fetch(`${STATE.apiBase}/api/devices`, {
        headers: { 'X-Api-Key': candidate }
      });
      if (res.ok) {
        STATE.token = candidate;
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
  const btn = document.getElementById('btn-login');
  await withActionLock('login-form', btn, async () => {
    const token = document.getElementById('api-token-input').value.trim();
    const errEl = document.getElementById('login-error');
    if (!token) {
      errEl.textContent = 'Vui lòng nhập khóa kết nối máy chủ.';
      errEl.hidden = false;
      return;
    }
    errEl.hidden = true;

    try {
      const res = await fetch(`${STATE.apiBase}/api/devices`, { headers: { 'X-Api-Key': token } });
      if (!res.ok) throw new Error(`Khóa không hợp lệ (HTTP ${res.status})`);
      STATE.token = token;
      sessionStorage.setItem('boxphone_token', token);
      document.getElementById('api-token-input').value = '';
      await launchApp();
    } catch (err) {
      errEl.textContent = err.message;
      errEl.hidden = false;
    }
  });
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
    wireNavigation();
    wireCommandBar();
    wireControlModeControls();
    wireProxyWizard();
    wireShareStudio();
    wireOrdersStudio();
    wireTemplateDrawer();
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

  await Promise.all([
    connectSignalR(),
    loadProxies(),
    loadShares(),
    loadOrders(true),
    loadTemplatesAndApkRepo(true),
    loadSessionResetProgress(),
    pollPendingAndProfiles()
  ]);

  // Light background check every 10s (SignalR already pushes real-time updates; pause when tab hidden)
  clearInterval(STATE.scanIntervalId);
  STATE.scanIntervalId = setInterval(() => {
    if (!document.hidden) pollPendingAndProfiles();
  }, 10000);

  startShareStatusPolling();
}

document.getElementById('btn-logout').addEventListener('click', () => {
  STATE.token = '';
  sessionStorage.removeItem('boxphone_token');
  clearInterval(STATE.scanIntervalId);
  clearInterval(STATE.shareIntervalId);
  STATE.players.forEach(p => p.destroy());
  STATE.players.clear();
  if (STATE.focusPlayer) { STATE.focusPlayer.destroy(); STATE.focusPlayer = null; }
  if (STATE.captchaPlayer) { STATE.captchaPlayer.destroy(); STATE.captchaPlayer = null; }
  STATE.focusSerial = null;
  STATE.captchaSerial = null;
  STATE.cards.clear();
  STATE.snapshots.clear();
  if (STATE.connection) {
    const oldConn = STATE.connection;
    STATE.connection = null;
    oldConn.stop().catch(() => { });
  }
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

  const items = pendingList.map(d => {
    let reason = escHtml(d.state);
    if (d.state === 'unauthorized') {
      reason = 'Chờ bấm Cho phép Gỡ lỗi USB trên màn hình điện thoại';
    } else if (d.state === 'offline') {
      reason = 'Cáp USB/ADB đang bị treo offline — Hệ thống đang tự kết nối lại; nếu vẫn offline hãy rút cáp USB cắm lại hoặc tắt/bật Gỡ lỗi USB trên máy';
    }
    return `<strong>${escHtml(d.serial)}</strong> (${reason})`;
  }).join(' · ');

  banner.innerHTML = `<span>⚡ Trạng thái kết nối USB cần chú ý: ${items}</span>`;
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
    const pendingArr = Array.isArray(res?.pending) ? res.pending : [];
    const pendCnt = pendingArr.length;
    const offlineCnt = pendingArr.filter(p => p.state === 'offline').length;
    if (offlineCnt > 0) {
      toast(`Có ${offlineCnt} máy đang ở trạng thái ADB 'offline' — Hãy rút cáp USB cắm lại hoặc tắt/bật Gỡ lỗi USB trên điện thoại!`, 'warn', 5500);
    } else if (pendCnt > 0) {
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
  const prog = STATE.resetProgress.get(serial);
  const hasProxy = !!(prof?.assignedProxyId);
  const ip = (snap?.currentProxyIp && snap.currentProxyIp !== '0.0.0.0')
    ? snap.currentProxyIp
    : (prof?.lastKnownIp || '');
  const isp = prof?.lastKnownIsp || '';
  const ksLocked = Boolean(prof?.killSwitchLocked) || (prog?.status === 'Running' && Boolean(prog?.killSwitchLocked));

  if (ksLocked || !hasProxy || !ip) {
    return {
      locked: true,
      label: hasProxy
        ? 'Đang khóa bảo vệ · Chờ kiểm tra IP'
        : 'Khóa bảo vệ IP · Chưa gắn Proxy'
    };
  }
  return {
    locked: false,
    label: isp ? `Mạng an toàn · ${ip} · ${isp}` : `Mạng an toàn · ${ip}`
  };
}

// ============================================================================
// ── SignalR Telemetry ────────────────────────────────────────────────────────
// ============================================================================
async function connectSignalR() {
  if (STATE.connection) {
    const prev = STATE.connection;
    STATE.connection = null;
    try { await prev.stop(); } catch (_) { }
  }

  const pill = document.getElementById('signalr-pill');
  const pillLbl = pill.querySelector('.pill-label');

  const conn = new signalR.HubConnectionBuilder()
    .withUrl(`${STATE.apiBase}/hubs/telemetry`, {
      accessTokenFactory: async () => {
        const res = await fetch(`${STATE.apiBase}/api/auth/ws-ticket`, {
          method: 'POST',
          headers: { 'X-Api-Key': STATE.token }
        });
        if (!res.ok) throw new Error(`ws-ticket HTTP ${res.status}`);
        const d = await res.json();
        if (!d?.ticket) throw new Error('ws-ticket missing');
        return d.ticket;
      },
      headers: { 'X-Api-Key': STATE.token }
    })
    .withAutomaticReconnect({
      nextRetryDelayInMilliseconds: (ctx) => Math.min(1000 * Math.pow(2, Math.min(ctx.previousRetryCount, 3)), 8000)
    })
    .configureLogging(signalR.LogLevel.Warning)
    .build();

  STATE.connection = conn;
  conn.on('OnFleetStatus', (snapshots) => handleFleetStatus(snapshots));
  conn.on('OnCaptchaDetected', (payload) => handleCaptchaEvent(payload));
  conn.on('OnNewOrderCaptured', (orderDto) => handleRealtimeOrderEvent(orderDto, true));
  conn.on('OnOrderUpdated', (orderDto) => handleRealtimeOrderEvent(orderDto, false));
  conn.on('OnSessionResetProgress', (dto) => handleSessionResetProgress(dto));
  conn.on('OnAuthSessionUpdated', (snap) => handleAuthSessionUpdated(snap));

  conn.onreconnecting(() => { pill.className = 'conn-badge conn-offline'; pillLbl.textContent = 'Đang nối lại…'; });
  conn.onreconnected(() => {
    pill.className = 'conn-badge conn-online';
    pillLbl.textContent = 'Tự quét USB bật';
    Promise.all([loadDeviceProfiles(), loadOrders(true), loadSessionResetProgress()]).catch(() => { });
  });
  conn.onclose(() => {
    pill.className = 'conn-badge conn-offline';
    pillLbl.textContent = 'Mất kết nối';
    if (STATE.token && STATE.connection === conn) {
      setTimeout(() => {
        if (STATE.token && STATE.connection === conn) connectSignalR();
      }, 5000);
    }
  });

  try {
    await conn.start();
    pill.className = 'conn-badge conn-online';
    pillLbl.textContent = 'Tự quét USB bật';
  } catch (_) {
    pill.className = 'conn-badge conn-offline';
    pillLbl.textContent = 'Ngoại tuyến';
    if (STATE.token && STATE.connection === conn) {
      setTimeout(() => {
        if (STATE.token && STATE.connection === conn) connectSignalR();
      }, 4000);
    }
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

function startWallPlayer(serial) {
  const card = STATE.cards.get(serial);
  if (!card) return;
  const el = card.el;
  const canvas = el.querySelector('.device-canvas');
  const overlay = el.querySelector('.canvas-overlay-status');
  const overlayLbl = overlay?.querySelector('.overlay-label');

  STATE.players.get(serial)?.destroy();
  const player = new H264Player(canvas, serial, STATE.wsBase, STATE.token);
  player.onStateChange = (st) => {
    if (!overlay) return;
    if (st === 'streaming') overlay.classList.add('hidden');
    else {
      overlay.classList.remove('hidden');
      if (overlayLbl) overlayLbl.textContent = st === 'connecting' ? 'Đang mở màn hình…' : 'Đang kết nối lại…';
    }
  };
  player.start();
  STATE.players.set(serial, player);
}

function createPhoneUnit(serial, index, grid) {
  const clone = TPL.content.cloneNode(true);
  const unit = clone.querySelector('.phone-unit');
  unit.dataset.serial = serial;

  grid.appendChild(clone);

  const el = grid.querySelector(`[data-serial="${CSS.escape(serial)}"]`);
  const canvas = el.querySelector('.device-canvas');
  const typeBar = el.querySelector('.floating-type-bar');
  const typeInput = el.querySelector('.quick-text-input');
  const netPop = el.querySelector('.floating-net-pop');
  const netStrip = el.querySelector('.phone-net-strip');
  const btnRotate = el.querySelector('.net-strip-rotate');

  STATE.cards.set(serial, { el, index, netLabel: 'Khóa chống lộ IP · Bấm gắn Proxy' });
  refreshCardTitle(serial);

  // Auto-select newly plugged device so batch/multi-control works immediately
  const cb = el.querySelector('.card-checkbox');
  cb.checked = true;
  STATE.selectedSerials.add(serial);

  // Start WebCodecs H264 Stream
  startWallPlayer(serial);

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
    await withActionLock(`assign-proxy:${serial}`, cardProxySel, () => assignExclusiveProxyToDevice(serial, cardProxySel.value));
  });

  // 1-Click Rotate IP button right on card strip
  btnRotate.addEventListener('click', async (ev) => {
    ev.stopPropagation();
    await withActionLock(`net:${serial}`, btnRotate, () => applyDeviceUsbNetwork(serial, 'rotate-now'));
  });

  // Quick Shopee Account Bind right on phone card
  const accForm = el.querySelector('.card-account-form');
  const accInp = el.querySelector('.card-account-input');
  const accBtn = accForm?.querySelector('button[type="submit"]');
  accForm?.addEventListener('submit', async (ev) => {
    ev.preventDefault();
    await withActionLock(`acc-bind:${serial}`, accBtn, async () => {
      const username = accInp?.value.trim() || '';
      try {
        await apiPost('/api/orders/accounts', { deviceSerial: serial, username });
        STATE.orderAccounts.set(serial, username);
        const prof = STATE.profiles.get(serial);
        if (prof) prof.shopeeUsername = username;
        renderOrderAccountsList();
        toast(username
          ? `Đã gắn TK Shopee "${username}" cho ${getFriendlyName(serial)}`
          : `Đã xóa TK Shopee trên ${getFriendlyName(serial)}`, 'success');
      } catch (err) {
        toast(`Lỗi lưu TK Shopee: ${err.message}`, 'error');
      }
    });
  });

  // 1-Click 6-Step Session Reset button right on phone card
  const resetBtn = el.querySelector('.card-reset-session-btn');
  resetBtn?.addEventListener('click', async () => {
    await withActionLock(`reset-session:${serial}`, resetBtn, () => triggerDeviceSessionReset(serial));
  });

  netPop.querySelectorAll('[data-net]').forEach(btn => {
    btn.addEventListener('click', async (ev) => {
      ev.stopPropagation();
      netPop.hidden = true;
      await withActionLock(`net:${serial}`, btn, () => applyDeviceUsbNetwork(serial, btn.dataset.net));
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

  const prof = STATE.profiles.get(serial);
  const accInp = el.querySelector('.card-account-input');
  if (accInp && document.activeElement !== accInp) {
    accInp.value = STATE.orderAccounts.get(serial) ?? prof?.shopeeUsername ?? '';
  }

  const prog = STATE.resetProgress.get(serial);
  const isReady = snap?.state === 'Ready' || (Boolean(prog?.readyForNextSession) && snap?.state !== 'Faulted' && snap?.state !== 'RunningWorkflow');
  const readyPill = el.querySelector('.ready-session-pill');
  if (readyPill) readyPill.hidden = !isReady;
  el.classList.toggle('is-ready-session', isReady);

  renderCardResetProgress(serial, el, prog);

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

function spawnTouchRipple(wrap, e) {
  if (!wrap) return;
  const r = wrap.getBoundingClientRect();
  const dot = document.createElement('span');
  dot.className = 'touch-ripple';
  dot.style.left = `${e.clientX - r.left}px`;
  dot.style.top = `${e.clientY - r.top}px`;
  wrap.appendChild(dot);
  setTimeout(() => dot.remove(), 300);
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
    let boxLeft = r.left, boxTop = r.top, boxW = Math.max(1, r.width), boxH = Math.max(1, r.height);
    if (canvas.width > 0 && canvas.height > 0) {
      const cRatio = canvas.width / canvas.height;
      const bRatio = boxW / boxH;
      if (bRatio > cRatio) {
        const realW = boxH * cRatio;
        boxLeft += (boxW - realW) / 2;
        boxW = realW;
      } else {
        const realH = boxW / cRatio;
        boxTop += (boxH - realH) / 2;
        boxH = realH;
      }
    }
    return {
      x: Math.max(0, Math.min(1, (e.clientX - boxLeft) / Math.max(1, boxW))),
      y: Math.max(0, Math.min(1, (e.clientY - boxTop) / Math.max(1, boxH))),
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
  let lastMoveTs = 0;
  let lastDragX = 0.5, lastDragY = 0.5;

  canvas.addEventListener('pointerdown', (e) => {
    canvas.focus({ preventScroll: true });
    try { canvas.setPointerCapture(e.pointerId); } catch (_) { }
    dragging = true;
    lastMoveTs = 0;
    spawnTouchRipple(canvas.parentElement, e);
    const { x, y } = toNorm(e);
    lastDragX = x; lastDragY = y;
    send(OP_TOUCH_BEGIN, x, y);
    e.preventDefault();
  }, { passive: false });

  canvas.addEventListener('pointermove', (e) => {
    if (!dragging || (e.pointerType === 'mouse' && e.buttons === 0)) return;
    const now = performance.now();
    if (now - lastMoveTs < 16) return;
    lastMoveTs = now;
    const { x, y } = toNorm(e);
    lastDragX = x; lastDragY = y;
    send(OP_TOUCH_MOVE, x, y);
  });

  const stopDrag = (e) => {
    if (!dragging) return;
    dragging = false;
    const { x, y } = toNorm(e);
    lastDragX = x; lastDragY = y;
    send(OP_TOUCH_END, x, y);
  };
  canvas.addEventListener('pointerup', stopDrag);
  canvas.addEventListener('pointercancel', stopDrag);
  window.addEventListener('blur', () => {
    if (!dragging) return;
    dragging = false;
    send(OP_TOUCH_END, lastDragX, lastDragY);
  });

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

  // Direct PC Keyboard typing on focused canvas (with click-to-focus + IME/Numpad support)
  canvas.setAttribute('tabindex', '0');
  canvas.style.outline = 'none';
  canvas.addEventListener('pointerdown', () => {
    try { canvas.focus({ preventScroll: true }); } catch (_) { canvas.focus(); }
  });

  const resolveImeCodeChar = (e) => {
    const code = e.code || '';
    if (code.startsWith('Key') && code.length === 4) {
      const ch = code.slice(3);
      const caps = typeof e.getModifierState === 'function' && e.getModifierState('CapsLock');
      const upper = Boolean(e.shiftKey) !== Boolean(caps);
      return upper ? ch.toUpperCase() : ch.toLowerCase();
    }
    if (code.startsWith('Digit') && code.length === 6) {
      const idx = Number(code[5]);
      return e.shiftKey ? ')!@#$%^&*('[idx] : code[5];
    }
    if (code.startsWith('Numpad') && code.length === 7 && code[6] >= '0' && code[6] <= '9') {
      return code[6];
    }
    const punct = {
      Space: ' ',
      NumpadDecimal: '.',
      NumpadAdd: '+',
      NumpadSubtract: '-',
      NumpadMultiply: '*',
      NumpadDivide: '/',
      Period: e.shiftKey ? '>' : '.',
      Comma: e.shiftKey ? '<' : ',',
      Minus: e.shiftKey ? '_' : '-',
      Equal: e.shiftKey ? '+' : '=',
      Slash: e.shiftKey ? '?' : '/',
      Semicolon: e.shiftKey ? ':' : ';',
      Quote: e.shiftKey ? '"' : "'",
      BracketLeft: e.shiftKey ? '{' : '[',
      BracketRight: e.shiftKey ? '}' : ']',
      Backslash: e.shiftKey ? '|' : '\\',
      Backquote: e.shiftKey ? '~' : '`',
    };
    return punct[code] ?? null;
  };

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
      Backspace: 67, Enter: 66, NumpadEnter: 66, Escape: 4, Home: 3,
      ArrowUp: 19, ArrowDown: 20, ArrowLeft: 21, ArrowRight: 22, Tab: 61, Delete: 112,
    };
    if (keyMap[e.key] !== undefined || keyMap[e.code] !== undefined) {
      e.preventDefault();
      await pressKey(serial, keyMap[e.key] ?? keyMap[e.code]);
      return;
    }
    const charToSend = (e.key && e.key.length === 1 && !e.isComposing)
      ? e.key
      : ((e.key === 'Process' || e.isComposing) ? resolveImeCodeChar(e) : null);
    if (charToSend) {
      e.preventDefault();
      await sendTextToDevice(serial, charToSend, true);
    }
  });
}

// ============================================================================
// ── Single-Device vs Selected Multi-Device Control Switcher ──────────────────
// ============================================================================
function getTargetSerials() {
  return Array.from(STATE.selectedSerials);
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
    if (!targets.length) { toast('Hãy chọn ít nhất 1 thiết bị trước!', 'warn'); return; }
    await Promise.all(targets.map(s => wakeDevice(s, true)));
    toast(`Đã bật sáng màn hình ${targets.length} máy`, 'success');
  });

  document.getElementById('btn-batch-home').addEventListener('click', () => {
    const targets = getTargetSerials();
    if (!targets.length) { toast('Hãy chọn ít nhất 1 thiết bị trước!', 'warn'); return; }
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

  document.getElementById('btn-batch-reset-session')?.addEventListener('click', async (ev) => {
    await withActionLock('batch-reset-session', ev.currentTarget, () => triggerBatchSessionReset());
  });

  document.getElementById('btn-open-template-drawer')?.addEventListener('click', () => openTemplateDrawer());
  document.getElementById('btn-open-template-drawer-2')?.addEventListener('click', () => openTemplateDrawer());

  const apkInput = document.getElementById('apk-file-input');
  document.getElementById('btn-batch-apk').addEventListener('click', () => apkInput.click());
  apkInput.addEventListener('change', async () => {
    const file = apkInput.files?.[0];
    apkInput.value = '';
    if (!file) return;
    const targets = getTargetSerials();
    if (!targets.length) { toast('Hãy chọn ít nhất 1 thiết bị trước khi cài APK!', 'warn'); return; }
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
      if (!targets.length) { toast('Hãy chọn ít nhất 1 thiết bị trước!', 'warn'); return; }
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
    if (!targets.length) { toast('Hãy chọn ít nhất 1 thiết bị trước!', 'warn'); return; }
    document.getElementById('open-app-modal').hidden = true;
    inp.value = '';
    await Promise.all(targets.map(s => apiPost(`/api/devices/${encodeURIComponent(s)}/open-url`, { url }).catch(() => { })));
    toast(`Đã mở đường dẫn trên ${targets.length} máy`, 'success');
  });

  document.getElementById('btn-send-text-same').addEventListener('click', async () => {
    const txt = document.getElementById('batch-text-area').value;
    if (!txt) return;
    const targets = getTargetSerials();
    if (!targets.length) { toast('Hãy chọn ít nhất 1 thiết bị trước!', 'warn'); return; }
    document.getElementById('batch-text-modal').hidden = true;
    await Promise.all(targets.map(s => apiPost(`/api/devices/${encodeURIComponent(s)}/paste`, { text: txt }).catch(() => { })));
    toast(`Đã gửi văn bản vào ${targets.length} máy`, 'success');
  });

  document.getElementById('btn-send-text-lines').addEventListener('click', async () => {
    const lines = document.getElementById('batch-text-area').value.split('\n').map(l => l.trim()).filter(Boolean);
    if (!lines.length) return;
    const targets = getTargetSerials();
    if (!targets.length) { toast('Hãy chọn ít nhất 1 thiết bị trước!', 'warn'); return; }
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
  document.getElementById('btn-modal-rotate')?.addEventListener('click', async () => {
    document.getElementById('usb-net-modal').hidden = true;
    await batchUsbNetwork('rotate-now');
  });
}

// ============================================================================
// ── Big Screen Studio Modal ──────────────────────────────────────────────────
// ============================================================================
function copyCanvasSnapshot(srcCanvas, dstCanvas) {
  if (!srcCanvas || !dstCanvas || srcCanvas.width <= 0 || srcCanvas.height <= 0) return;
  try {
    dstCanvas.width = srcCanvas.width;
    dstCanvas.height = srcCanvas.height;
    dstCanvas.getContext('2d', { alpha: false })?.drawImage(srcCanvas, 0, 0);
  } catch (_) { }
}

function openStudioModal(serial) {
  const prevFocus = STATE.focusSerial;
  if (prevFocus && prevFocus !== serial && STATE.cards.has(prevFocus) && !STATE.players.has(prevFocus)) {
    startWallPlayer(prevFocus);
  }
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

  // Preserve current visual frame and pause background wall stream to prevent Cloudflare double-streaming
  const wallCanvas = STATE.cards.get(serial)?.el?.querySelector('.device-canvas');
  const bgPlayer = STATE.players.get(serial);
  const bgHadFrame = Boolean(bgPlayer?._hasPainted);
  if (bgHadFrame) copyCanvasSnapshot(wallCanvas, freshCanvas);
  if (bgPlayer) {
    bgPlayer.destroy();
    STATE.players.delete(serial);
  }

  const fp = new H264Player(freshCanvas, serial, STATE.wsBase, STATE.token);
  if (bgHadFrame) fp._hasPainted = true;
  fp.start();
  STATE.focusPlayer = fp;

  wireCanvasInteractive(freshCanvas, serial);
  document.getElementById('focus-modal').hidden = false;
  const authSnap = STATE.authSessions.get(serial);
  const authActive = authSnap && ['AuthenticationPending', 'OtpRequesting', 'OtpSent', 'OtpVerifying', 'VerificationRequired'].includes(authSnap.state);
  if (!authActive) wakeDevice(serial, true);
  setTimeout(() => freshCanvas.focus(), 60);
}

function closeStudioModal() {
  const prevSerial = STATE.focusSerial;
  const focusCanvas = document.getElementById('focus-canvas');
  const focusHadFrame = Boolean(STATE.focusPlayer?._hasPainted);
  if (prevSerial && focusHadFrame) {
    const wallCanvas = STATE.cards.get(prevSerial)?.el?.querySelector('.device-canvas');
    copyCanvasSnapshot(focusCanvas, wallCanvas);
  }
  document.getElementById('focus-modal').hidden = true;
  if (STATE.focusPlayer) { STATE.focusPlayer.destroy(); STATE.focusPlayer = null; }
  STATE.focusSerial = null;
  if (prevSerial && STATE.cards.has(prevSerial) && !STATE.players.has(prevSerial)) {
    startWallPlayer(prevSerial);
    const wp = STATE.players.get(prevSerial);
    if (wp && focusHadFrame) wp._hasPainted = true;
  }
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
  if (!tbody || tbody.contains(document.activeElement)) return;
  tbody.innerHTML = '';

  let idx = 1;
  for (const [serial, snap] of STATE.snapshots.entries()) {
    const prof = STATE.profiles.get(serial);
    const st = formatDeviceNetStatus(serial, snap);
    const isp = (!st.locked && prof?.lastKnownIsp) ? ` · ${prof.lastKnownIsp}` : '';

    const tr = document.createElement('tr');
    tr.innerHTML = `
      <td style="font-family:var(--font-mono);color:var(--primary);font-weight:600">#${String(idx++).padStart(2, '0')}</td>
      <td style="font-weight:600">${escHtml(getFriendlyName(serial))}</td>
      <td style="color:var(--text-sec)">${escHtml(prof?.model || 'Android')}</td>
      <td style="font-family:var(--font-mono);color:var(--text-mute)">${escHtml(serial)}</td>
      <td>
        <select class="select-clean tbl-proxy-select" data-s="${escHtml(serial)}" style="max-width:290px;font-size:12.5px;padding:4px 8px">
          ${buildProxyOptionsHtml(serial)}
        </select>
      </td>
      <td><span class="pill-tag ${st.locked ? 'tag-gold' : 'tag-green'}" style="font-family:var(--font-mono)">${escHtml(st.label)}${escHtml(isp)}</span></td>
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

const KEY_QUEUES = new Map();
function enqueueDeviceKeyHttp(serial, keyCode) {
  const prev = KEY_QUEUES.get(serial) || Promise.resolve();
  const next = prev.then(() => apiPost(`/api/devices/${encodeURIComponent(serial)}/key`, { keyCode }));
  KEY_QUEUES.set(serial, next.catch(() => { }));
  return next;
}

async function pressKeySingle(serial, keyCode) {
  const pendingPaste = PASTE_QUEUES.get(serial);
  if (pendingPaste) {
    try { await pendingPaste; } catch (_) { }
  }
  const player = (STATE.focusSerial === serial && STATE.focusPlayer?.isConnected)
    ? STATE.focusPlayer
    : STATE.players.get(serial);
  if (player && player.isConnected) {
    player.sendControl(buildControlPacket(OP_KEY_PRESS, keyCode, 0));
    return;
  }
  enqueueDeviceKeyHttp(serial, keyCode).catch(() => { });
}

async function pressKey(serial, keyCode) {
  pressKeySingle(serial, keyCode);
  if (shouldSyncFrom(serial)) {
    for (const t of STATE.selectedSerials) {
      if (t !== serial) pressKeySingle(t, keyCode);
    }
  }
}

const PASTE_QUEUES = new Map();
function enqueueDevicePaste(serial, text) {
  const prev = PASTE_QUEUES.get(serial) || Promise.resolve();
  const next = prev.then(() => apiPost(`/api/devices/${encodeURIComponent(serial)}/paste`, { text }));
  PASTE_QUEUES.set(serial, next.catch(() => { }));
  return next;
}

async function sendTextToDevice(serial, text, silent = false) {
  try {
    await enqueueDevicePaste(serial, text);
    if (shouldSyncFrom(serial)) {
      for (const t of STATE.selectedSerials) {
        if (t !== serial) enqueueDevicePaste(t, text).catch(() => { });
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
    if (res?.message && String(res.message).includes('Chuyển Phiên (Reset 6 Bước)')) {
      toast(res.message, 'info', 3000);
    } else {
      toast(res?.message || 'Đã cập nhật cấu hình bảo vệ IP', res?.success === false ? 'warn' : 'success', 4500);
    }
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
  document.getElementById('btn-rotate-selected')?.addEventListener('click', () => batchUsbNetwork('rotate-now'));

  document.getElementById('btn-detect-dcom').addEventListener('click', async (ev) => {
    await withActionLock('detect-dcom', ev.currentTarget, async () => {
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
  });

  document.getElementById('btn-proxy-import').addEventListener('click', async (ev) => {
    await withActionLock('proxy-import', ev.currentTarget, async () => {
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
      : '<span class="pill-tag tag-red">Rớt / Lỗi</span>';

    const tr = document.createElement('tr');
    tr.innerHTML = `
      <td style="font-family:var(--font-mono);font-weight:600">${escHtml(p.host)}:${p.port}</td>
      <td>${ownerBadge}</td>
      <td style="font-family:var(--font-mono);color:var(--emerald-text);font-weight:500">${escHtml(ipText)}</td>
      <td style="color:var(--text-sec);max-width:180px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap" title="${escHtml(rotUrl)}">
        ${rotUrl ? 'Có Link Reset' : 'Proxy tĩnh / Tự xoay'}
      </td>
      <td><span class="pill-tag tag-indigo">${escHtml(cronTxt)}</span></td>
      <td>${health}</td>
      <td style="text-align:right">
        <button class="btn-outline btn-danger-outline btn-xs btn-del-proxy" data-id="${escHtml(p.id)}">Xóa</button>
      </td>`;
    tbody.appendChild(tr);
  }

  tbody.querySelectorAll('.btn-del-proxy').forEach(b =>
    b.addEventListener('click', async () => {
      if (!confirm('Xóa Proxy này và khóa HardKillSwitch các máy đang dùng nó?')) return;
      try {
        await apiFetch('DELETE', `/api/proxies/${encodeURIComponent(b.dataset.id)}?confirm=true`);
        await loadProxies();
        toast('Đã xóa Proxy', 'warn');
      } catch (err) {
        toast(`Lỗi xóa Proxy: ${err.message}`, 'error');
      }
    }));
}

// ============================================================================
// ── Navigation, Captcha & Logs ───────────────────────────────────────────────
// ============================================================================
function closeMobileSidebar() {
  document.getElementById('sidebar')?.classList.remove('is-open');
  const bd = document.getElementById('sidebar-backdrop');
  if (bd) bd.hidden = true;
}

function openMobileSidebar() {
  document.getElementById('sidebar')?.classList.add('is-open');
  const bd = document.getElementById('sidebar-backdrop');
  if (bd) bd.hidden = false;
}

function activateWorkspaceTab(tab) {
  if (!tab) return;
  document.querySelectorAll('.nav-item[data-tab], .mobile-tab-btn[data-tab]').forEach(b => {
    b.classList.toggle('active', b.dataset.tab === tab);
  });
  document.querySelectorAll('.view-pane').forEach(p => { p.classList.remove('active'); p.hidden = true; });
  const pane = document.getElementById(`tab-${tab}`);
  if (pane) {
    pane.classList.add('active');
    pane.hidden = false;
    pane.scrollTop = 0;
  }
  closeMobileSidebar();
  if (tab === 'logs') loadIpLogs();
  if (tab === 'table') renderDeviceTable();
  if (tab === 'proxies') loadProxies();
  if (tab === 'shares') loadShares();
  if (tab === 'orders') loadOrders();
}

function wireNavigation() {
  document.querySelectorAll('.nav-item[data-tab], .mobile-tab-btn[data-tab]').forEach(btn => {
    btn.addEventListener('click', () => activateWorkspaceTab(btn.dataset.tab));
  });

  document.getElementById('btn-mobile-menu')?.addEventListener('click', () => {
    const sb = document.getElementById('sidebar');
    if (sb?.classList.contains('is-open')) closeMobileSidebar();
    else openMobileSidebar();
  });
  document.getElementById('btn-sidebar-close')?.addEventListener('click', closeMobileSidebar);
  document.getElementById('sidebar-backdrop')?.addEventListener('click', closeMobileSidebar);
}

// ============================================================================
// ── Zero-Install Customer HTTPS Gateway Studio ───────────────────────────────
// ============================================================================
function startShareStatusPolling() {
  clearInterval(STATE.shareIntervalId);
  STATE.shareIntervalId = setInterval(() => {
    if (STATE.token && !document.hidden) loadShares(true);
  }, 12000);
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

function buildCustomerShareUrl(share, secretOverride = null) {
  const base = (STATE.publicShareBaseUrl || `${STATE.apiBase}`).replace(/\/+$/, '');
  const secret = secretOverride || share.secretKey || STATE.shareSecrets.get(share.id) || '';
  if (!secret) return `${base}/s/${encodeURIComponent(share.id)}?k=••••••••`;
  return `${base}/s/${encodeURIComponent(share.id)}?k=${encodeURIComponent(secret)}`;
}

async function resolveShareSecret(share) {
  const cached = share.secretKey || STATE.shareSecrets.get(share.id);
  if (cached) return cached;
  const res = await apiGet(`/api/shares/${encodeURIComponent(share.id)}/secret`);
  if (res?.secretKey) STATE.shareSecrets.set(share.id, res.secretKey);
  return res?.secretKey || '';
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
      liveHtml = `<span style="color:var(--emerald-text);font-weight:600">● ${viewers} thiết bị đang xem</span>`;
    } else if (STATE.publicShareBaseUrl) {
      liveHtml = `<span style="color:var(--primary);font-size:12px;font-weight:500">● Link HTTPS sẵn sàng</span>`;
    }

    let expText = 'Vô thời hạn';
    if (s.expiresUtc) {
      expText = s.isExpired
        ? 'Đã hết hạn'
        : `Hết hạn: ${new Date(s.expiresUtc).toLocaleString('vi-VN')}`;
    }

    const stateBadge = (!s.isActive || s.isExpired)
      ? `<span class="pill-tag tag-red">🔒 Tạm khóa</span>`
      : `<span class="pill-tag tag-green">● Đang mở</span>`;

    const fullLink = buildCustomerShareUrl(s);

    tr.innerHTML = `
      <td><strong>${escHtml(s.customerName)}</strong><div style="font-size:11px;color:var(--text-mute);font-family:var(--font-mono);max-width:250px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap" title="${escHtml(fullLink)}">${escHtml(fullLink)}</div></td>
      <td>${devLabels || '—'}</td>
      <td>${permHtml}</td>
      <td>${liveHtml}</td>
      <td>${stateBadge}<div style="font-size:11px;color:var(--text-sec);margin-top:2px">${escHtml(expText)}</div></td>
      <td style="text-align:right;white-space:nowrap">
        <button class="btn-primary btn-xs btn-copy-share" data-id="${escHtml(s.id)}" title="Copy đường dẫn HTTPS gửi qua Zalo/Messenger cho khách bấm vào xem ngay!">📋 Copy Link Gửi Khách</button>
        <button class="btn-outline btn-xs btn-preview-share" data-id="${escHtml(s.id)}" title="Mở xem thử đúng giao diện mà khách nhìn thấy">Xem thử</button>
        <button class="btn-outline btn-xs btn-toggle-active" data-id="${escHtml(s.id)}">${s.isActive ? 'Khóa' : 'Mở lại'}</button>
        <button class="btn-outline btn-danger-outline btn-xs btn-del-share" data-id="${escHtml(s.id)}">Thu hồi</button>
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
      try {
        const secret = await resolveShareSecret(item);
        const url = buildCustomerShareUrl(item, secret);
        await navigator.clipboard.writeText(url);
        if (url.includes('localhost') || url.includes('127.0.0.1')) {
          toast('Cổng HTTPS từ xa đang khởi tạo (chờ ~3 giây rồi bấm Copy lại để lấy Link https:// cho khách ở xa)!', 'warn', 4500);
        } else {
          toast(`Đã Copy Link HTTPS từ xa: ${url}`, 'success', 4200);
        }
      } catch (err) {
        toast(`Không lấy được secret chia sẻ: ${err.message}`, 'error');
      }
    }));

  tbody.querySelectorAll('.btn-preview-share').forEach(btn =>
    btn.addEventListener('click', async () => {
      const item = STATE.shares.find(x => x.id === btn.dataset.id);
      if (!item) return;
      try {
        const secret = await resolveShareSecret(item);
        const url = buildCustomerShareUrl(item, secret);
        window.open(url, '_blank', 'noopener');
      } catch (err) {
        toast(`Không mở được xem thử: ${err.message}`, 'error');
      }
    }));

  tbody.querySelectorAll('.btn-toggle-active').forEach(btn =>
    btn.addEventListener('click', async () => {
      const item = STATE.shares.find(x => x.id === btn.dataset.id);
      if (!item) return;
      try {
        await apiFetch('PUT', `/api/shares/${encodeURIComponent(item.id)}`, { isActive: !item.isActive });
        await loadShares(true);
        toast(item.isActive ? `Đã tạm khóa & ngắt kết nối Link của "${item.customerName}"` : `Đã mở lại Link cho "${item.customerName}"`, 'info');
      } catch (err) {
        toast(`Lỗi cập nhật Link chia sẻ: ${err.message}`, 'error');
      }
    }));

  tbody.querySelectorAll('.btn-del-share').forEach(btn =>
    btn.addEventListener('click', async () => {
      const item = STATE.shares.find(x => x.id === btn.dataset.id);
      if (!item || !confirm(`Thu hồi vĩnh viễn Link chia sẻ của "${item.customerName}"?`)) return;
      try {
        await apiFetch('DELETE', `/api/shares/${encodeURIComponent(item.id)}?confirm=true`);
        await loadShares(true);
        toast(`Đã thu hồi vĩnh viễn Link của "${item.customerName}"`, 'warn');
      } catch (err) {
        toast(`Lỗi thu hồi Link: ${err.message}`, 'error');
      }
    }));
}

function wireShareStudio() {
  const closeDrawer = () => { document.getElementById('share-drawer').hidden = true; };
  document.getElementById('btn-open-share-drawer')?.addEventListener('click', () => openShareDrawer());
  document.getElementById('btn-open-share-drawer-2')?.addEventListener('click', () => openShareDrawer());
  document.getElementById('btn-share-drawer-close')?.addEventListener('click', closeDrawer);
  document.getElementById('btn-share-drawer-cancel')?.addEventListener('click', closeDrawer);

  document.getElementById('btn-refresh-tunnel')?.addEventListener('click', async (ev) => {
    await withActionLock('refresh-tunnel', ev.currentTarget, async () => {
      try {
        await apiPost('/api/shares/refresh-tunnel', {});
        toast('Đang làm mới đường truyền HTTPS công khai (chờ ~3 giây)…', 'info', 3500);
        setTimeout(() => loadShares(true), 3500);
      } catch (err) {
        toast(`Lỗi làm mới tunnel: ${err.message}`, 'error');
      }
    });
  });

  document.getElementById('btn-share-create-submit')?.addEventListener('click', async (ev) => {
    await withActionLock('share-create', ev.currentTarget, async () => {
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
        if (created?.id && created?.secretKey) {
          STATE.shareSecrets.set(created.id, created.secretKey);
        }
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
  });

  document.getElementById('viewer-url-form')?.addEventListener('submit', async (e) => {
    e.preventDefault();
    const val = document.getElementById('viewer-base-url-input').value.trim();
    await apiPost('/api/shares/viewer-config', { viewerBaseUrl: val });
    await loadShares();
    toast(val ? `Đã lưu tên miền riêng: ${val}` : 'Đã chuyển về Link HTTPS tự động miễn phí', 'success');
  });
}

function handleAuthSessionUpdated(snap) {
  if (!snap || !snap.deviceSerial) return;
  STATE.authSessions.set(snap.deviceSerial, snap);

  if (snap.lastError && snap.lastError.requiresManualIntervention) {
    const code = snap.lastErrorCode || snap.state;
    toast(`[${getFriendlyName(snap.deviceSerial)}] ${code}: ${snap.lastError.operatorGuidance || snap.lastMessage}`, 'warn', 6500);
  }
}

function handleCaptchaEvent(payload) {
  const { serial, detail, label, errorCode } = payload;
  STATE.captchaSerial = serial;
  const heading = errorCode
    ? `Cảnh báo mã lỗi ${errorCode}: ${getFriendlyName(serial)}`
    : `Cần xác minh / Captcha: ${getFriendlyName(serial)}`;
  document.getElementById('captcha-modal-title').textContent = heading;
  document.getElementById('captcha-detail').textContent = detail || label || '';
  const oldCanvas = document.getElementById('captcha-canvas');
  if (STATE.captchaPlayer) { STATE.captchaPlayer.destroy(); STATE.captchaPlayer = null; }
  const freshCanvas = oldCanvas.cloneNode(false);
  oldCanvas.parentNode.replaceChild(freshCanvas, oldCanvas);
  STATE.captchaPlayer = new H264Player(freshCanvas, serial, STATE.wsBase, STATE.token);
  STATE.captchaPlayer.start();
  wireCanvasInteractive(freshCanvas, serial);
  document.getElementById('captcha-modal').hidden = false;
}

function wireCaptchaModal() {
  const close = () => {
    document.getElementById('captcha-modal').hidden = true;
    if (STATE.captchaPlayer) { STATE.captchaPlayer.destroy(); STATE.captchaPlayer = null; }
    STATE.captchaSerial = null;
  };
  document.getElementById('btn-captcha-close').addEventListener('click', close);
  document.getElementById('btn-captcha-reset').addEventListener('click', async (ev) => {
    await withActionLock('captcha-reset', ev.currentTarget, async () => {
      if (STATE.captchaSerial) await apiPost(`/api/devices/${encodeURIComponent(STATE.captchaSerial)}/reset-circuit-breaker`);
      close();
    });
  });
  document.getElementById('btn-captcha-rotate-ip').addEventListener('click', async (ev) => {
    await withActionLock('captcha-rotate-ip', ev.currentTarget, async () => {
      if (STATE.captchaSerial) await applyDeviceUsbNetwork(STATE.captchaSerial, 'rotate-now');
      close();
    });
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

// ============================================================================
// ── Shopee Order Capture, Carrier Tracking & T3 Reconciliation Studio ────────
// ============================================================================
function getVietnamTodayIso() {
  const vnStr = new Date().toLocaleDateString('en-CA', { timeZone: 'Asia/Ho_Chi_Minh' });
  return /^\d{4}-\d{2}-\d{2}$/.test(vnStr) ? vnStr : new Date().toISOString().slice(0, 10);
}

function wireOrdersStudio() {
  const dateInp = document.getElementById('orders-date-input');
  if (dateInp && !dateInp.value) dateInp.value = getVietnamTodayIso();

  dateInp?.addEventListener('change', () => { STATE.ordersPagination.page = 1; loadOrders(); });
  document.getElementById('orders-serial-filter')?.addEventListener('change', () => { STATE.ordersPagination.page = 1; loadOrders(); });
  document.getElementById('orders-status-filter')?.addEventListener('change', () => { STATE.ordersPagination.page = 1; loadOrders(); });
  document.getElementById('orders-account-filter')?.addEventListener('input', () => {
    STATE.ordersPagination.page = 1;
    clearTimeout(_ordersDebounceTimer);
    _ordersDebounceTimer = setTimeout(() => loadOrders(), 260);
  });
  document.getElementById('orders-search-filter')?.addEventListener('input', () => {
    STATE.ordersPagination.page = 1;
    clearTimeout(_ordersDebounceTimer);
    _ordersDebounceTimer = setTimeout(() => loadOrders(), 260);
  });
  document.getElementById('btn-orders-prev-page')?.addEventListener('click', () => {
    if (STATE.ordersPagination.page > 1) {
      STATE.ordersPagination.page -= 1;
      loadOrders();
    }
  });
  document.getElementById('btn-orders-next-page')?.addEventListener('click', () => {
    if (STATE.ordersPagination.page < STATE.ordersPagination.totalPages) {
      STATE.ordersPagination.page += 1;
      loadOrders();
    }
  });

  document.getElementById('btn-orders-refresh-tracking')?.addEventListener('click', async (ev) => {
    await withActionLock('orders-refresh', ev.currentTarget, async () => {
      toast('Đang quét trạng thái vận đơn SPX/GHN/J&T cho các đơn chưa kết thúc…', 'info', 3000);
      try {
        const res = await apiPost('/api/orders/refresh-tracking', {});
        await loadOrders(true);
        toast(res?.message || 'Đã cập nhật trạng thái vận đơn!', 'success', 3800);
      } catch (err) {
        toast(`Lỗi quét vận đơn: ${err.message}`, 'error');
      }
    });
  });

  document.getElementById('btn-orders-export-excel')?.addEventListener('click', async (ev) => {
    await withActionLock('orders-export', ev.currentTarget, async () => {
      const dateVal    = document.getElementById('orders-date-input')?.value || getVietnamTodayIso();
      const serialVal  = document.getElementById('orders-serial-filter')?.value || '';
      const accountVal = document.getElementById('orders-account-filter')?.value.trim() || '';
      const statusVal  = document.getElementById('orders-status-filter')?.value || '';
      const searchVal  = document.getElementById('orders-search-filter')?.value.trim() || '';
      const scopeVal   = document.getElementById('orders-export-scope')?.value || 'filtered';
      const qs = new URLSearchParams({ date: dateVal, scope: scopeVal });
      if (scopeVal !== 'daily') {
        if (serialVal) qs.set('serial', serialVal);
        if (accountVal) qs.set('account', accountVal);
        if (statusVal) qs.set('status', statusVal);
        if (searchVal) qs.set('search', searchVal);
      }
      try {
        const res = await fetch(`${STATE.apiBase}/api/orders/export-excel?${qs.toString()}`, {
          headers: { 'X-Api-Key': STATE.token }
        });
        if (!res.ok) throw new Error(`HTTP ${res.status}`);
        const blob = await res.blob();
        const url = URL.createObjectURL(blob);
        const a = document.createElement('a');
        a.href = url;
        a.download = `BoxPhone_ShopeeOrders_${dateVal}${scopeVal === 'daily' ? '' : '_Filtered'}.xlsx`;
        a.click();
        setTimeout(() => URL.revokeObjectURL(url), 3000);
        toast(`Đã tải file Excel đối soát (${scopeVal === 'daily' ? 'Toàn ngày' : 'Theo bộ lọc'}) ngày ${dateVal}`, 'success');
      } catch (err) {
        toast(`Lỗi xuất Excel: ${err.message}`, 'error');
      }
    });
  });

  document.getElementById('btn-orders-send-t3')?.addEventListener('click', async (ev) => {
    await withActionLock('orders-send-t3', ev.currentTarget, async () => {
      const dateVal = document.getElementById('orders-date-input')?.value || getVietnamTodayIso();
      toast(`Đang tạo Excel & đẩy báo cáo đối soát ngày ${dateVal} sang T3…`, 'info', 3200);
      try {
        const res = await apiPost('/api/orders/send-t3', { date: dateVal });
        await loadOrders(true);
        toast(res?.message || 'Đã gửi báo cáo đối soát sang T3!', res?.success === false ? 'warn' : 'success', 4800);
      } catch (err) {
        toast(`Lỗi gửi đối soát T3: ${err.message}`, 'error');
      }
    });
  });

  document.getElementById('btn-orders-create-t3-link')?.addEventListener('click', () => {
    document.getElementById('t3-token-modal').hidden = false;
    setTimeout(() => document.getElementById('t3-partner-name-input')?.focus(), 40);
  });

  document.getElementById('btn-t3-token-submit')?.addEventListener('click', async (ev) => {
    await withActionLock('t3-token-create', ev.currentTarget, async () => {
      const partnerName = document.getElementById('t3-partner-name-input')?.value.trim() || '';
      const expireHours = parseInt(document.getElementById('t3-expire-select')?.value || '72', 10);
      const lockDate = document.getElementById('t3-lock-date-cb')?.checked;
      const selectedDate = document.getElementById('orders-date-input')?.value || getVietnamTodayIso();

      try {
        const created = await apiPost('/api/orders/t3-token', {
          partnerName,
          expireHours,
          date: lockDate ? selectedDate : null
        });
        document.getElementById('t3-token-modal').hidden = true;
        await loadT3Tokens();
        try { await navigator.clipboard.writeText(created.reconcileUrl); } catch (_) { }
        toast(`Đã tạo & Copy Link Đối Soát T3 cho "${created.partnerName}"!`, 'success', 4500);
        window.open(created.reconcileUrl, '_blank', 'noopener');
      } catch (err) {
        toast(`Lỗi tạo Link T3: ${err.message}`, 'error');
      }
    });
  });

  document.getElementById('orders-manual-capture-form')?.addEventListener('submit', async (e) => {
    e.preventDefault();
    const submitBtn = e.currentTarget?.querySelector('button[type="submit"]');
    await withActionLock('orders-manual-capture', submitBtn, async () => {
      const inp = document.getElementById('orders-manual-input');
      const ser = document.getElementById('orders-manual-serial')?.value || 'MANUAL';
      const text = inp?.value.trim() || '';
      if (!text) return;

      try {
        const res = await apiPost('/api/orders/capture', { deviceSerial: ser, text });
        inp.value = '';
        await loadOrders(true);
        toast(res?.message || 'Đã xử lý mã clipboard!', res?.kind === 'Ignored' ? 'warn' : 'success', 3500);
      } catch (err) {
        toast(`Lỗi bắt mã: ${err.message}`, 'error');
      }
    });
  });
}

let _ordersDebounceTimer = null;
let _ordersLoadSeq = 0;

function handleRealtimeOrderEvent(orderDto, isNewCapture) {
  if (!orderDto || !orderDto.orderSn) return;
  if (isNewCapture) {
    toast(`🛍️ Đã tự động bắt đơn Shopee mới: ${orderDto.orderSn} (${getFriendlyName(orderDto.deviceSerial)})`, 'success', 4200);
  }
  clearTimeout(_ordersDebounceTimer);
  _ordersDebounceTimer = setTimeout(() => loadOrders(true), 350);
}

async function loadOrders(silent = false) {
  const seq = ++_ordersLoadSeq;
  try {
    const dateInp = document.getElementById('orders-date-input');
    if (dateInp && !dateInp.value) dateInp.value = getVietnamTodayIso();

    const dateVal    = dateInp?.value || getVietnamTodayIso();
    const serialVal  = document.getElementById('orders-serial-filter')?.value || '';
    const accountVal = document.getElementById('orders-account-filter')?.value.trim() || '';
    const statusVal  = document.getElementById('orders-status-filter')?.value || '';
    const searchVal  = document.getElementById('orders-search-filter')?.value.trim() || '';

    const qs = new URLSearchParams({
      date: dateVal,
      page: String(STATE.ordersPagination.page || 1),
      pageSize: String(STATE.ordersPagination.pageSize || 50)
    });
    if (serialVal) qs.set('serial', serialVal);
    if (accountVal) qs.set('account', accountVal);
    if (statusVal) qs.set('status', statusVal);
    if (searchVal) qs.set('search', searchVal);

    const [data] = await Promise.all([
      apiGet(`/api/orders?${qs.toString()}`),
      loadT3Tokens()
    ]);

    if (seq !== _ordersLoadSeq) return; // Discard stale out-of-order response

    STATE.orders = Array.isArray(data?.items) ? data.items : [];
    const pg = data?.pagination || { page: 1, pageSize: 50, totalCount: STATE.orders.length, totalPages: 1 };
    STATE.ordersPagination = pg;
    const pgInfoEl = document.getElementById('orders-page-info');
    if (pgInfoEl) pgInfoEl.textContent = `Trang ${pg.page}/${pg.totalPages} · ${pg.totalCount} đơn`;
    const prevBtn = document.getElementById('btn-orders-prev-page');
    const nextBtn = document.getElementById('btn-orders-next-page');
    if (prevBtn) prevBtn.disabled = pg.page <= 1;
    if (nextBtn) nextBtn.disabled = pg.page >= pg.totalPages;
    STATE.orderAccounts.clear();
    for (const acc of (data?.accounts || [])) {
      if (acc.assignedDeviceSerial) STATE.orderAccounts.set(acc.assignedDeviceSerial, acc.username || '');
    }

    const kpi = data?.kpi || {};
    document.getElementById('kpi-orders-total').textContent = String(kpi.total || 0);
    document.getElementById('kpi-orders-completed').textContent = String(kpi.completed || 0);
    document.getElementById('kpi-orders-transit').textContent = String(kpi.inTransit || 0);
    document.getElementById('kpi-orders-cancelled').textContent = String(kpi.cancelledOrFailed || 0);
    document.getElementById('orders-today-count').textContent = String(kpi.total || 0);

    syncOrderDeviceSelects();
    renderOrderAccountsList();
    renderOrdersTable();
  } catch (err) {
    if (!silent) toast(`Không tải được danh sách đơn: ${err.message}`, 'error');
  }
}

function syncOrderDeviceSelects() {
  const allSerials = Array.from(new Set([
    ...STATE.cards.keys(),
    ...STATE.profiles.keys(),
    ...STATE.orderAccounts.keys()
  ]));

  const filterSel = document.getElementById('orders-serial-filter');
  if (filterSel) {
    const prev = filterSel.value;
    filterSel.innerHTML = `<option value="">Tất cả thiết bị</option>` +
      allSerials.map(s => `<option value="${escHtml(s)}" ${s === prev ? 'selected' : ''}>${escHtml(getFriendlyName(s))} (${escHtml(s)})</option>`).join('');
  }

  const manualSel = document.getElementById('orders-manual-serial');
  if (manualSel) {
    const prevM = manualSel.value;
    manualSel.innerHTML = `<option value="MANUAL">Ghi thủ công</option>` +
      allSerials.map(s => `<option value="${escHtml(s)}" ${s === prevM ? 'selected' : ''}>${escHtml(getFriendlyName(s))}</option>`).join('');
  }
}

function renderOrderAccountsList() {
  const box = document.getElementById('orders-accounts-list');
  if (!box) return;
  if (box.contains(document.activeElement) && document.activeElement.classList.contains('acc-user-inp')) return;

  const allSerials = Array.from(new Set([
    ...STATE.cards.keys(),
    ...STATE.profiles.keys()
  ]));

  if (!allSerials.length) {
    box.innerHTML = `<div style="color:var(--text-mute);font-size:12px;padding:6px">Cắm điện thoại qua USB để gắn tên Tài khoản Shopee cho từng máy.</div>`;
    return;
  }

  box.innerHTML = allSerials.map((s, idx) => {
    const currentUser = STATE.orderAccounts.get(s) || '';
    return `
      <div class="account-bind-row">
        <span style="font-family:var(--font-mono);color:var(--primary-hi);font-size:12px;min-width:28px">#${String(idx + 1).padStart(2, '0')}</span>
        <strong style="min-width:115px;font-size:12.5px">${escHtml(getFriendlyName(s))}</strong>
        <input type="text" class="text-input acc-user-inp" data-s="${escHtml(s)}" value="${escHtml(currentUser)}"
          placeholder="Nhập username Shopee của máy này…" style="height:28px;font-size:12px;padding:0 9px" />
        <button type="button" class="btn-primary btn-xs btn-save-acc" data-s="${escHtml(s)}">Lưu TK</button>
      </div>`;
  }).join('');

  box.querySelectorAll('.btn-save-acc').forEach(btn => {
    btn.addEventListener('click', async () => {
      const serial = btn.dataset.s;
      const inp = box.querySelector(`.acc-user-inp[data-s="${CSS.escape(serial)}"]`);
      const username = inp?.value.trim() || '';
      try {
        await apiPost('/api/orders/accounts', { deviceSerial: serial, username });
        STATE.orderAccounts.set(serial, username);
        await loadOrders(true);
        toast(username
          ? `Đã gắn TK Shopee "${username}" cho ${getFriendlyName(serial)}`
          : `Đã xóa TK Shopee khỏi ${getFriendlyName(serial)}`, 'success');
      } catch (err) {
        toast(`Lỗi lưu TK Shopee: ${err.message}`, 'error');
      }
    });
  });
}

async function loadT3Tokens() {
  try {
    const list = await apiGet('/api/orders/t3-tokens');
    STATE.t3Tokens = Array.isArray(list) ? list : [];
    const box = document.getElementById('t3-active-links-box');
    if (!box) return;

    if (!STATE.t3Tokens.length) {
      box.innerHTML = `<div style="color:var(--text-mute)">Chưa tạo Link đối soát T3 nào — Bấm <strong>🔗 Tạo Link Đối Soát T3</strong> để cấp cổng riêng cho kế toán / đối tác.</div>`;
      return;
    }

    box.innerHTML = STATE.t3Tokens.map(t => {
      const exp = new Date(t.expiresUtc).toLocaleString('vi-VN');
      const scopeTxt = t.dateFilter ? `Ngày ${t.dateFilter}` : 'Mọi ngày';
      return `
        <div style="display:flex;align-items:center;justify-content:space-between;gap:8px;padding:4px 0;border-bottom:1px solid var(--border)">
          <span><strong>${escHtml(t.partnerName)}</strong> · <span style="color:var(--text-sec)">${escHtml(scopeTxt)} · HSD: ${escHtml(exp)}</span></span>
          <button type="button" class="btn-outline btn-xs btn-revoke-t3" data-id="${escHtml(t.id)}" style="color:var(--danger)">Thu hồi</button>
        </div>`;
    }).join('');

    box.querySelectorAll('.btn-revoke-t3').forEach(b => {
      b.addEventListener('click', async () => {
        if (!confirm('Thu hồi Link đối soát T3 này?')) return;
        try {
          await apiFetch('DELETE', `/api/orders/t3-tokens/${encodeURIComponent(b.dataset.id)}?confirm=true`);
          await loadT3Tokens();
          toast('Đã thu hồi Link đối soát T3', 'warn');
        } catch (err) {
          toast(`Lỗi thu hồi Link T3: ${err.message}`, 'error');
        }
      });
    });
  } catch (_) { }
}

function renderOrdersTable() {
  const tbody = document.getElementById('orders-table-tbody');
  if (!tbody) return;

  if (!STATE.orders.length) {
    tbody.innerHTML = `
      <tr>
        <td colspan="8" style="text-align:center;color:var(--text-mute);padding:28px">
          Chưa có đơn hàng nào trong ngày này — Khi điện thoại bấm nút <strong>Sao chép</strong> mã đơn trên App Shopee, đơn sẽ nhảy lên đây tức thì!
        </td>
      </tr>`;
    return;
  }

  tbody.innerHTML = STATE.orders.map(o => {
    const stCls = o.status === 'ConfirmedCompleted' ? 'order-st-completed'
      : (o.status === 'CancelledOrFailed' ? 'order-st-cancelled' : 'order-st-transit');
    const lockTag = o.isFinalState ? ' 🔒' : '';

    const proofName = o.proofImagePath ? String(o.proofImagePath).split('/').pop() : '';
    const proofHtml = proofName && /^[A-Za-z0-9._-]+\.(?:jpg|jpeg)$/i.test(proofName)
      ? `<div style="margin-top:2px"><a href="#" class="btn-view-proof" data-proof="${escHtml(proofName)}" style="color:var(--primary);font-size:11.5px;text-decoration:none">📷 Xem ảnh đơn</a></div>`
      : '';

    const trkHtml = o.trackingNumber
      ? `<div style="font-family:var(--font-mono);font-weight:600">${escHtml(o.trackingNumber)} <span class="pill-tag tag-indigo">${escHtml(o.carrierCode || 'SPX')}</span></div>`
      : `<button type="button" class="btn-outline btn-xs btn-set-trk" data-sn="${escHtml(o.orderSn)}">+ Gắn MVĐ</button>`;

    const t3Badge = o.syncedToT3
      ? `<span class="pill-tag tag-green">✓ ${escHtml(o.t3ReconcileStatus || 'Đã đồng bộ T3')}</span>`
      : `<span class="pill-tag tag-indigo">${escHtml(o.t3ReconcileStatus || 'Chờ đối soát')}</span>`;

    return `
      <tr>
        <td>
          <strong style="font-family:var(--font-mono)">${escHtml(o.orderSn)}</strong>
          ${proofHtml}
        </td>
        <td>${trkHtml}</td>
        <td>
          <div style="font-weight:600">${escHtml(getFriendlyName(o.deviceSerial))}</div>
          <div style="font-size:12px;color:var(--emerald-text)">TK: ${escHtml(o.accountUsername || 'Chưa gắn')}</div>
        </td>
        <td style="font-family:var(--font-mono);color:var(--text-sec)">${escHtml(o.exitProxyIp || '—')}</td>
        <td>
          <span class="order-status-pill ${stCls}">${escHtml(o.statusLabel)}${lockTag}</span>
          <div style="font-size:11.5px;color:var(--text-mute);margin-top:2px">${escHtml(o.rawStatusText || '')}</div>
        </td>
        <td>${t3Badge}</td>
        <td style="font-size:12px;color:var(--text-sec)">${escHtml(o.lastCheckedVn || '')}</td>
        <td style="text-align:right;white-space:nowrap">
          <select class="select-clean sel-ord-st" data-sn="${escHtml(o.orderSn)}" style="font-size:12px;padding:3px 6px" ${o.isFinalState ? 'disabled title="Đơn đã ở trạng thái kết thúc"' : ''}>
            <option value="InTransit" ${o.status === 'InTransit' ? 'selected' : ''}>Đang vận chuyển</option>
            <option value="ConfirmedCompleted" ${o.status === 'ConfirmedCompleted' ? 'selected' : ''}>Hoàn thành</option>
            <option value="CancelledOrFailed" ${o.status === 'CancelledOrFailed' ? 'selected' : ''}>Đã hủy / Lỗi</option>
          </select>
          <button type="button" class="btn-outline btn-danger-outline btn-xs btn-del-ord" data-sn="${escHtml(o.orderSn)}">Xóa</button>
        </td>
      </tr>`;
  }).join('');

  tbody.querySelectorAll('.btn-view-proof').forEach(link => {
    link.addEventListener('click', async (e) => {
      e.preventDefault();
      const file = link.dataset.proof;
      if (!file) return;
      try {
        const res = await fetch(`${STATE.apiBase}/api/orders/proof/${encodeURIComponent(file)}`, {
          headers: { 'X-Api-Key': STATE.token }
        });
        if (!res.ok) throw new Error(`HTTP ${res.status}`);
        const blob = await res.blob();
        const url = URL.createObjectURL(blob);
        window.open(url, '_blank', 'noopener,noreferrer');
        setTimeout(() => URL.revokeObjectURL(url), 60_000);
      } catch (err) {
        toast(`Không thể tải ảnh đơn: ${err.message}`, 'error');
      }
    });
  });

  tbody.querySelectorAll('.btn-set-trk').forEach(btn => {
    btn.addEventListener('click', async () => {
      const sn = btn.dataset.sn;
      const tn = prompt(`Nhập mã vận đơn (SPXVN / GHN / 84...) cho đơn ${sn}:`);
      if (!tn || !tn.trim()) return;
      try {
        await apiFetch('PUT', `/api/orders/${encodeURIComponent(sn)}`, { trackingNumber: tn.trim() });
        await loadOrders(true);
        toast(`Đã gắn mã vận đơn cho ${sn}`, 'success');
      } catch (err) {
        toast(`Lỗi gắn mã vận đơn: ${err.message}`, 'error');
      }
    });
  });

  tbody.querySelectorAll('.sel-ord-st').forEach(sel => {
    sel.addEventListener('change', async () => {
      const sn = sel.dataset.sn;
      try {
        await apiFetch('PUT', `/api/orders/${encodeURIComponent(sn)}`, { status: sel.value });
        await loadOrders(true);
        toast(`Đã cập nhật trạng thái đơn ${sn}`, 'success');
      } catch (err) {
        toast(`Lỗi cập nhật trạng thái: ${err.message}`, 'error');
      }
    });
  });

  tbody.querySelectorAll('.btn-del-ord').forEach(btn => {
    btn.addEventListener('click', async () => {
      const sn = btn.dataset.sn;
      if (!confirm(`Xóa đơn hàng ${sn}?`)) return;
      try {
        await apiFetch('DELETE', `/api/orders/${encodeURIComponent(sn)}?confirm=true`);
        await loadOrders(true);
        toast(`Đã xóa đơn ${sn}`, 'warn');
      } catch (err) {
        toast(`Lỗi xóa đơn ${sn}: ${err.message}`, 'error');
      }
    });
  });
}

// ============================================================================
// ── 6-Step Session Reset & Approved Profile Template / APK Drawer ────────────
// ============================================================================
function renderCardResetProgress(serial, cardEl, prog) {
  const box = cardEl?.querySelector('.card-reset-progress');
  const btn = cardEl?.querySelector('.card-reset-session-btn');
  if (!box) return;

  if (!prog) {
    box.hidden = true;
    if (btn) btn.disabled = false;
    return;
  }

  box.hidden = false;
  const stepNum = Math.max(1, Math.min(6, prog.step || 1));
  const pct = Math.round((stepNum / 6) * 100);
  const badge = box.querySelector('.card-reset-step-badge');
  const txt = box.querySelector('.card-reset-step-text');
  const fill = box.querySelector('.card-reset-fill');

  if (badge) badge.textContent = `Bước ${stepNum}/${prog.totalSteps || 6}`;
  if (txt) txt.textContent = prog.stepTitle || prog.message || '';
  if (fill) {
    fill.style.width = `${pct}%`;
    fill.className = 'card-reset-fill' +
      (prog.status === 'Failed' ? ' is-failed' : (prog.status === 'Completed' ? ' is-completed' : ''));
  }
  if (btn) {
    btn.disabled = prog.status === 'Running';
    btn.textContent = prog.status === 'Running'
      ? `⏳ Đang Reset Bước ${stepNum}/6…`
      : '↻ Chuyển Phiên (Reset 6 Bước)';
  }
}

function handleSessionResetProgress(dto) {
  if (!dto || !dto.serial) return;
  STATE.resetProgress.set(dto.serial, dto);

  const prof = STATE.profiles.get(dto.serial);
  if (prof) {
    prof.killSwitchLocked = Boolean(dto.killSwitchLocked);
    if (dto.newIp) prof.lastKnownIp = dto.newIp;
    if (dto.newIsp) prof.lastKnownIsp = dto.newIsp;
  }

  const card = STATE.cards.get(dto.serial);
  const snap = STATE.snapshots.get(dto.serial);
  if (card) {
    updatePhoneUnit(dto.serial, card.index, snap);
  }

  if (dto.status === 'Completed') {
    toast(`✅ [${getFriendlyName(dto.serial)}] Hoàn tất Reset 6 Bước → IP mới ${dto.newIp} (READY FOR NEXT SESSION)`, 'success', 4800);
    loadDeviceProfiles();
    loadOrders(true);
  } else if (dto.status === 'Failed') {
    toast(`❌ [${getFriendlyName(dto.serial)}] ${dto.message}`, 'error', 5500);
    loadDeviceProfiles();
  }
}

async function loadSessionResetProgress() {
  try {
    const list = await apiGet('/api/session-reset/progress');
    if (Array.isArray(list)) {
      for (const p of list) {
        if (p?.serial) STATE.resetProgress.set(p.serial, p);
      }
    }
  } catch (_) { }
}

function resolvePreferredApprovedTemplate(serial) {
  const prof = serial ? STATE.profiles.get(serial) : null;
  if (prof?.approvedTemplateId) {
    const assigned = STATE.templates.find(t => t.id === prof.approvedTemplateId && t.isApproved);
    if (assigned) return assigned;
  }
  return STATE.templates.find(t => t.isApproved && !t.forceReinstallApks)
    || STATE.templates.find(t => t.isApproved)
    || null;
}

async function triggerDeviceSessionReset(serial) {
  const name = getFriendlyName(serial);
  const approvedTpl = resolvePreferredApprovedTemplate(serial);
  if (!approvedTpl) {
    openTemplateDrawer();
    toast('Chưa có Cấu hình nào được Phê duyệt (IsApproved=true) — Vui lòng bật Phê duyệt trước khi Reset!', 'warn', 4500);
    return;
  }

  const modeHint = approvedTpl.forceReinstallApks ? 'Gỡ & Cài lại APK' : 'Làm sạch nhanh giữ APK';
  if (!confirm(`Xác nhận bảo trì / xóa dữ liệu phiên (${modeHint}) trên ${name}? Thao tác này sẽ đóng ứng dụng mục tiêu và xóa dữ liệu phiên cục bộ.`)) return;
  toast(`🚀 Bắt đầu Chuyển Phiên (${modeHint}) trên ${name}…`, 'info', 3500);
  try {
    const res = await apiPost(`/api/devices/${encodeURIComponent(serial)}/reset-session`, {
      templateId: approvedTpl.id,
      triggerSource: 'Manual',
      resetPurpose: 'PrivacyWipe',
      confirmed: true
    });
    await Promise.all([loadDeviceProfiles(), loadProxies(), loadOrders(true)]);
    const card = STATE.cards.get(serial);
    const snap = STATE.snapshots.get(serial);
    if (card) updatePhoneUnit(serial, card.index, snap);
    if (!res?.success) {
      toast(res?.message || `Reset phiên thất bại trên ${name}`, 'error', 5000);
    }
  } catch (err) {
    toast(`Lỗi Chuyển Phiên ${name}: ${err.message}`, 'error', 4800);
  }
}

async function triggerBatchSessionReset() {
  const targets = getTargetSerials();
  if (!targets.length) {
    toast('Chưa có thiết bị nào được chọn để Chuyển Phiên!', 'warn');
    return;
  }
  const approvedTpl = resolvePreferredApprovedTemplate(null);
  if (!approvedTpl) {
    openTemplateDrawer();
    toast('Vui lòng phê duyệt ít nhất 1 Cấu hình trước khi chạy Reset đồng loạt!', 'warn', 4500);
    return;
  }

  const modeHint = approvedTpl.forceReinstallApks ? 'Gỡ & Cài lại APK' : 'Làm sạch nhanh giữ APK';
  if (!confirm(`Xác nhận đặt lại phiên hàng loạt (${modeHint}) cho ${targets.length} thiết bị?`)) return;
  toast(`🚀 Đang chạy Chuyển Phiên (${modeHint}) đồng loạt trên ${targets.length} máy…`, 'info', 4500);
  try {
    const res = await apiPost('/api/devices/batch-reset-session', {
      serials: targets,
      templateId: approvedTpl.id,
      resetPurpose: 'PrivacyWipe',
      confirmed: true
    });
    await Promise.all([loadDeviceProfiles(), loadProxies(), loadOrders(true)]);
    toast(`Hoàn tất Chuyển Phiên: ${res?.succeeded || 0}/${res?.total || targets.length} máy READY FOR NEXT SESSION!`,
      (res?.failed || 0) > 0 ? 'warn' : 'success', 5000);
  } catch (err) {
    toast(`Lỗi Chuyển Phiên đồng loạt: ${err.message}`, 'error', 4800);
  }
}

function openTemplateDrawer() {
  document.getElementById('template-drawer').hidden = false;
  loadTemplatesAndApkRepo();
}

async function loadTemplatesAndApkRepo(silent = false) {
  try {
    const data = await apiGet('/api/session-reset/templates');
    STATE.templates = Array.isArray(data?.templates) ? data.templates : [];
    STATE.apkPackages = Array.isArray(data?.apkPackages) ? data.apkPackages : [];
    renderTemplatesDrawer();
  } catch (err) {
    if (!silent) toast(`Không tải được cấu hình phê duyệt: ${err.message}`, 'error');
  }
}

function renderTemplatesDrawer() {
  const apkBox = document.getElementById('apk-repo-list');
  if (apkBox) {
    if (!STATE.apkPackages.length) {
      apkBox.innerHTML = `<div style="color:var(--amber-text);font-size:12.5px">Chưa thấy gói APK nào trong <code>tools/apks/</code> — Hãy đặt file <code>base.apk</code> (hoặc Split APKs) vào <code>tools/apks/com.shopee.vn/</code>.</div>`;
    } else {
      apkBox.innerHTML = STATE.apkPackages.map(pkg => {
        const badge = pkg.ready
          ? `<span class="pill-tag tag-green">✓ ${pkg.apkCount} file APK</span>`
          : `<span class="pill-tag tag-gold">Thư mục trống (0 APK)</span>`;
        return `
          <div style="display:flex;justify-content:space-between;align-items:center;padding:6px 0;border-bottom:1px solid var(--border)">
            <code style="font-size:12.5px;color:var(--text-pri);font-weight:500">${escHtml(pkg.packageName)}</code>
            ${badge}
          </div>`;
      }).join('');
    }
  }

  const listBox = document.getElementById('approved-templates-list');
  if (!listBox) return;

  if (!STATE.templates.length) {
    listBox.innerHTML = `<div style="color:var(--text-mute);font-size:12.5px">Chưa có mẫu cấu hình nào.</div>`;
    return;
  }

  listBox.innerHTML = STATE.templates.map(t => {
    const appBadge = t.isApproved
      ? `<span class="pill-tag tag-green">✓ Đã phê duyệt</span>`
      : `<span class="pill-tag tag-red">🔒 Chưa duyệt</span>`;
    const modeBadge = t.forceReinstallApks
      ? `<span class="pill-tag tag-gold">📦 Gỡ &amp; Cài lại APK (~35s)</span>`
      : `<span class="pill-tag tag-indigo">⚡ Làm sạch nhanh · Giữ APK (~5s)</span>`;
    const autoBadge = t.autoResetAfterOrderCaptured
      ? `<span class="pill-tag tag-indigo">↻ Tự Reset sau đơn</span>`
      : '';
    return `
      <div class="approved-tpl-card">
        <div style="display:flex;justify-content:space-between;align-items:center;gap:8px;flex-wrap:wrap">
          <strong>${escHtml(t.name)}</strong>
          <div style="display:flex;gap:5px;flex-wrap:wrap">${modeBadge}${appBadge}${autoBadge}</div>
        </div>
        <div style="font-size:12px;color:var(--text-sec);margin-top:5px">
          Ứng dụng: <code>${escHtml(t.targetPackagesCsv)}</code> · Ngôn ngữ: <code>${escHtml(t.locale)}</code> · Chế độ: Bảo trì / Xóa phiên hợp lệ
        </div>
        <div class="row-gap" style="margin-top:9px;justify-content:flex-end;flex-wrap:wrap">
          <button type="button" class="btn-outline btn-xs btn-tpl-toggle-reinstall" data-id="${escHtml(t.id)}">
            ${t.forceReinstallApks ? '⚡ Chuyển sang Làm sạch nhanh (5s)' : '📦 Chuyển sang Gỡ & Cài lại APK'}
          </button>
          <button type="button" class="btn-outline btn-xs btn-tpl-toggle-auto" data-id="${escHtml(t.id)}">
            ${t.autoResetAfterOrderCaptured ? 'Tắt tự Reset sau đơn' : 'Bật tự Reset sau đơn'}
          </button>
          <button type="button" class="btn-primary btn-xs btn-tpl-toggle-approve" data-id="${escHtml(t.id)}">
            ${t.isApproved ? 'Thu hồi duyệt' : 'Phê duyệt'}
          </button>
          <button type="button" class="btn-outline btn-danger-outline btn-xs btn-tpl-del" data-id="${escHtml(t.id)}">Xóa</button>
        </div>
      </div>`;
  }).join('');

  listBox.querySelectorAll('.btn-tpl-toggle-reinstall').forEach(btn => {
    btn.addEventListener('click', async () => {
      const item = STATE.templates.find(x => x.id === btn.dataset.id);
      if (!item) return;
      const nextVal = !item.forceReinstallApks;
      await apiFetch('PUT', `/api/session-reset/templates/${encodeURIComponent(item.id)}`, { forceReinstallApks: nextVal });
      await loadTemplatesAndApkRepo(true);
      toast(nextVal
        ? `Đã bật Gỡ & Cài mới APK mỗi phiên cho "${item.name}"`
        : `Đã bật Làm sạch nhanh (Giữ APK gốc ~5s) cho "${item.name}"`, 'success');
    });
  });

  listBox.querySelectorAll('.btn-tpl-toggle-approve').forEach(btn => {
    btn.addEventListener('click', async () => {
      const item = STATE.templates.find(x => x.id === btn.dataset.id);
      if (!item) return;
      await apiFetch('PUT', `/api/session-reset/templates/${encodeURIComponent(item.id)}`, { isApproved: !item.isApproved });
      await loadTemplatesAndApkRepo(true);
      toast(!item.isApproved ? `Đã phê duyệt "${item.name}"` : `Đã thu hồi phê duyệt "${item.name}"`, 'success');
    });
  });

  listBox.querySelectorAll('.btn-tpl-toggle-auto').forEach(btn => {
    btn.addEventListener('click', async () => {
      const item = STATE.templates.find(x => x.id === btn.dataset.id);
      if (!item) return;
      await apiFetch('PUT', `/api/session-reset/templates/${encodeURIComponent(item.id)}`, {
        autoResetAfterOrderCaptured: !item.autoResetAfterOrderCaptured
      });
      await loadTemplatesAndApkRepo(true);
      toast(!item.autoResetAfterOrderCaptured
        ? `Đã bật Tự động Reset 6 Bước sau khi bắt đơn cho "${item.name}"`
        : `Đã tắt Tự động Reset sau đơn cho "${item.name}"`, 'info');
    });
  });

  listBox.querySelectorAll('.btn-tpl-del').forEach(btn => {
    btn.addEventListener('click', async () => {
      if (!confirm('Xóa cấu hình này?')) return;
      try {
        await apiFetch('DELETE', `/api/session-reset/templates/${encodeURIComponent(btn.dataset.id)}?confirm=true`);
        await loadTemplatesAndApkRepo(true);
        toast('Đã xóa cấu hình', 'warn');
      } catch (err) {
        toast(`Không thể xóa: ${err.message}`, 'warn');
      }
    });
  });
}

function wireTemplateDrawer() {
  const drawer = document.getElementById('template-drawer');
  const close = () => { if (drawer) drawer.hidden = true; };
  document.getElementById('btn-template-drawer-close')?.addEventListener('click', close);
  document.getElementById('btn-template-drawer-cancel')?.addEventListener('click', close);
  drawer?.addEventListener('click', (e) => { if (e.target === drawer) close(); });

  document.getElementById('btn-tpl-create-submit')?.addEventListener('click', async (ev) => {
    await withActionLock('tpl-create', ev.currentTarget, async () => {
      const name = document.getElementById('tpl-name-input')?.value.trim() || '';
      const targetPackagesCsv = document.getElementById('tpl-packages-input')?.value.trim() || 'com.shopee.vn';
      const locale = document.getElementById('tpl-locale-input')?.value.trim() || 'vi-VN';
      const forceReinstallApks = Boolean(document.getElementById('tpl-force-reinstall-cb')?.checked);
      const autoResetAfterOrderCaptured = Boolean(document.getElementById('tpl-auto-reset-cb')?.checked);
      const isApproved = Boolean(document.getElementById('tpl-approved-cb')?.checked);

      if (!name) {
        toast('Vui lòng nhập tên Cấu hình thiết bị!', 'warn');
        return;
      }

      try {
        await apiPost('/api/session-reset/templates', {
          name,
          targetPackagesCsv,
          locale,
          forceReinstallApks,
          rotateSsaidAndGaid: false,
          clearWebViewAndClipboard: true,
          autoResetAfterOrderCaptured,
          isApproved
        });
        document.getElementById('tpl-name-input').value = '';
        const reinstallCb = document.getElementById('tpl-force-reinstall-cb');
        if (reinstallCb) reinstallCb.checked = false;
        await loadTemplatesAndApkRepo(true);
        toast(`Đã lưu cấu hình "${name}"`, 'success');
      } catch (err) {
        toast(`Lỗi tạo cấu hình: ${err.message}`, 'error');
      }
    });
  });
}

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
  return String(str)
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;')
    .replace(/'/g, '&#39;');
}
