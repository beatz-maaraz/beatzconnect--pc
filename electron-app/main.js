const { app, BrowserWindow, Tray, Menu, ipcMain, nativeImage } = require('electron');
const path = require('path');
const fs = require('fs');
const https = require('https');
const http = require('http');
const net = require('net');
const WebSocket = require('ws');
const { spawn } = require('child_process');

// ─────────────────────────────────────────────────────────────
// 1. DIAGNOSTICS & APPDATA FILE LOGGING
// ─────────────────────────────────────────────────────────────
const APPDATA_DIR = path.join(app.getPath('appData'), 'BeatzConnect');
const LOG_FILE = path.join(APPDATA_DIR, 'electron.log');

function ensureLogDir() {
  try {
    if (!fs.existsSync(APPDATA_DIR)) {
      fs.mkdirSync(APPDATA_DIR, { recursive: true });
    }
  } catch (err) {
    console.error('[Logger] Failed to create log directory:', err);
  }
}

function writeLog(level, message, meta) {
  const timestamp = new Date().toISOString();
  let metaStr = '';
  if (meta !== undefined && meta !== null) {
    if (meta instanceof Error) {
      metaStr = ` | Error: ${meta.message}\n${meta.stack || ''}`;
    } else if (typeof meta === 'object') {
      try {
        metaStr = ` | ${JSON.stringify(meta)}`;
      } catch {
        metaStr = ` | [Object]`;
      }
    } else {
      metaStr = ` | ${meta}`;
    }
  }

  const logLine = `[${timestamp}] [${level.toUpperCase()}] ${message}${metaStr}\n`;

  // Write to standard console
  if (level === 'error') {
    console.error(logLine.trim());
  } else if (level === 'warn') {
    console.warn(logLine.trim());
  } else {
    console.log(logLine.trim());
  }

  // Append to %APPDATA%/BeatzConnect/electron.log
  try {
    ensureLogDir();
    fs.appendFileSync(LOG_FILE, logLine, 'utf8');
  } catch (err) {
    console.error('[Logger] Failed to write to log file:', err);
  }
}

const logger = {
  info: (msg, meta) => writeLog('info', msg, meta),
  warn: (msg, meta) => writeLog('warn', msg, meta),
  error: (msg, meta) => writeLog('error', msg, meta),
  debug: (msg, meta) => writeLog('debug', msg, meta)
};

// ─────────────────────────────────────────────────────────────
// 2. SINGLE INSTANCE LOCK
// ─────────────────────────────────────────────────────────────
const gotTheLock = app.requestSingleInstanceLock();
if (!gotTheLock) {
  logger.warn('Another instance of BeatzConnect is already running. Exiting secondary instance.');
  app.quit();
  process.exit(0);
} else {
  app.on('second-instance', (event, commandLine, workingDirectory) => {
    logger.info('Second instance launch requested. Restoring and focusing primary window.');
    if (mainWindow) {
      if (mainWindow.isMinimized()) mainWindow.restore();
      if (!mainWindow.isVisible()) mainWindow.show();
      mainWindow.focus();
    }
  });
}

// ─────────────────────────────────────────────────────────────
// 3. APPLICATION STATE & PORTS
// ─────────────────────────────────────────────────────────────
const CANDIDATE_PORTS = [
  process.env.BEATZ_PORT ? parseInt(process.env.BEATZ_PORT, 10) : null,
  28888,
  8080
].filter(Boolean);

let activeBackendPort = CANDIDATE_PORTS[0];
let mainWindow = null;
let tray = null;
let wsClient = null;
let backendProcess = null;
let spawnedByElectron = false;
let isQuitting = false;
let reconnectTimer = null;
let currentBackoffMs = 1000;
const MIN_BACKOFF_MS = 1000;
const MAX_BACKOFF_MS = 10000;

let latestState = {
  serviceRunning: false,
  isConnected: false,
  deviceName: 'No Mobile Device',
  model: 'Awaiting Pairing',
  batteryPercentage: 0,
  isCharging: false,
  clientEndpoint: '',
  connectedClientsCount: 0,
  masterVolume: 50,
  isMuted: false,
  machineName: 'This PC',
  userName: '',
  activeWindowsCount: 0,
  relayConnected: false,
  relayRoomId: '',
  relayUrl: 'https://backend-n4yg.onrender.com',
  wifiSignal: 4,
  cellularSignal: 4,
  bluetoothEnabled: true,
  doNotDisturb: false,
  currentTrack: 'No Media Playing',
  currentArtist: 'Beatz Companion',
  isPlaying: false,
  version: '3.3.0',
  handshakeVerified: false,
  handshakeLatencyMs: 0,
  timestamp: new Date().toISOString()
};

// Version Control & Update State
const CURRENT_VERSION = '3.3.0';
const UPDATE_MANIFEST_URL = 'https://backend-n4yg.onrender.com/api/release-manifest.json';
let downloadedUpdatePath = null;
let pendingUpdateInfo = null;

// ─────────────────────────────────────────────────────────────
// 4. BACKEND PATH RESOLUTION
// ─────────────────────────────────────────────────────────────
function resolveBackendPath() {
  const exeName = 'BeatzConnect.exe';
  let resolvedPath = null;

  if (app.isPackaged) {
    // Production: inside resources/backend/
    const prodPath = path.join(process.resourcesPath, 'backend', exeName);
    if (fs.existsSync(prodPath)) {
      resolvedPath = prodPath;
    }
  } else {
    // Development fallback candidates
    const devCandidates = [
      path.join(__dirname, 'backend', exeName),
      path.join(__dirname, '..', 'backend', exeName),
      path.join(__dirname, '..', 'bin', exeName),
      path.join(process.cwd(), 'backend', exeName),
      path.join(__dirname, '..', 'bin', 'RemoteControlServer.exe')
    ];

    for (const cand of devCandidates) {
      if (fs.existsSync(cand)) {
        resolvedPath = cand;
        break;
      }
    }
  }

  logger.info(`Backend path resolution result (isPackaged=${app.isPackaged}): ${resolvedPath || 'NOT FOUND on disk'}`);
  return resolvedPath;
}

// ─────────────────────────────────────────────────────────────
// 5. PORT CHECK & SERVICE SPAWN ORCHESTRATION
// ─────────────────────────────────────────────────────────────
function checkPortOpen(port, host = '127.0.0.1', timeoutMs = 800) {
  return new Promise((resolve) => {
    const socket = new net.Socket();
    let isConnected = false;
    socket.setTimeout(timeoutMs);

    socket.once('connect', () => {
      isConnected = true;
      socket.destroy();
      logger.info(`Port check: ${host}:${port} is OPEN (Service active)`);
      resolve(true);
    });

    socket.once('timeout', () => {
      socket.destroy();
      logger.debug(`Port check: ${host}:${port} TIMEOUT`);
      resolve(false);
    });

    socket.once('error', (err) => {
      socket.destroy();
      logger.debug(`Port check: ${host}:${port} CLOSED/UNAVAILABLE: ${err.message}`);
      resolve(false);
    });

    socket.connect(port, host);
  });
}

async function findOpenBackendPort() {
  for (const port of CANDIDATE_PORTS) {
    const isOpen = await checkPortOpen(port, '127.0.0.1');
    if (isOpen) {
      return port;
    }
  }
  return null;
}

async function ensureBackendServiceRunning() {
  logger.info(`[Startup] Probing backend service on ports [${CANDIDATE_PORTS.join(', ')}]...`);

  const openPort = await findOpenBackendPort();
  if (openPort) {
    logger.info(`[Startup] Backend is already running on port ${openPort}. Skipping spawn.`);
    activeBackendPort = openPort;
    spawnedByElectron = false;
    connectWebSocketWithBackoff();
    return;
  }

  // Backend is not currently running: Attempt spawn
  const exePath = resolveBackendPath();
  if (!exePath) {
    logger.warn('[Startup] Backend executable could not be found. Waiting for external/boot service launch.');
    broadcastConnectionStatus('connecting', 'Waiting for background service...');
    connectWebSocketWithBackoff();
    return;
  }

  logger.info(`[Startup] All backend ports closed. Spawning executable: ${exePath}`);
  try {
    const backendCwd = path.dirname(exePath);
    backendProcess = spawn(exePath, [], {
      cwd: backendCwd,
      detached: true,
      stdio: 'ignore',
      windowsHide: true
    });

    spawnedByElectron = true;
    logger.info(`[Startup] Backend spawned successfully. Process PID: ${backendProcess.pid}`);

    backendProcess.on('error', (err) => {
      logger.error('[Backend] Process spawn failure:', err);
    });

    backendProcess.on('exit', (code, signal) => {
      logger.warn(`[Backend] Spawned backend process exited. Code: ${code}, Signal: ${signal}`);
      backendProcess = null;
    });

    backendProcess.unref();
  } catch (err) {
    logger.error('[Startup] Failed to spawn backend process:', err);
  }

  // Poll briefly for the spawned backend socket to become ready
  for (let attempt = 0; attempt < 10; attempt++) {
    await new Promise((resolve) => setTimeout(resolve, 300));
    const port = await findOpenBackendPort();
    if (port) {
      activeBackendPort = port;
      logger.info(`[Startup] Spawned backend is now listening on port ${port}.`);
      break;
    }
  }

  // Initiate connection with retry backoff
  connectWebSocketWithBackoff();
}

// ─────────────────────────────────────────────────────────────
// 6. WEBSOCKET CLIENT WITH EXPONENTIAL BACKOFF
// ─────────────────────────────────────────────────────────────
function broadcastConnectionStatus(status, message) {
  latestState.serviceRunning = (status === 'connected');
  if (status !== 'connected') {
    latestState.handshakeVerified = false;
  }
  updateTrayMenu();

  if (mainWindow && !mainWindow.isDestroyed()) {
    mainWindow.webContents.send('connection-status', { status, message });
    mainWindow.webContents.send('service-state', latestState);
  }
}

function scheduleReconnect() {
  if (isQuitting) return;
  if (reconnectTimer) return;

  const delay = currentBackoffMs;
  logger.info(`[WebSocket] Scheduling reconnection in ${delay}ms (Backoff interval: ${delay}ms)...`);
  broadcastConnectionStatus('connecting', `Connecting to service... (retrying in ${Math.round(delay / 1000)}s)`);

  reconnectTimer = setTimeout(async () => {
    reconnectTimer = null;
    // Probe candidate ports to verify if backend opened or switched ports
    const port = await findOpenBackendPort();
    if (port) {
      activeBackendPort = port;
    }
    connectWebSocketWithBackoff();
  }, delay);

  // Exponential backoff progression: 1s -> 2s -> 4s -> 8s -> max 10s
  currentBackoffMs = Math.min(MAX_BACKOFF_MS, currentBackoffMs * 2);
}

function connectWebSocketWithBackoff() {
  if (isQuitting) return;

  if (wsClient && (wsClient.readyState === WebSocket.CONNECTING || wsClient.readyState === WebSocket.OPEN)) {
    return;
  }

  const url = `ws://127.0.0.1:${activeBackendPort}/`;
  logger.info(`[WebSocket] Attempting connection to ${url}...`);
  const connectStart = performance.now();

  try {
    wsClient = new WebSocket(url, {
      handshakeTimeout: 3000
    });

    wsClient.on('open', () => {
      const elapsed = performance.now() - connectStart;
      const latencyMs = Math.max(0.1, Math.round(elapsed * 10) / 10);
      logger.info(`[WebSocket] Connected to ${url} successfully in ${latencyMs}ms. Resetting backoff.`);

      // Reset exponential backoff on success
      currentBackoffMs = MIN_BACKOFF_MS;
      if (reconnectTimer) {
        clearTimeout(reconnectTimer);
        reconnectTimer = null;
      }

      latestState.serviceRunning = true;
      latestState.handshakeVerified = true;
      latestState.handshakeLatencyMs = latencyMs;

      broadcastConnectionStatus('connected', 'Connected');
      updateTrayMenu();

      const verificationPayload = {
        verified: true,
        protocol: 'WebSocket Loopback (RFC 6455)',
        port: activeBackendPort,
        latencyMs: latencyMs,
        timestamp: new Date().toISOString()
      };

      if (mainWindow && !mainWindow.isDestroyed()) {
        mainWindow.webContents.send('handshake-verified', verificationPayload);
        mainWindow.webContents.send('service-state', latestState);
      }
    });

    wsClient.on('message', (data) => {
      try {
        const text = data.toString('utf8');
        const parsed = JSON.parse(text);

        if (parsed.pcState) {
          latestState.serviceRunning = true;
          latestState.handshakeVerified = true;
          updateTrayMenu();
          if (mainWindow && !mainWindow.isDestroyed()) {
            mainWindow.webContents.send('service-state', latestState);
          }
        } else if (parsed.type === 'state_update' && parsed.data) {
          latestState = {
            ...latestState,
            ...parsed.data,
            serviceRunning: true,
            handshakeVerified: true
          };
          updateTrayMenu();
          if (mainWindow && !mainWindow.isDestroyed()) {
            mainWindow.webContents.send('service-state', latestState);
          }
        } else if (parsed.type === 'apps_list' && parsed.apps) {
          if (mainWindow && !mainWindow.isDestroyed()) {
            mainWindow.webContents.send('apps-list', parsed.apps);
          }
        }
      } catch (err) {
        logger.error('[WebSocket] Error parsing IPC payload:', err);
      }
    });

    wsClient.on('error', (err) => {
      logger.error(`[WebSocket] Connection error on ${url}:`, err.message);
      broadcastConnectionStatus('connecting', 'Connecting to service...');
      scheduleReconnect();
    });

    wsClient.on('close', (code, reason) => {
      const reasonStr = reason ? reason.toString() : 'No reason';
      logger.warn(`[WebSocket] Connection closed (code: ${code}, reason: ${reasonStr})`);
      broadcastConnectionStatus('disconnected', 'Connecting to service...');
      scheduleReconnect();
    });
  } catch (err) {
    logger.error('[WebSocket] Exception during connection setup:', err);
    scheduleReconnect();
  }
}

function formatBackendCommand(cmd) {
  if (!cmd || typeof cmd !== 'object') return cmd;
  switch (cmd.type) {
    case 'lock_pc':
      return { type: 'SYSTEM_POWER', action: 'LOCK' };
    case 'sleep':
      return { type: 'SYSTEM_POWER', action: 'SLEEP' };
    case 'restart':
      return { type: 'SYSTEM_POWER', action: 'RESTART' };
    case 'shutdown':
      return { type: 'SYSTEM_POWER', action: 'SHUTDOWN' };
    case 'toggle_mute':
      return { type: 'MEDIA_CONTROL', action: 'MUTE' };
    case 'set_volume':
      return { type: 'VOLUME_SET', level: cmd.volume };
    case 'media_play_pause':
      return { type: 'MEDIA_CONTROL', action: 'PLAY' };
    case 'media_next':
      return { type: 'MEDIA_CONTROL', action: 'NEXT' };
    case 'media_prev':
      return { type: 'MEDIA_CONTROL', action: 'PREV' };
    default:
      return cmd;
  }
}

function sendIpcCommand(commandObj) {
  if (wsClient && wsClient.readyState === WebSocket.OPEN) {
    try {
      const payload = formatBackendCommand(commandObj);
      wsClient.send(JSON.stringify(payload));
      return true;
    } catch (e) {
      logger.error('[Main] Failed to send IPC command:', e);
    }
  }
  return false;
}

// ─────────────────────────────────────────────────────────────
// 7. AUTO-START REGISTRATION FOR ELECTRON (TRAY MINIMIZED)
// ─────────────────────────────────────────────────────────────
function configureElectronLoginItem() {
  if (app.isPackaged) {
    try {
      app.setLoginItemSettings({
        openAtLogin: true,
        args: ['--hidden']
      });
      logger.info('Registered Electron login item: openAtLogin=true, args=[--hidden]');
    } catch (err) {
      logger.error('Failed to configure login item settings:', err);
    }
  }
}

// ─────────────────────────────────────────────────────────────
// 8. UPDATE PIPELINE
// ─────────────────────────────────────────────────────────────
function compareVersions(v1, v2) {
  const p1 = (v1 || '').split('.').map(n => parseInt(n, 10) || 0);
  const p2 = (v2 || '').split('.').map(n => parseInt(n, 10) || 0);
  for (let i = 0; i < Math.max(p1.length, p2.length); i++) {
    const num1 = p1[i] || 0;
    const num2 = p2[i] || 0;
    if (num1 > num2) return 1;
    if (num1 < num2) return -1;
  }
  return 0;
}

async function checkForUpdates(manual = false) {
  logger.info(`[UpdateManager] Checking for updates against ${UPDATE_MANIFEST_URL}...`);
  return new Promise((resolve) => {
    try {
      const client = UPDATE_MANIFEST_URL.startsWith('https') ? https : http;
      const req = client.get(UPDATE_MANIFEST_URL, { timeout: 4000 }, (res) => {
        if (res.statusCode !== 200) {
          resolve({ updateAvailable: false, currentVersion: CURRENT_VERSION, message: 'Server status ' + res.statusCode });
          return;
        }

        let raw = '';
        res.on('data', chunk => raw += chunk);
        res.on('end', () => {
          try {
            const manifest = JSON.parse(raw);
            const latestVersion = manifest.version || CURRENT_VERSION;
            const hasUpdate = compareVersions(latestVersion, CURRENT_VERSION) > 0;

            if (hasUpdate) {
              pendingUpdateInfo = {
                currentVersion: CURRENT_VERSION,
                latestVersion: latestVersion,
                downloadUrl: manifest.downloadUrl,
                releaseNotes: manifest.releaseNotes || 'Critical stability, zero-latency IPC, and UI enhancements.'
              };

              logger.info(`[UpdateManager] New version detected: v${latestVersion}. Initiating download...`);
              if (mainWindow && !mainWindow.isDestroyed()) {
                mainWindow.webContents.send('update-available', pendingUpdateInfo);
              }

              downloadUpdatePayload(manifest.downloadUrl);
              resolve({ updateAvailable: true, ...pendingUpdateInfo });
            } else {
              resolve({ updateAvailable: false, currentVersion: CURRENT_VERSION, latestVersion });
            }
          } catch (e) {
            resolve({ updateAvailable: false, currentVersion: CURRENT_VERSION, message: 'Invalid manifest format' });
          }
        });
      });

      req.on('error', (err) => {
        resolve({ updateAvailable: false, currentVersion: CURRENT_VERSION, offline: true, error: err.message });
      });

      req.on('timeout', () => {
        req.destroy();
        resolve({ updateAvailable: false, currentVersion: CURRENT_VERSION, timeout: true });
      });
    } catch (e) {
      resolve({ updateAvailable: false, currentVersion: CURRENT_VERSION, error: e.message });
    }
  });
}

function downloadUpdatePayload(url) {
  if (!url) return;
  const tempDir = app.getPath('temp');
  const targetFile = path.join(tempDir, 'BeatzConnect_Update_Patch.exe');

  try {
    const file = fs.createWriteStream(targetFile);
    const client = url.startsWith('https') ? https : http;
    client.get(url, (res) => {
      res.pipe(file);
      file.on('finish', () => {
        file.close();
        downloadedUpdatePath = targetFile;
        logger.info(`[UpdateManager] Update payload downloaded to ${targetFile}.`);
        if (mainWindow && !mainWindow.isDestroyed()) {
          mainWindow.webContents.send('update-ready', pendingUpdateInfo);
        }
      });
    }).on('error', (err) => {
      logger.warn('[UpdateManager] Silent update download failed:', err.message);
    });
  } catch (err) {
    logger.warn('[UpdateManager] Error preparing update download:', err);
  }
}

function applyDownloadedUpdate() {
  if (downloadedUpdatePath && fs.existsSync(downloadedUpdatePath)) {
    logger.info(`[UpdateManager] Executing installer patch: ${downloadedUpdatePath}`);
    try {
      spawn(downloadedUpdatePath, ['/S'], {
        detached: true,
        stdio: 'ignore'
      });
      isQuitting = true;
      app.quit();
      return true;
    } catch (e) {
      logger.error('[UpdateManager] Failed to launch update patch:', e);
    }
  }
  return false;
}

// ─────────────────────────────────────────────────────────────
// 9. WINDOW & TRAY LIFECYCLE
// ─────────────────────────────────────────────────────────────
function createWindow() {
  const isHiddenStartup = process.argv.includes('--hidden') ||
                          process.argv.includes('--autostart') ||
                          process.argv.includes('--minimized') ||
                          process.argv.includes('-silent');

  logger.info(`[Window] Creating main window (isHiddenStartup=${isHiddenStartup})...`);

  mainWindow = new BrowserWindow({
    width: 1060,
    height: 740,
    minWidth: 920,
    minHeight: 640,
    show: !isHiddenStartup,
    frame: false,
    titleBarStyle: 'hidden',
    backgroundColor: '#181c24',
    icon: path.join(__dirname, 'assets', 'icon.ico'),
    webPreferences: {
      preload: path.join(__dirname, 'preload.js'),
      nodeIntegration: false,
      contextIsolation: true,
      backgroundThrottling: false
    }
  });

  mainWindow.loadFile(path.join(__dirname, 'renderer', 'index.html'));

  mainWindow.on('maximize', () => {
    if (mainWindow && !mainWindow.isDestroyed()) {
      mainWindow.webContents.send('window-state-changed', { isMaximized: true });
    }
  });

  mainWindow.on('unmaximize', () => {
    if (mainWindow && !mainWindow.isDestroyed()) {
      mainWindow.webContents.send('window-state-changed', { isMaximized: false });
    }
  });

  // Do not kill backend when window closes; hide to system tray
  mainWindow.on('close', (event) => {
    if (!isQuitting) {
      event.preventDefault();
      mainWindow.hide();
      logger.info('[Window] Window close intercepted. Minimized to system tray.');
      if (tray) {
        tray.displayBalloon({
          title: 'BeatzConnect',
          content: 'Running in background. Click tray icon to open dashboard.',
          iconType: 'info'
        });
      }
      return false;
    }
  });

  mainWindow.webContents.on('did-finish-load', () => {
    mainWindow.webContents.send('service-state', latestState);
    mainWindow.webContents.send('window-state-changed', { isMaximized: mainWindow.isMaximized() });

    if (latestState.handshakeVerified) {
      mainWindow.webContents.send('handshake-verified', {
        verified: true,
        protocol: 'WebSocket Loopback (RFC 6455)',
        port: activeBackendPort,
        latencyMs: latestState.handshakeLatencyMs,
        timestamp: new Date().toISOString()
      });
    } else {
      mainWindow.webContents.send('connection-status', {
        status: 'connecting',
        message: 'Connecting to service...'
      });
    }

    setTimeout(() => {
      checkForUpdates(false);
    }, 2500);
  });
}

function createSystemTray() {
  try {
    const icoPath = path.join(__dirname, 'assets', 'icon.ico');
    const fallbackPath = path.join(__dirname, 'assets', 'icon.png');
    const trayIconPath = fs.existsSync(icoPath) ? icoPath : fallbackPath;
    const trayIcon = nativeImage.createFromPath(trayIconPath);

    tray = new Tray(trayIcon);
    tray.setToolTip('BeatzConnect - Initializing...');

    updateTrayMenu();

    tray.on('click', () => {
      if (mainWindow) {
        if (mainWindow.isVisible()) {
          mainWindow.hide();
        } else {
          mainWindow.show();
          mainWindow.focus();
        }
      }
    });

    tray.on('double-click', () => {
      if (mainWindow) {
        mainWindow.show();
        mainWindow.focus();
      }
    });
  } catch (err) {
    logger.warn('[Tray] Initialization warning:', err.message);
  }
}

function updateTrayMenu() {
  if (!tray) return;

  try {
    const connectedIcon = path.join(__dirname, 'assets', 'tray-connected.png');
    const disconnectedIcon = path.join(__dirname, 'assets', 'tray-disconnected.png');
    const defaultIcon = path.join(__dirname, 'assets', 'icon.ico');

    let chosenIcon = defaultIcon;
    if (latestState.isConnected && fs.existsSync(connectedIcon)) {
      chosenIcon = connectedIcon;
    } else if (fs.existsSync(disconnectedIcon)) {
      chosenIcon = disconnectedIcon;
    }

    if (fs.existsSync(chosenIcon)) {
      tray.setImage(nativeImage.createFromPath(chosenIcon));
    }

    const statusText = latestState.isConnected
      ? `BeatzConnect: Connected (${latestState.deviceName || 'Phone'})`
      : 'BeatzConnect: Not Connected';

    tray.setToolTip(statusText);

    const contextMenu = Menu.buildFromTemplate([
      {
        label: 'Open BeatzConnect Dashboard',
        click: () => {
          if (mainWindow) {
            mainWindow.show();
            mainWindow.focus();
          }
        }
      },
      { type: 'separator' },
      {
        label: statusText,
        enabled: false
      },
      { type: 'separator' },
      {
        label: 'Lock PC',
        click: () => sendIpcCommand({ type: 'lock_pc' })
      },
      {
        label: 'Toggle Audio Mute',
        click: () => sendIpcCommand({ type: 'toggle_mute' })
      },
      { type: 'separator' },
      {
        label: 'Check for Updates...',
        click: () => checkForUpdates(true)
      },
      {
        label: 'Exit BeatzConnect',
        click: () => {
          isQuitting = true;
          app.quit();
        }
      }
    ]);

    tray.setContextMenu(contextMenu);
  } catch (err) {
    logger.warn('[Tray] Menu update warning:', err.message);
  }
}

// ─────────────────────────────────────────────────────────────
// 10. APP LIFECYCLE & IPC REGISTRATION
// ─────────────────────────────────────────────────────────────
app.whenReady().then(() => {
  logger.info('BeatzConnect app is ready. Initializing components...');
  configureElectronLoginItem();
  createSystemTray();
  createWindow();
  ensureBackendServiceRunning();
});

app.on('before-quit', () => {
  isQuitting = true;
  logger.info('BeatzConnect is shutting down...');

  if (reconnectTimer) {
    clearTimeout(reconnectTimer);
    reconnectTimer = null;
  }

  if (wsClient) {
    try {
      wsClient.close();
    } catch {}
  }

  // Only kill backend process if Electron spawned it directly.
  // If backend was started by boot or already running, leave it alive.
  if (spawnedByElectron && backendProcess) {
    logger.info(`Shutting down backend process (PID ${backendProcess.pid}) spawned by Electron...`);
    try {
      backendProcess.kill();
    } catch (err) {
      logger.error('Error stopping backend process:', err);
    }
  } else {
    logger.info('Leaving background backend service running (started by boot/system).');
  }
});

app.on('window-all-closed', (event) => {
  // Prevent Electron from quitting when window is closed; keep running in tray
  event.preventDefault();
});

// IPC Handlers
ipcMain.handle('get-state', () => latestState);
ipcMain.handle('send-command', (event, cmd) => sendIpcCommand(cmd));
ipcMain.handle('check-for-updates', async () => await checkForUpdates(true));
ipcMain.handle('apply-update', () => applyDownloadedUpdate());

ipcMain.on('window-minimize', () => {
  if (mainWindow) mainWindow.minimize();
});

ipcMain.on('window-maximize', () => {
  if (mainWindow) mainWindow.maximize();
});

ipcMain.on('window-unmaximize', () => {
  if (mainWindow) mainWindow.unmaximize();
});

ipcMain.on('window-toggle-maximize', () => {
  if (mainWindow) {
    if (mainWindow.isMaximized()) {
      mainWindow.unmaximize();
    } else {
      mainWindow.maximize();
    }
  }
});

ipcMain.handle('window-is-maximized', () => {
  return mainWindow ? mainWindow.isMaximized() : false;
});

ipcMain.on('window-hide', () => {
  if (mainWindow) mainWindow.hide();
});

ipcMain.on('window-close', () => {
  if (mainWindow) mainWindow.hide();
});

ipcMain.on('app-quit', () => {
  isQuitting = true;
  app.quit();
});
