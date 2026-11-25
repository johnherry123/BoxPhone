// ===========================================================================
// BoxPhone WebUI — Main Entry Point
// ===========================================================================
import * as signalR from '@microsoft/signalr';
import { DeviceCell, type DeviceSnapshot } from './DeviceCell.js';

// --- Config ----------------------------------------------------------------
const ACCESS_TOKEN = localStorage.getItem('boxphone_token') ?? promptToken();

function promptToken(): string {
  const t = prompt('BoxPhone — Enter access token:') ?? '';
  localStorage.setItem('boxphone_token', t);
  return t;
}

// --- SignalR Hub -----------------------------------------------------------
const hub = new signalR.HubConnectionBuilder()
  .withUrl('/hub/device', { accessTokenFactory: () => ACCESS_TOKEN })
  .withAutomaticReconnect([0, 1000, 3000, 5000, 10000])
  .withHubProtocol(new signalR.JsonHubProtocol())
  .configureLogging(signalR.LogLevel.Warning)
  .build();

// --- State -----------------------------------------------------------------
const cells = new Map<string, DeviceCell>();
const grid  = document.getElementById('device-grid')!;
const statusBar   = document.getElementById('status-bar')!;
const alertPanel  = document.getElementById('alert-panel')!;

// --- Grid layout -----------------------------------------------------------
function updateGridLayout(count: number): void {
  const cols = count <= 2 ? count : count <= 4 ? 2 : count <= 6 ? 3 : count <= 9 ? 3 : 4;
  grid.style.gridTemplateColumns = `repeat(${cols}, 1fr)`;
}

// --- SignalR handlers -------------------------------------------------------
hub.on('OnDeviceStatus', (snapshot: DeviceSnapshot) => {
  let cell = cells.get(snapshot.serial);
  if (!cell) {
    cell = new DeviceCell(snapshot.serial, hub, ACCESS_TOKEN);
    cells.set(snapshot.serial, cell);
    grid.appendChild(cell.element);
    updateGridLayout(cells.size);
  }
  cell.updateSnapshot(snapshot);
});

hub.on('OnAlert', (alert: { deviceSerial: string; type: string; detail: string }) => {
  showAlert(alert);
});

hub.on('OnIpChanged', (serial: string, newIp: string) => {
  const cell = cells.get(serial);
  if (cell) {
    // Will be updated via next OnDeviceStatus push
    console.log(`[${serial}] IP changed → ${newIp}`);
  }
});

// --- Alert display ---------------------------------------------------------
function showAlert(alert: { deviceSerial: string; type: string; detail: string }): void {
  const el = document.createElement('div');
  el.className = 'alert-item';
  el.innerHTML = `
    <div class="alert-serial">⚠ ${alert.deviceSerial.slice(-8)}</div>
    <div>${alert.type}: ${alert.detail}</div>
  `;
  alertPanel.appendChild(el);

  // Tự xóa sau 8s
  setTimeout(() => el.remove(), 8000);

  // Flash cell
  const cell = cells.get(alert.deviceSerial);
  if (cell) {
    cell.element.classList.add('captcha');
    setTimeout(() => cell.element.classList.remove('captcha'), 8000);
  }
}

// --- Polling snapshot (backup nếu SignalR miss) ----------------------------
async function pollSnapshots(): Promise<void> {
  try {
    const resp = await fetch('/api/devices', {
      headers: { Authorization: `Bearer ${ACCESS_TOKEN}` }
    });
    if (!resp.ok) return;
    const snapshots: DeviceSnapshot[] = await resp.json();

    for (const snap of snapshots) {
      let cell = cells.get(snap.serial);
      if (!cell) {
        cell = new DeviceCell(snap.serial, hub, ACCESS_TOKEN);
        cells.set(snap.serial, cell);
        grid.appendChild(cell.element);
        updateGridLayout(cells.size);
      }
      cell.updateSnapshot(snap);
    }
  } catch { /* silent */ }
}

// --- Connection lifecycle --------------------------------------------------
async function startHub(): Promise<void> {
  try {
    await hub.start();
    statusBar.textContent = `Connected ✓  |  ${cells.size} device(s)`;
    console.log('[Hub] Connected.');

    // Initial snapshot fetch
    await pollSnapshots();

    // Periodic refresh every 5s (redundancy)
    setInterval(pollSnapshots, 5000);
    setInterval(() => {
      statusBar.textContent = `Connected ✓  |  ${cells.size} device(s)`;
    }, 2000);

  } catch (err) {
    statusBar.textContent = 'Connection failed. Retrying...';
    console.error('[Hub] Start failed:', err);
    setTimeout(startHub, 3000);
  }
}

hub.onclose (() => { statusBar.textContent = 'Disconnected. Reconnecting...'; });
hub.onreconnecting(() => { statusBar.textContent = 'Reconnecting...'; });
hub.onreconnected(() => { statusBar.textContent = `Reconnected ✓ | ${cells.size} device(s)`; });

// --- Boot ------------------------------------------------------------------
startHub();

