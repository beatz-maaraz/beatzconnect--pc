// ═══════════════════════════════════════════════════════════════════════════
// BEATZ CONTROL - NATIVE CLIENT CONTROLLER (CLEAN WINUI 3 ARCHITECTURE)
// Zero-latency IPC bridge, live state binding, telemetry & activity stream
// ═══════════════════════════════════════════════════════════════════════════

// ─────────────────────────────────────────────────────────────
// 1. DOM REFERENCES
// ─────────────────────────────────────────────────────────────

// Titlebar & Window Controls
const titlebarDrag = document.getElementById('titlebarDrag');
const btnMinimize = document.getElementById('btnMinimize');
const btnMaximize = document.getElementById('btnMaximize');
const btnHideTray = document.getElementById('btnHideTray');
const btnClose = document.getElementById('btnClose');
const iconMax = document.querySelector('.icon-max');
const iconRes = document.querySelector('.icon-res');

// Live IPC Status Pill
const ipcStatusPill = document.getElementById('ipcStatusPill');
const statusDot = document.getElementById('statusDot');
const ipcStatusLabel = document.getElementById('ipcStatusLabel');

// Sidebar Elements
const deviceGlanceCard = document.getElementById('deviceGlanceCard');
const sidebarDeviceName = document.getElementById('sidebarDeviceName');
const sidebarBatteryBar = document.getElementById('sidebarBatteryBar');
const sidebarChargingLightning = document.getElementById('sidebarChargingLightning');
const sidebarBatteryLabel = document.getElementById('sidebarBatteryLabel');
const sidebarConnDot = document.getElementById('sidebarConnDot');
const sidebarConnText = document.getElementById('sidebarConnText');
const glanceClock = document.getElementById('glanceClock');

// Navigation & Pages
const navItems = document.querySelectorAll('.fluent-nav-item');
const pages = document.querySelectorAll('.fluent-page');

// Sidebar Media Player
const mediaTitle = document.getElementById('mediaTitle');
const mediaArtist = document.getElementById('mediaArtist');
const btnMediaPrev = document.getElementById('btnMediaPrev');
const btnMediaPlay = document.getElementById('btnMediaPlay');
const iconMediaPlay = document.getElementById('iconMediaPlay');
const iconMediaPause = document.getElementById('iconMediaPause');
const btnMediaNext = document.getElementById('btnMediaNext');

// Update Notification Banner
const updateBanner = document.getElementById('updateBanner');
const updateTitle = document.getElementById('updateTitle');
const updateDesc = document.getElementById('updateDesc');
const btnApplyUpdate = document.getElementById('btnApplyUpdate');
const btnDismissUpdate = document.getElementById('btnDismissUpdate');
const btnCheckUpdatesNow = document.getElementById('btnCheckUpdatesNow');
const updateStatusBadge = document.getElementById('updateStatusBadge');

// Status Page Elements
const mainHeaderDeviceName = document.getElementById('mainHeaderDeviceName');
const mainHeaderSub = document.getElementById('mainHeaderSub');
const relayStatusBadge = document.getElementById('relayStatusBadge');
const relayStatusText = document.getElementById('relayStatusText');
const heroConnStateTag = document.getElementById('heroConnStateTag');
const heroDeviceName = document.getElementById('heroDeviceName');
const heroDeviceDesc = document.getElementById('heroDeviceDesc');

// Circular Battery Ring
const ringProgress = document.getElementById('ringProgress');
const ringBolt = document.getElementById('ringBolt');
const ringBatteryNum = document.getElementById('ringBatteryNum');
const ringBatteryState = document.getElementById('ringBatteryState');

// Quick Toggles
const pillDnd = document.getElementById('pillDnd');
const valDnd = document.getElementById('valDnd');
const pillBluetooth = document.getElementById('pillBluetooth');
const valBt = document.getElementById('valBt');
const pillHotspot = document.getElementById('pillHotspot');
const valRelay = document.getElementById('valRelay');
const pillMute = document.getElementById('pillMute');
const valMute = document.getElementById('valMute');
const pillMuteIconOn = document.getElementById('pillMuteIconOn');
const pillMuteIconOff = document.getElementById('pillMuteIconOff');
const btnToggleBluetooth = document.getElementById('btnToggleBluetooth');
const btnToggleDnd = document.getElementById('btnToggleDnd');
const btnSidebarMute = document.getElementById('btnSidebarMute');
const sidebarMuteIconOn = document.getElementById('sidebarMuteIconOn');
const sidebarMuteIconOff = document.getElementById('sidebarMuteIconOff');
const phoneScreenWallpaper = document.getElementById('phoneScreenWallpaper');
const heroWallpaperBg = document.getElementById('heroWallpaperBg');
const wifiSignalBadge = document.getElementById('wifiSignalBadge');
const cellSignalBadge = document.getElementById('cellSignalBadge');

// Settings Elements
const chkAutostart = document.getElementById('chkAutostart');
const chkCloseTray = document.getElementById('chkCloseTray');
const chkDndMode = document.getElementById('chkDndMode');
const currentVerLabel = document.getElementById('currentVerLabel');
const settingBackendDetails = document.getElementById('settingBackendDetails');
const settingRelayBadge = document.getElementById('settingRelayBadge');
let activeIpcPort = 28888;
let isUpdateBannerActive = false;

// Messages Elements
const chatInput = document.getElementById('chatInput');
const btnSendMessage = document.getElementById('btnSendMessage');
const chatHistory = document.getElementById('chatHistory');
const convoRows = document.querySelectorAll('.convo-row');

// Activity Logs Console
const consoleBody = document.getElementById('consoleBody');
const btnClearLogs = document.getElementById('btnClearLogs');

// Active State Cache
let currentState = null;
let isUserDraggingSlider = false;

// ─────────────────────────────────────────────────────────────
// 2. ACTIVITY LOGGING MANAGER
// ─────────────────────────────────────────────────────────────
function appendLog(level, message) {
  if (!consoleBody) return;
  const now = new Date();
  const timeStr = now.toTimeString().split(' ')[0] + '.' + String(now.getMilliseconds()).padStart(3, '0');
  
  const line = document.createElement('div');
  line.className = `log-line ${level}`;
  
  const timeSpan = document.createElement('span');
  timeSpan.className = 'log-time';
  timeSpan.textContent = `[${timeStr}]`;
  
  const textSpan = document.createElement('span');
  textSpan.className = 'log-text';
  textSpan.textContent = `[${level.toUpperCase()}] ${message}`;
  
  line.appendChild(timeSpan);
  line.appendChild(textSpan);
  
  consoleBody.appendChild(line);
  consoleBody.scrollTop = consoleBody.scrollHeight;
}

btnClearLogs?.addEventListener('click', () => {
  if (consoleBody) {
    consoleBody.innerHTML = '';
    appendLog('info', 'Logs cleared by user.');
  }
});

// ─────────────────────────────────────────────────────────────
// 3. NAVIGATION TAB SWITCHING
// ─────────────────────────────────────────────────────────────
navItems.forEach(item => {
  item.addEventListener('click', () => {
    const targetTab = item.getAttribute('data-tab');
    navItems.forEach(n => n.classList.remove('active'));
    pages.forEach(p => p.classList.remove('active'));

    item.classList.add('active');
    const targetPane = document.getElementById(`pane-${targetTab}`);
    if (targetPane) {
      targetPane.classList.add('active');
      appendLog('info', `Switched view to '${targetTab}' tab`);
    }
  });
});

// Live Glance Clock
function updateClock() {
  const now = new Date();
  const hrs = String(now.getHours()).padStart(2, '0');
  const mins = String(now.getMinutes()).padStart(2, '0');
  if (glanceClock) glanceClock.textContent = `${hrs}:${mins}`;
}
setInterval(updateClock, 1000);
updateClock();

// ─────────────────────────────────────────────────────────────
// 4. FRAMELESS TITLEBAR CONTROLS & EVENTS
// ─────────────────────────────────────────────────────────────
btnMinimize?.addEventListener('click', () => {
  window.pcControlApi.minimize();
});

btnMaximize?.addEventListener('click', () => {
  window.pcControlApi.toggleMaximize();
});

titlebarDrag?.addEventListener('dblclick', () => {
  window.pcControlApi.toggleMaximize();
});

btnHideTray?.addEventListener('click', () => {
  window.pcControlApi.hideToTray();
  appendLog('info', 'Companion minimized to Windows system tray.');
});

btnClose?.addEventListener('click', () => {
  window.pcControlApi.close();
});

function updateMaximizedUI(isMaximized) {
  if (isMaximized) {
    document.body.classList.add('maximized');
    if (iconMax) iconMax.style.display = 'none';
    if (iconRes) iconRes.style.display = 'block';
    if (btnMaximize) btnMaximize.title = 'Restore Down';
  } else {
    document.body.classList.remove('maximized');
    if (iconMax) iconMax.style.display = 'block';
    if (iconRes) iconRes.style.display = 'none';
    if (btnMaximize) btnMaximize.title = 'Maximize';
  }
}

window.pcControlApi.onWindowStateChange?.((state) => {
  updateMaximizedUI(state.isMaximized);
});

// ─────────────────────────────────────────────────────────────
// 5. LIVE ZERO-LATENCY HANDSHAKE & IPC TELEMETRY
// ─────────────────────────────────────────────────────────────
window.pcControlApi.onConnectionStatus?.((info) => {
  if (info.status === 'connected') {
    appendLog('success', 'Connected to BeatzConnect backend service.');
    // Top status indicator reflects device connection
    if (currentState && currentState.isConnected) {
      if (statusDot) statusDot.className = 'status-dot';
      if (ipcStatusLabel) ipcStatusLabel.textContent = 'Connected';
    } else {
      if (statusDot) statusDot.className = 'status-dot disconnected';
      if (ipcStatusLabel) ipcStatusLabel.textContent = 'Not Connected';
    }
  } else if (info.status === 'connecting') {
    if (statusDot) statusDot.className = 'status-dot disconnected';
    if (ipcStatusLabel) ipcStatusLabel.textContent = 'Not Connected';
    appendLog('warning', info.message || 'Connecting to backend service...');
  } else {
    if (statusDot) statusDot.className = 'status-dot disconnected';
    if (ipcStatusLabel) ipcStatusLabel.textContent = 'Not Connected';
  }
});

window.pcControlApi.onHandshakeVerified?.((data) => {
  const lat = data.latencyMs ? `${data.latencyMs}ms` : '<1ms';
  if (data.port) activeIpcPort = data.port;
  if (currentState && currentState.isConnected) {
    if (statusDot) statusDot.className = 'status-dot';
    if (ipcStatusLabel) ipcStatusLabel.textContent = 'Connected';
  } else {
    if (statusDot) statusDot.className = 'status-dot disconnected';
    if (ipcStatusLabel) ipcStatusLabel.textContent = 'Not Connected';
  }
  appendLog('success', `Zero-latency IPC Handshake verified over ${data.protocol || 'WebSocket'} in ${lat}`);
});

// ─────────────────────────────────────────────────────────────
// 6. QUICK AUDIO, DND & MEDIA ACTIONS
// ─────────────────────────────────────────────────────────────
function handleToggleMute() {
  const nextMuted = !(currentState && currentState.isMuted);
  if (currentState) currentState.isMuted = nextMuted;
  applyMuteUI(nextMuted);
  appendLog('info', `Toggled master audio mute (${nextMuted ? 'Muted' : 'Unmuted'})`);
  window.pcControlApi.sendCommand({ type: 'toggle_mute' });
}

function handleToggleDnd() {
  const nextDnd = !(currentState && currentState.doNotDisturb);
  if (currentState) currentState.doNotDisturb = nextDnd;
  applyDndUI(nextDnd);
  appendLog('info', `Do Not Disturb ${nextDnd ? 'enabled' : 'disabled'}`);
  window.pcControlApi.sendCommand({ type: 'toggle_dnd', doNotDisturb: nextDnd });
}

function handleToggleBluetooth() {
  const nextBt = !(currentState && currentState.bluetoothEnabled);
  if (currentState) currentState.bluetoothEnabled = nextBt;
  applyBluetoothUI(nextBt);
  appendLog('info', `Bluetooth ${nextBt ? 'enabled' : 'disabled'}`);
  window.pcControlApi.sendCommand({ type: 'toggle_bluetooth' });
}

function applyMuteUI(isMuted) {
  btnSidebarMute?.classList.toggle('active', isMuted);
  btnSidebarMute?.classList.toggle('muted', isMuted);
  pillMute?.classList.toggle('active', isMuted);
  if (sidebarMuteIconOff) sidebarMuteIconOff.style.display = isMuted ? 'block' : 'none';
  if (sidebarMuteIconOn) sidebarMuteIconOn.style.display = isMuted ? 'none' : 'block';
  if (pillMuteIconOff) pillMuteIconOff.style.display = isMuted ? 'block' : 'none';
  if (pillMuteIconOn) pillMuteIconOn.style.display = isMuted ? 'none' : 'block';
  if (valMute) valMute.textContent = isMuted ? 'Muted' : 'Unmuted';
}

function applyDndUI(isDnd) {
  if (valDnd) valDnd.textContent = isDnd ? 'On' : 'Off';
  btnToggleDnd?.classList.toggle('active', isDnd);
  pillDnd?.classList.toggle('active', isDnd);
  if (chkDndMode) chkDndMode.checked = isDnd;
}

function applyBluetoothUI(isBt) {
  if (valBt) valBt.textContent = isBt ? 'Connected' : 'Off';
  btnToggleBluetooth?.classList.toggle('active', isBt);
  pillBluetooth?.classList.toggle('active', isBt);
}

btnSidebarMute?.addEventListener('click', handleToggleMute);
pillMute?.addEventListener('click', handleToggleMute);

// Media Controls
btnMediaPlay?.addEventListener('click', () => {
  appendLog('info', 'Media toggle play/pause');
  window.pcControlApi.sendCommand({ type: 'media_play_pause' });
});
btnMediaPrev?.addEventListener('click', () => {
  appendLog('info', 'Media previous track');
  window.pcControlApi.sendCommand({ type: 'media_prev' });
});
btnMediaNext?.addEventListener('click', () => {
  appendLog('info', 'Media next track');
  window.pcControlApi.sendCommand({ type: 'media_next' });
});

// Quick Toggles
btnToggleDnd?.addEventListener('click', handleToggleDnd);
pillDnd?.addEventListener('click', handleToggleDnd);
btnToggleBluetooth?.addEventListener('click', handleToggleBluetooth);
pillBluetooth?.addEventListener('click', handleToggleBluetooth);

// Settings Toggles
chkAutostart?.addEventListener('change', async (e) => {
  const enabled = !!e.target.checked;
  await window.pcControlApi.updateSettings?.({ autoStart: enabled });
  appendLog('info', `Windows startup launch ${enabled ? 'enabled' : 'disabled'}.`);
});

chkCloseTray?.addEventListener('change', async (e) => {
  const enabled = !!e.target.checked;
  await window.pcControlApi.updateSettings?.({ closeToTray: enabled });
  appendLog('info', `Close to system tray ${enabled ? 'enabled' : 'disabled'}.`);
});

chkDndMode?.addEventListener('change', () => {
  handleToggleDnd();
});

// ─────────────────────────────────────────────────────────────
// 7. APP LAUNCHER & SCREEN MIRROR ACTIONS
// ─────────────────────────────────────────────────────────────
document.querySelectorAll('.app-launcher-card').forEach(card => {
  card.addEventListener('click', () => {
    const appName = card.getAttribute('data-app');
    appendLog('info', `Requested mobile app launch: ${appName}`);
    window.pcControlApi.sendCommand({ type: 'launch_app', app: appName });
  });
});

document.getElementById('btnOpenScreenMirror')?.addEventListener('click', () => {
  appendLog('info', 'Initiating phone screen mirroring session...');
  window.pcControlApi.sendCommand({ type: 'open_mirror' });
});

// Photos filter pills
document.querySelectorAll('.filter-btn').forEach(btn => {
  btn.addEventListener('click', () => {
    document.querySelectorAll('.filter-btn').forEach(b => b.classList.remove('active'));
    btn.classList.add('active');
    appendLog('info', `Filtered photos view by: ${btn.textContent.trim()}`);
  });
});

// Convo list selection
convoRows.forEach(row => {
  row.addEventListener('click', () => {
    convoRows.forEach(r => r.classList.remove('active'));
    row.classList.add('active');
  });
});

// ─────────────────────────────────────────────────────────────
// 8. CHAT MESSAGING
// ─────────────────────────────────────────────────────────────
function sendMessage() {
  if (!chatInput) return;
  const text = chatInput.value.trim();
  if (!text) return;

  const bubble = document.createElement('div');
  bubble.className = 'chat-bubble sent';
  bubble.innerHTML = `<p>${escapeHtml(text)}</p><span class="time-label">${new Date().toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })}</span>`;
  chatHistory.appendChild(bubble);
  chatHistory.scrollTop = chatHistory.scrollHeight;

  appendLog('info', `Message sent: "${text}"`);
  window.pcControlApi.sendCommand({ type: 'send_sms', message: text });
  chatInput.value = '';
}

btnSendMessage?.addEventListener('click', sendMessage);
chatInput?.addEventListener('keydown', (e) => {
  if (e.key === 'Enter') sendMessage();
});

function escapeHtml(str) {
  return str.replace(/[&<>'"]/g, tag => ({
    '&': '&amp;',
    '<': '&lt;',
    '>': '&gt;',
    "'": '&#39;',
    '"': '&quot;'
  }[tag] || tag));
}

// ─────────────────────────────────────────────────────────────
// 9. STATE RENDERING & TELEMETRY BINDING
// ─────────────────────────────────────────────────────────────
function renderState(state) {
  if (!state) return;
  currentState = state;

  // Top Status Badge: Reflect phone connection or active relay/service
  if (state.isConnected) {
    if (statusDot) statusDot.className = 'status-dot';
    if (ipcStatusLabel) ipcStatusLabel.textContent = 'Connected';
  } else if (state.serviceRunning && state.relayConnected) {
    if (statusDot) statusDot.className = 'status-dot';
    if (ipcStatusLabel) ipcStatusLabel.textContent = 'Relay Active';
  } else if (state.serviceRunning) {
    if (statusDot) statusDot.className = 'status-dot disconnected';
    if (ipcStatusLabel) ipcStatusLabel.textContent = 'Awaiting Phone';
  } else {
    if (statusDot) statusDot.className = 'status-dot disconnected';
    if (ipcStatusLabel) ipcStatusLabel.textContent = 'Not Connected';
  }

  // Connection State & Device Hardware
  const isConn = state.isConnected;
  const dName = isConn ? (state.deviceName || 'Mobile Device') : 'No Device Connected';

  if (sidebarDeviceName) sidebarDeviceName.textContent = dName;
  if (mainHeaderDeviceName) mainHeaderDeviceName.textContent = dName;
  if (heroDeviceName) heroDeviceName.textContent = isConn ? dName : 'Waiting for Device';

  if (isConn) {
    deviceGlanceCard?.classList.add('connected');
    if (sidebarConnDot) sidebarConnDot.className = 'status-indicator-dot active';
    if (sidebarConnText) sidebarConnText.textContent = `Connected (${state.clientEndpoint || 'Wi-Fi'})`;
    
    if (heroConnStateTag) {
      heroConnStateTag.textContent = 'CONNECTED & ACTIVE';
      heroConnStateTag.style.background = 'rgba(16, 185, 129, 0.15)';
      heroConnStateTag.style.color = '#34d399';
    }
    if (heroDeviceDesc) {
      heroDeviceDesc.textContent = `Your mobile device is actively connected via ${state.clientEndpoint || 'Wi-Fi'}. High-throughput remote control, audio sync, and instant notifications are active with zero latency.`;
    }
  } else {
    deviceGlanceCard?.classList.remove('connected');
    if (sidebarConnDot) sidebarConnDot.className = 'status-indicator-dot';
    if (sidebarConnText) sidebarConnText.textContent = 'Not Connected';
    
    if (heroConnStateTag) {
      heroConnStateTag.textContent = 'NOT CONNECTED';
      heroConnStateTag.style.background = 'rgba(239, 68, 68, 0.15)';
      heroConnStateTag.style.color = '#f87171';
    }
    if (heroDeviceDesc) {
      heroDeviceDesc.textContent = 'Awaiting companion connection. Pair your mobile phone over Wi-Fi or hotspot to enable remote control, audio sync, and instant automation.';
    }
  }

  // Phone Wallpaper
  const rawWp = isConn ? String(state.phoneWallpaper || '').trim() : '';
  if (rawWp) {
    let wpUrl = '';
    if (rawWp.startsWith('data:') || rawWp.startsWith('http://') || rawWp.startsWith('https://')) {
      wpUrl = rawWp;
    } else {
      wpUrl = `data:image/jpeg;base64,${rawWp.replace(/\s+/g, '')}`;
    }
    if (phoneScreenWallpaper) phoneScreenWallpaper.style.backgroundImage = `url("${wpUrl}")`;
    if (heroWallpaperBg) {
      heroWallpaperBg.style.backgroundImage = `url("${wpUrl}")`;
      heroWallpaperBg.classList.add('has-wallpaper');
    }
  } else {
    if (phoneScreenWallpaper) phoneScreenWallpaper.style.backgroundImage = '';
    if (heroWallpaperBg) {
      heroWallpaperBg.style.backgroundImage = '';
      heroWallpaperBg.classList.remove('has-wallpaper');
    }
  }

  // Battery Level & Charging Indicator
  const battery = isConn ? Math.max(0, Math.min(100, state.batteryPercentage ?? 0)) : 0;
  if (sidebarBatteryLabel) sidebarBatteryLabel.textContent = isConn ? `${battery}%` : '--%';
  if (sidebarBatteryBar) {
    sidebarBatteryBar.style.width = `${battery}%`;
    sidebarBatteryBar.classList.remove('med', 'low');
    if (isConn) {
      if (battery <= 20) sidebarBatteryBar.classList.add('low');
      else if (battery <= 50) sidebarBatteryBar.classList.add('med');
    }
  }

  if (isConn && state.isCharging) {
    if (sidebarChargingLightning) sidebarChargingLightning.style.display = 'block';
    if (ringBolt) ringBolt.style.display = 'block';
    if (ringBatteryState) ringBatteryState.textContent = 'Fast Charging';
  } else {
    if (sidebarChargingLightning) sidebarChargingLightning.style.display = 'none';
    if (ringBolt) ringBolt.style.display = 'none';
    if (ringBatteryState) ringBatteryState.textContent = isConn ? 'On Battery' : 'Disconnected';
  }

  // Circular Ring Telemetry
  if (ringBatteryNum) ringBatteryNum.textContent = isConn ? `${battery}%` : '--%';
  if (ringProgress) {
    const circumference = 2 * Math.PI * 42; // ~263.89
    const offset = isConn ? circumference - (battery / 100) * circumference : circumference;
    ringProgress.style.strokeDashoffset = offset;

    if (!isConn) ringProgress.style.stroke = '#3f4756';
    else if (battery <= 20) ringProgress.style.stroke = '#EF4444';
    else if (battery <= 50) ringProgress.style.stroke = '#F59E0B';
    else ringProgress.style.stroke = '#10B981';
  }

  // Wi-Fi & Cellular Tower Signals
  const wifiLvl = isConn ? Math.max(0, Math.min(4, state.wifiSignal ?? 4)) : 0;
  const cellLvl = isConn ? Math.max(0, Math.min(4, state.cellularSignal ?? 4)) : 0;
  wifiSignalBadge?.classList.toggle('signal-active', isConn && wifiLvl > 0);
  cellSignalBadge?.classList.toggle('signal-active', isConn && cellLvl > 0);
  wifiSignalBadge?.querySelectorAll('.wifi-arc').forEach(el => {
    const lvl = parseInt(el.getAttribute('data-level') || '0', 10);
    el.classList.toggle('dim', lvl > wifiLvl);
  });
  cellSignalBadge?.querySelectorAll('.cell-bar').forEach(el => {
    const lvl = parseInt(el.getAttribute('data-level') || '0', 10);
    el.classList.toggle('dim', lvl > cellLvl);
  });
  if (cellSignalBadge) {
    cellSignalBadge.title = isConn ? `Cellular Signal: ${cellLvl}/4` : 'Cellular Signal: Disconnected';
  }
  if (wifiSignalBadge) {
    wifiSignalBadge.title = isConn ? `Wi-Fi Signal: ${wifiLvl}/4` : 'Wi-Fi Signal: Disconnected';
  }

  // Service & Local AP State
  if (state.serviceRunning) {
    if (relayStatusText) relayStatusText.textContent = state.relayConnected ? 'Cloud Relay & AP Active' : 'Local AP Active';
    if (valRelay) valRelay.textContent = 'Port 8080';
  } else {
    if (relayStatusText) relayStatusText.textContent = 'Service Offline';
    if (valRelay) valRelay.textContent = 'Offline';
  }

  // Toggles (DND, Bluetooth & Mute)
  applyDndUI(!!state.doNotDisturb);
  applyBluetoothUI(!!state.bluetoothEnabled);
  applyMuteUI(!!state.isMuted);

  // Media Player
  if (state.currentTrack && mediaTitle) mediaTitle.textContent = state.currentTrack;
  if (state.currentArtist && mediaArtist) mediaArtist.textContent = state.currentArtist;

  if (state.isPlaying) {
    if (iconMediaPause) iconMediaPause.style.display = 'block';
    if (iconMediaPlay) iconMediaPlay.style.display = 'none';
  } else {
    if (iconMediaPause) iconMediaPause.style.display = 'none';
    if (iconMediaPlay) iconMediaPlay.style.display = 'block';
  }

  // Settings Details & Version Label
  const appVer = state.version || '3.3.2';
  if (currentVerLabel) {
    currentVerLabel.textContent = `Current Version: v${appVer} • Automated remote patch verification`;
  }
  if (updateStatusBadge && !isUpdateBannerActive && updateStatusBadge.textContent !== 'Checking...') {
    updateStatusBadge.textContent = `v${appVer} (Latest)`;
  }
  if (settingBackendDetails) {
    const pwrTxt = state.pcPowerStatus ? ` • PC Power: ${state.pcPowerStatus} (${state.pcBatteryPercentage ?? 100}%)` : '';
    const relayTxt = state.relayConnected ? ` • Relay: ${state.relayRoomId || 'Connected'}` : ' • Relay: Offline';
    settingBackendDetails.textContent = `Self-contained .NET 8 Service • IPC: ${activeIpcPort} • AP: 8080${relayTxt}${pwrTxt}`;
  }
  if (settingRelayBadge) {
    if (state.serviceRunning && state.relayConnected) {
      settingRelayBadge.textContent = 'Service + Relay Active';
    } else if (state.serviceRunning) {
      settingRelayBadge.textContent = 'Local Service Active';
    } else {
      settingRelayBadge.textContent = 'Service Offline';
    }
  }
}

// ─────────────────────────────────────────────────────────────
// 10. AUTOMATED UPDATE & VERSION PIPELINE
// ─────────────────────────────────────────────────────────────
btnDismissUpdate?.addEventListener('click', () => {
  if (updateBanner) updateBanner.style.display = 'none';
});

btnCheckUpdatesNow?.addEventListener('click', async () => {
  if (updateStatusBadge) updateStatusBadge.textContent = 'Checking...';
  appendLog('info', 'Pinging remote manifest for update parity...');
  const res = await window.pcControlApi.checkForUpdates();
  const curVer = (res && res.currentVersion) || (currentState && currentState.version) || '3.3.2';
  if (res && res.updateAvailable) {
    appendLog('warning', `New release found: v${res.latestVersion}`);
    if (updateStatusBadge) updateStatusBadge.textContent = `v${res.latestVersion} Available`;
    showUpdateBanner(`New Release v${res.latestVersion}`, res.releaseNotes, false);
  } else if (res && (res.offline || res.timeout || res.error)) {
    const reason = res.offline ? 'Offline' : (res.timeout ? 'Timeout' : 'Check Failed');
    appendLog('warning', `Update check failed (${reason}): ${res.error || res.message || 'Unreachable'}`);
    if (updateStatusBadge) updateStatusBadge.textContent = `${reason} (v${curVer})`;
  } else {
    appendLog('success', `Client is operating on the latest release build (v${curVer}).`);
    if (updateStatusBadge) updateStatusBadge.textContent = `Up to date (v${curVer})`;
    setTimeout(() => {
      if (updateStatusBadge) updateStatusBadge.textContent = `v${curVer} (Latest)`;
    }, 3000);
  }
});

btnApplyUpdate?.addEventListener('click', () => {
  appendLog('warning', 'Applying background update patch & restarting application...');
  window.pcControlApi.applyUpdate();
});

function showUpdateBanner(title, desc, isReady = false) {
  if (!updateBanner) return;
  updateTitle.textContent = title;
  updateDesc.textContent = desc;
  updateBanner.style.display = 'flex';
  if (isReady && btnApplyUpdate) {
    btnApplyUpdate.style.display = 'inline-block';
    btnApplyUpdate.textContent = 'Restart & Install Patch';
  } else if (btnApplyUpdate) {
    btnApplyUpdate.style.display = 'inline-block';
    btnApplyUpdate.textContent = 'Downloading in background...';
  }
}

window.pcControlApi.onUpdateAvailable?.((info) => {
  isUpdateBannerActive = true;
  if (updateStatusBadge) updateStatusBadge.textContent = `v${info.latestVersion} Available`;
  showUpdateBanner(`Update Available: v${info.latestVersion}`, info.releaseNotes || 'Silent background patch downloading...', false);
});

window.pcControlApi.onUpdateReady?.((info) => {
  isUpdateBannerActive = true;
  if (updateStatusBadge) updateStatusBadge.textContent = 'Update Ready to Install';
  showUpdateBanner(`Update Ready: v${info.latestVersion}`, 'Installer payload downloaded. Click to restart and apply patch.', true);
});

// ─────────────────────────────────────────────────────────────
// 11. BOOTSTRAP LIFECYCLE
// ─────────────────────────────────────────────────────────────
window.addEventListener('DOMContentLoaded', async () => {
  appendLog('info', 'Windows 11 Fluent UI initialized successfully.');

  // Check window maximize state
  try {
    const isMax = await window.pcControlApi.isMaximized?.();
    updateMaximizedUI(isMax);
  } catch {}

  // Load persisted settings & version
  try {
    const savedSettings = await window.pcControlApi.getSettings?.();
    if (savedSettings) {
      if (chkAutostart && typeof savedSettings.autoStart === 'boolean') {
        chkAutostart.checked = savedSettings.autoStart;
      }
      if (chkCloseTray && typeof savedSettings.closeToTray === 'boolean') {
        chkCloseTray.checked = savedSettings.closeToTray;
      }
      if (savedSettings.ipcPort) {
        activeIpcPort = savedSettings.ipcPort;
      }
      if (savedSettings.version) {
        if (currentVerLabel) {
          currentVerLabel.textContent = `Current Version: v${savedSettings.version} • Automated remote patch verification`;
        }
        if (updateStatusBadge && !isUpdateBannerActive) {
          updateStatusBadge.textContent = `v${savedSettings.version} (Latest)`;
        }
      }
    }
  } catch {}

  // Immediate query of backend state upon launch (Phase 3 & 6)
  try {
    const initialState = await window.pcControlApi.getState();
    appendLog('info', 'Initial state query resolved.');
    renderState(initialState);
  } catch (e) {
    appendLog('error', `State initialization error: ${e.message}`);
  }

  // Subscribe to live state updates
  window.pcControlApi.onStateUpdate((updatedState) => {
    renderState(updatedState);
  });
});
