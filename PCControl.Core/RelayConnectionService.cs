using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using SocketIOClient;
using SocketIOClient.Transport;

namespace PCControl.Core
{
    /// <summary>
    /// Manages the persistent Socket.IO v4 connection to the Beatz relay server at
    /// https://backend-n4yg.onrender.com
    ///
    /// Protocol (derived from /health { registeredPcs } and Socket.IO EIO=4 handshake):
    ///
    ///   PC → server  : "register_pc"   { pcId, pcName, version }
    ///   server → PC  : "registered"    { pcId, roomId }        (confirmation)
    ///   server → PC  : "command"        { type, … }            (mobile → relay → PC)
    ///   PC → server  : "command_result" { pcId, requestId, result }
    ///   server → PC  : "mobile_joined"  { mobileId }
    ///   server → PC  : "mobile_left"    { mobileId }
    ///   server ↔ PC  : "ping" / "pong"  (keepalive)
    /// </summary>
    public class RelayConnectionService : IDisposable
    {
        // ─── Relay Configuration ─────────────────────────────────────────────
        public const string DefaultRelayUrl     = "https://backend-n4yg.onrender.com";
        private const int   ReconnectBaseMs     = 5_000;
        private const int   ReconnectMaxMs      = 60_000;

        // ─── Dependencies ────────────────────────────────────────────────────
        private readonly NativeHardwareController  _hardware;
        private readonly AudioEndpointController   _audio;
        private readonly WebSocketAccessPointServer _commandProcessor;

        // ─── Socket.IO Client ────────────────────────────────────────────────
        private SocketIOClient.SocketIO? _socket;
        private CancellationTokenSource _cts    = new();
        private int                    _retryMs = ReconnectBaseMs;
        private bool                   _disposed;

        // ─── Stable PC identity (derived from machine name, stable across runs) ─
        private readonly string _pcId;
        private string _secretKey = string.Empty;
        private bool _pairedMobileActive;

        // ─── Wallpaper & Delta Icon Caching ──────────────────────────────────
        private string? _cachedWallpaperBase64;
        private readonly HashSet<string> _sentIconKeys = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _iconLock = new();

        // ─── Event-Driven Task Manager Subscription ──────────────────────────
        private volatile bool _appsSubscribed;
        private CancellationTokenSource? _appsLoopCts;

        // ─── Proactive Telemetry State ───────────────────────────────────────
        private string _lastPcState = "UNLOCKED";
        private int _lastVolume = -1;
        private bool _lastMuted;
        private string _lastMediaTitle = string.Empty;
        private bool _lastIsPlaying;
        private readonly object _telemetryLock = new();

        // ─── Session Persistence Path ────────────────────────────────────────
        private static readonly string SessionFilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "BeatzConnect",
            "relay_session.json");

        // ─── Public state ────────────────────────────────────────────────────
        public string RelayUrl    { get; private set; } = DefaultRelayUrl;
        public string RoomId      { get; private set; } = string.Empty;
        public bool   IsConnected { get; private set; }
        public long   PacketCount { get; private set; }

        // ─── Events ──────────────────────────────────────────────────────────
        /// <summary>Human-readable status / log line.</summary>
        public event Action<string>?         StatusChanged;
        /// <summary>Fires when the socket connects (true) or disconnects (false).</summary>
        public event Action<bool>?           ConnectionChanged;
        /// <summary>Fires on every inbound command packet.</summary>
        public event Action?                 PacketReceived;
        /// <summary>Fires after a command is executed locally.</summary>
        public event Action<string, string>? CommandExecuted;

        // ─────────────────────────────────────────────────────────────────────
        public RelayConnectionService(
            NativeHardwareController hardware,
            AudioEndpointController  audio,
            string?                  relayUrl = null,
            WebSocketAccessPointServer? commandProcessor = null)
        {
            _hardware = hardware;
            _audio    = audio;
            RelayUrl  = relayUrl ?? DefaultRelayUrl;

            // Stable ID: lowercase machine name, no spaces
            _pcId = Environment.MachineName.ToLowerInvariant().Replace(" ", "_");

            _commandProcessor = commandProcessor ?? new WebSocketAccessPointServer(0, _hardware, _audio);
            _commandProcessor.CommandExecuted += (ep, cmd) => CommandExecuted?.Invoke(ep, cmd);

            LoadPersistedSession();
        }

        // ─── Public API ──────────────────────────────────────────────────────

        /// <summary>Start background connection loop.</summary>
        public void Start()
        {
            _cts = new CancellationTokenSource();
            StartTelemetryHooks();
            Task.Run(() => ConnectLoopAsync(_cts.Token));
        }

        /// <summary>Gracefully stop the connection.</summary>
        public void Stop()
        {
            StopAppsPushLoop();
            StopTelemetryHooks();
            if (_socket?.Connected == true)
            {
                try
                {
                    var pwr = _hardware.GetPcPowerStatus("OFF");
                    _socket.EmitAsync("pc-state", new
                    {
                        pcId = _pcId,
                        pcName = Environment.MachineName,
                        pcState = "OFFLINE",
                        powerState = "OFF",
                        isPowerOn = false,
                        hasBattery = pwr.hasBattery,
                        batteryPercentage = pwr.batteryPercentage,
                        isCharging = pwr.isCharging,
                        acOnline = pwr.acOnline,
                        powerStatus = pwr.powerStatus,
                        status = "offline",
                        timestamp = DateTime.UtcNow.ToString("O")
                    }).GetAwaiter().GetResult();
                }
                catch { }
            }
            _cts.Cancel();
            try { _socket?.DisconnectAsync().GetAwaiter().GetResult(); } catch { }
            IsConnected = false;
        }

        // ─── Connection Loop ─────────────────────────────────────────────────

        private async Task ConnectLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await ConnectOnceAsync(ct);
                    _retryMs = ReconnectBaseMs; // reset on clean disconnect
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    Notify($"Connection error: {ex.Message}");
                }

                if (ct.IsCancellationRequested) break;

                Notify($"Reconnecting in {_retryMs / 1000}s…");
                try { await Task.Delay(_retryMs, ct); } catch (OperationCanceledException) { break; }
                _retryMs = Math.Min(_retryMs * 2, ReconnectMaxMs);
            }
        }

        private async Task ConnectOnceAsync(CancellationToken ct)
        {
            Notify($"Connecting → {RelayUrl}");

            _socket?.Dispose();
            _socket = new SocketIOClient.SocketIO(RelayUrl, new SocketIOOptions
            {
                // EIO=4 is default for SocketIOClient 3.x
                Transport            = TransportProtocol.WebSocket,
                AutoUpgrade          = true,
                ReconnectionAttempts = 0,                          // we manage retries
                ConnectionTimeout    = TimeSpan.FromSeconds(30),
                ExtraHeaders         = new Dictionary<string, string>
                {
                    { "X-Client-Type", "pc" },
                    { "X-Client-Version", "3.3.2" }
                }
            });

            // ── Wire events ──────────────────────────────────────────────
            var connectTcs   = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var disconnTcs   = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelledTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var reg = ct.Register(() => cancelledTcs.TrySetCanceled());

            _socket.OnConnected   += OnConnected;
            _socket.OnConnected   += (_, __) => connectTcs.TrySetResult(true);
            _socket.OnDisconnected += OnDisconnected;
            _socket.OnDisconnected += (_, __) => disconnTcs.TrySetResult(true);
            _socket.OnError       += (_, err) =>
            {
                Notify($"Socket error: {err}");
                if (!_socket.Connected) connectTcs.TrySetResult(false);
            };

            // Server → PC events (Unified Command Handler)
            _socket.On("registered",     OnRegistered);
            _socket.On("pc-registered",  OnRegistered);
            _socket.On("command",        resp => HandleUnifiedCommand(resp));
            _socket.On("control-event",  resp => HandleUnifiedCommand(resp));
            _socket.On("trackpad-move",  resp => HandleUnifiedCommand(resp, "TRACKPAD_MOVE"));
            _socket.On("mouse-click",    resp => HandleUnifiedCommand(resp, "MOUSE_CLICK"));
            _socket.On("mouse-scroll",   resp => HandleUnifiedCommand(resp, "SCROLL"));
            _socket.On("volume-change",  resp => HandleUnifiedCommand(resp, "VOLUME_CHANGE"));
            _socket.On("mobile_joined",   OnMobileJoined);
            _socket.On("mobile-joined",   OnMobileJoined);
            _socket.On("mobile_left",     OnMobileLeft);
            _socket.On("mobile-left",     OnMobileLeft);
            _socket.On("device_info",     resp => OnTelemetryReceived(resp, "device_info"));
            _socket.On("device-info",     resp => OnTelemetryReceived(resp, "device_info"));
            _socket.On("battery",         resp => OnTelemetryReceived(resp, "battery"));
            _socket.On("telemetry",       resp => OnTelemetryReceived(resp, "telemetry"));
            _socket.On("phone_wallpaper", resp => OnTelemetryReceived(resp, "phone_wallpaper"));
            _socket.On("phone-wallpaper", resp => OnTelemetryReceived(resp, "phone_wallpaper"));
            _socket.On("wallpaper",       resp => OnTelemetryReceived(resp, "phone_wallpaper"));
            _socket.On("ping",            OnPing);

            // ── Connect ──────────────────────────────────────────────────
            var connectTask = _socket.ConnectAsync();
            var timeoutTask = Task.Delay(TimeSpan.FromSeconds(35), ct);
            var winner = await Task.WhenAny(connectTask, connectTcs.Task, timeoutTask, cancelledTcs.Task);

            if (winner == cancelledTcs.Task || ct.IsCancellationRequested) return;
            if (winner == timeoutTask) throw new TimeoutException("Relay connection timed out.");
            if (connectTask.IsCompleted) await connectTask; // surface any exception

            if (!_socket.Connected)
            {
                var graceWinner = await Task.WhenAny(connectTcs.Task, Task.Delay(TimeSpan.FromSeconds(5), ct));
                if (graceWinner != connectTcs.Task || !connectTcs.Task.Result || !_socket.Connected)
                    throw new InvalidOperationException("Relay socket failed to establish connection.");
            }

            // ── Hold until disconnect or cancellation ─────────────────────
            await Task.WhenAny(disconnTcs.Task, cancelledTcs.Task);
        }

        // ─── Socket Event Handlers ───────────────────────────────────────────

        private async void OnConnected(object? sender, EventArgs e)
        {
            IsConnected = true;
            _retryMs    = ReconnectBaseMs;
            Notify("Socket connected — registering PC…");

            try
            {
                await _socket!.EmitAsync("pc-register", new
                {
                    pcId      = _pcId,
                    pcName    = Environment.MachineName,
                    version   = "3.3.2",
                    roomId    = string.IsNullOrEmpty(RoomId) ? null : RoomId,
                    secretKey = string.IsNullOrEmpty(_secretKey) ? null : _secretKey
                });
            }
            catch (Exception ex)
            {
                Notify($"register error: {ex.Message}");
            }
        }

        private void OnDisconnected(object? sender, string reason)
        {
            IsConnected = false;
            StopAppsPushLoop();
            ClearSentIcons();
            ConnectionChanged?.Invoke(false);
            Notify($"Disconnected: {reason}");
        }

        private void OnRegistered(SocketIOResponse resp)
        {
            try
            {
                var data  = resp.GetValue<JsonElement>(0);
                RoomId    = data.TryGetProperty("roomId",  out var r) ? r.GetString() ?? _pcId : _pcId;
                string id = data.TryGetProperty("pcId",    out var p) ? p.GetString() ?? _pcId : _pcId;
                if (data.TryGetProperty("secretKey", out var sk) && !string.IsNullOrEmpty(sk.GetString()))
                {
                    _secretKey = sk.GetString()!;
                }
                SavePersistedSession();
                Notify($"Registered ✓  Room: {RoomId}  |  PC ID: {id}");
                ConnectionChanged?.Invoke(true);
            }
            catch
            {
                if (string.IsNullOrEmpty(RoomId)) RoomId = _pcId;
                Notify($"Registered (fallback room: {RoomId})");
                ConnectionChanged?.Invoke(true);
            }

            // Re-emit mobile-connected acknowledgement automatically if a paired mobile session is active
            if (_pairedMobileActive && _socket?.Connected == true)
            {
                _ = _socket.EmitAsync("mobile-connected", new
                {
                    pcId      = _pcId,
                    roomId    = RoomId,
                    secretKey = _secretKey,
                    status    = "reconnected"
                });
            }

            // Push initial PC power/battery/DND state immediately on registration
            SendPcStateToRelay();

            // Extract & cache wallpaper once on startup/connect and emit via pc-state
            _ = Task.Run(() =>
            {
                _cachedWallpaperBase64 ??= _hardware.GetWallpaperBase64();
                if (!string.IsNullOrEmpty(_cachedWallpaperBase64) && _socket?.Connected == true)
                {
                    _ = _socket.EmitAsync("pc-state", new
                    {
                        pcId      = _pcId,
                        type      = "WALLPAPER",
                        wallpaper = _cachedWallpaperBase64
                    });
                }
            });
        }

        private void OnMobileJoined(SocketIOResponse resp)
        {
            try
            {
                var payload = resp.GetValue<JsonElement>(0);
                string mobId = payload.TryGetProperty("mobileId", out var idProp) ? idProp.GetString() ?? "?" : "?";
                string devName = payload.TryGetProperty("deviceName", out var dnProp) ? dnProp.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(devName) && payload.TryGetProperty("mobileName", out var mnProp))
                    devName = mnProp.GetString() ?? "";

                if (string.IsNullOrWhiteSpace(devName)) devName = $"Mobile ({mobId.Substring(0, Math.Min(5, mobId.Length))})";

                _pairedMobileActive = true;
                ClearSentIcons();

                _commandProcessor.CurrentDevice.IsConnected = true;
                _commandProcessor.CurrentDevice.DeviceName = devName;
                _commandProcessor.CurrentDevice.Model = "Connected via Cloud Relay";
                _commandProcessor.CurrentDevice.Endpoint = $"Relay ({mobId})";
                _commandProcessor.CurrentDevice.LastSeen = DateTime.UtcNow;

                if (payload.TryGetProperty("batteryPercentage", out var bp) && bp.TryGetInt32(out int bpVal))
                    _commandProcessor.CurrentDevice.BatteryPercentage = Math.Clamp(bpVal, 0, 100);
                else if (payload.TryGetProperty("battery", out var b) && b.TryGetInt32(out int bVal))
                    _commandProcessor.CurrentDevice.BatteryPercentage = Math.Clamp(bVal, 0, 100);

                if (payload.TryGetProperty("isCharging", out var chg) && (chg.ValueKind == JsonValueKind.True || chg.ValueKind == JsonValueKind.False))
                    _commandProcessor.CurrentDevice.IsCharging = chg.GetBoolean();

                if (payload.TryGetProperty("wifiSignal", out var ws) && ws.TryGetInt32(out int wsVal))
                    _commandProcessor.CurrentDevice.WifiSignal = WebSocketAccessPointServer.NormalizeSignalBars(wsVal);

                if (payload.TryGetProperty("cellularSignal", out var cs) && cs.TryGetInt32(out int csVal))
                    _commandProcessor.CurrentDevice.CellularSignal = WebSocketAccessPointServer.NormalizeSignalBars(csVal);
                else if (payload.TryGetProperty("signalStrength", out var ss) && ss.TryGetInt32(out int ssVal))
                    _commandProcessor.CurrentDevice.CellularSignal = WebSocketAccessPointServer.NormalizeSignalBars(ssVal);

                if (payload.TryGetProperty("bluetoothEnabled", out var bt) && (bt.ValueKind == JsonValueKind.True || bt.ValueKind == JsonValueKind.False))
                    _commandProcessor.CurrentDevice.BluetoothEnabled = bt.GetBoolean();
                else if (payload.TryGetProperty("bluetooth", out var bt2) && (bt2.ValueKind == JsonValueKind.True || bt2.ValueKind == JsonValueKind.False))
                    _commandProcessor.CurrentDevice.BluetoothEnabled = bt2.GetBoolean();

                if (payload.TryGetProperty("doNotDisturb", out var dnd) && (dnd.ValueKind == JsonValueKind.True || dnd.ValueKind == JsonValueKind.False))
                    _commandProcessor.CurrentDevice.DoNotDisturb = dnd.GetBoolean();
                else if (payload.TryGetProperty("dnd", out var dnd2) && (dnd2.ValueKind == JsonValueKind.True || dnd2.ValueKind == JsonValueKind.False))
                    _commandProcessor.CurrentDevice.DoNotDisturb = dnd2.GetBoolean();

                if (payload.TryGetProperty("phoneWallpaper", out var pwp) && pwp.ValueKind == JsonValueKind.String)
                    _commandProcessor.CurrentDevice.PhoneWallpaper = pwp.GetString() ?? "";
                else if (payload.TryGetProperty("wallpaper", out var wp) && wp.ValueKind == JsonValueKind.String)
                    _commandProcessor.CurrentDevice.PhoneWallpaper = wp.GetString() ?? "";
                else if (payload.TryGetProperty("wallpaperBase64", out var wp64) && wp64.ValueKind == JsonValueKind.String)
                    _commandProcessor.CurrentDevice.PhoneWallpaper = wp64.GetString() ?? "";

                _commandProcessor.TriggerDeviceStateChanged();
                Notify($"Mobile joined via Relay: {devName} ({mobId})");

                SendPcStateToRelay();
            }
            catch (Exception ex)
            {
                Notify($"mobile_joined error: {ex.Message}");
            }
        }

        private void OnMobileLeft(SocketIOResponse resp)
        {
            try
            {
                _pairedMobileActive = false;
                StopAppsPushLoop();
                ClearSentIcons();
                _commandProcessor.CurrentDevice.IsConnected = false;
                _commandProcessor.CurrentDevice.DeviceName = "Disconnected";
                _commandProcessor.CurrentDevice.BatteryPercentage = 0;
                _commandProcessor.CurrentDevice.IsCharging = false;
                _commandProcessor.CurrentDevice.PhoneWallpaper = "";
                _commandProcessor.CurrentDevice.Endpoint = "";
                _commandProcessor.TriggerDeviceStateChanged();
                Notify("Mobile disconnected from Relay.");
            }
            catch { }
        }

        private void OnTelemetryReceived(SocketIOResponse resp, string defaultType = "device_info")
        {
            try
            {
                var payload = resp.GetValue<JsonElement>(0);
                string rawJson = payload.GetRawText();

                // Ensure "type" is present so ExecuteCommandPayload routes it even if Socket.IO stripped the event name
                if (payload.ValueKind == JsonValueKind.Object &&
                    !payload.TryGetProperty("type", out _) &&
                    !payload.TryGetProperty("action", out _))
                {
                    var dict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(rawJson);
                    if (dict != null)
                    {
                        dict["type"] = JsonSerializer.SerializeToElement(defaultType);
                        rawJson = JsonSerializer.Serialize(dict);
                    }
                }

                PacketCount++;
                PacketReceived?.Invoke();

                // Ensure device is marked connected whenever any command arrives from mobile via relay
                if (!_commandProcessor.CurrentDevice.IsConnected)
                {
                    _pairedMobileActive = true;
                    _commandProcessor.CurrentDevice.IsConnected = true;
                    if (string.IsNullOrEmpty(_commandProcessor.CurrentDevice.DeviceName) ||
                        _commandProcessor.CurrentDevice.DeviceName == "No Mobile Device" ||
                        _commandProcessor.CurrentDevice.DeviceName == "Disconnected")
                    {
                        _commandProcessor.CurrentDevice.DeviceName = "Mobile Device";
                    }
                    _commandProcessor.CurrentDevice.Model = "Connected via Cloud Relay";
                    _commandProcessor.CurrentDevice.Endpoint = "Relay";
                    _commandProcessor.CurrentDevice.LastSeen = DateTime.UtcNow;
                    _commandProcessor.TriggerDeviceStateChanged();
                }
                else
                {
                    _commandProcessor.CurrentDevice.LastSeen = DateTime.UtcNow;
                }
                _commandProcessor.ExecuteCommandPayload(rawJson, "relay");
            }
            catch (Exception ex)
            {
                Notify($"Telemetry error: {ex.Message}");
            }
        }

        public void SendPcStateToRelay()
        {
            if (_socket?.Connected != true) return;
            try
            {
                var (resW, resH) = _hardware.GetScreenResolution();
                bool muted = _audio.GetMute();
                int vol = _audio.GetMasterVolumePercent();
                string pcState, mediaTitle;
                bool isPlaying;
                lock (_telemetryLock)
                {
                    _lastVolume = vol;
                    _lastMuted = muted;
                    pcState = _lastPcState;
                    mediaTitle = _lastMediaTitle;
                    isPlaying = _lastIsPlaying;
                }
                var pwr = _hardware.GetPcPowerStatus(pcState == "LOCKED" ? "LOCKED" : "ON");
                _ = _socket.EmitAsync("pc-state", new
                {
                    pcId              = _pcId,
                    pcName            = Environment.MachineName,
                    pcState           = pcState,
                    powerState        = pwr.powerState,
                    isPowerOn         = true,
                    hasBattery        = pwr.hasBattery,
                    batteryPercentage = pwr.batteryPercentage,
                    isCharging        = pwr.isCharging,
                    acOnline          = pwr.acOnline,
                    powerStatus       = pwr.powerStatus,
                    batteryLifeRemainingSeconds = pwr.batteryLifeRemainingSeconds,
                    doNotDisturb      = _commandProcessor.CurrentDevice.DoNotDisturb || _hardware.GetDoNotDisturb(),
                    volume            = vol,
                    muted             = muted,
                    isMuted           = muted,
                    mediaTitle        = mediaTitle,
                    isPlaying         = isPlaying,
                    resolution        = $"{resW}x{resH}",
                    status            = "online",
                    timestamp         = DateTime.UtcNow.ToString("O")
                });
            }
            catch { }
        }

        // ─── Unified Command Handler ─────────────────────────────────────────

        private void HandleUnifiedCommand(SocketIOResponse resp, string? defaultType = null)
        {
            string? requestId = null;
            try
            {
                var payload = resp.GetValue<JsonElement>(0);
                requestId = payload.TryGetProperty("requestId", out var rid) ? rid.GetString() : null;
                string rawType = payload.TryGetProperty("type", out var tProp) && tProp.ValueKind == JsonValueKind.String
                    ? (tProp.GetString() ?? string.Empty)
                    : string.Empty;
                if (string.IsNullOrWhiteSpace(rawType) &&
                    payload.TryGetProperty("action", out var actProp) &&
                    actProp.ValueKind == JsonValueKind.String)
                {
                    rawType = actProp.GetString() ?? string.Empty;
                }
                if (string.IsNullOrWhiteSpace(rawType))
                {
                    rawType = defaultType ?? string.Empty;
                }
                string cmdType = rawType.Trim().ToUpperInvariant();

                PacketCount++;
                PacketReceived?.Invoke();

                // Ensure device is marked connected whenever any command arrives from mobile via relay
                if (!_commandProcessor.CurrentDevice.IsConnected)
                {
                    _pairedMobileActive = true;
                    _commandProcessor.CurrentDevice.IsConnected = true;
                    if (string.IsNullOrEmpty(_commandProcessor.CurrentDevice.DeviceName) ||
                        _commandProcessor.CurrentDevice.DeviceName == "No Mobile Device" ||
                        _commandProcessor.CurrentDevice.DeviceName == "Disconnected")
                    {
                        _commandProcessor.CurrentDevice.DeviceName = "Mobile Device";
                    }
                    _commandProcessor.CurrentDevice.Model = "Connected via Cloud Relay";
                    _commandProcessor.CurrentDevice.Endpoint = "Relay";
                    _commandProcessor.CurrentDevice.LastSeen = DateTime.UtcNow;
                    _commandProcessor.TriggerDeviceStateChanged();
                }
                else
                {
                    _commandProcessor.CurrentDevice.LastSeen = DateTime.UtcNow;
                }

                switch (cmdType)
                {
                    case "TRACKPAD_MOVE":
                    case "MOUSE_MOVE":
                    {
                        int dx = payload.TryGetProperty("dx", out var x) ? (int)Math.Round(x.GetDouble()) : 0;
                        int dy = payload.TryGetProperty("dy", out var y) ? (int)Math.Round(y.GetDouble()) : 0;
                        _hardware.MoveMouseRelative(dx, dy);
                        CommandExecuted?.Invoke("relay", $"Move ({dx}, {dy})");
                        EmitCommandResult(requestId, new { status = "ok", type = cmdType });
                        break;
                    }

                    case "MOUSE_CLICK":
                    {
                        string btn = payload.TryGetProperty("button", out var b) ? b.GetString() ?? "left" : "left";
                        string st = payload.TryGetProperty("state", out var s) ? s.GetString() ?? "tap" : "tap";
                        MouseButton button = btn.ToLowerInvariant() switch
                        {
                            "right"  => MouseButton.Right,
                            "middle" => MouseButton.Middle,
                            _        => MouseButton.Left
                        };

                        if (st.Equals("double", StringComparison.OrdinalIgnoreCase))
                            _hardware.MouseDoubleClick(button);
                        else if (st.Equals("down", StringComparison.OrdinalIgnoreCase))
                            _hardware.MouseButtonDown(button);
                        else if (st.Equals("up", StringComparison.OrdinalIgnoreCase))
                            _hardware.MouseButtonUp(button);
                        else
                            _hardware.MouseClick(button);

                        CommandExecuted?.Invoke("relay", $"Click {button} ({st})");
                        EmitCommandResult(requestId, new { status = "ok", type = cmdType });
                        break;
                    }

                    case "SCROLL":
                    case "MOUSE_SCROLL":
                    {
                        double delta = 0;
                        if (payload.TryGetProperty("deltaY", out var dy)) delta = dy.GetDouble();
                        else if (payload.TryGetProperty("delta", out var d)) delta = d.GetDouble();

                        int scrollDelta = (int)Math.Round(-delta * 1.5);
                        _hardware.MouseScrollVertical(scrollDelta);
                        CommandExecuted?.Invoke("relay", $"Scroll {scrollDelta}");
                        EmitCommandResult(requestId, new { status = "ok", type = cmdType });
                        break;
                    }

                    case "VOLUME_CHANGE":
                    {
                        if (payload.TryGetProperty("mute", out var m) && m.ValueKind == JsonValueKind.True)
                        {
                            _audio.SetMute(true);
                            CommandExecuted?.Invoke("relay", "Volume Muted");
                        }
                        else
                        {
                            int level = 50;
                            if (payload.TryGetProperty("level", out var l)) level = l.GetInt32();
                            else if (payload.TryGetProperty("percent", out var p)) level = p.GetInt32();

                            _audio.SetMasterVolumePercent(level);
                            if (payload.TryGetProperty("mute", out var m2) && m2.ValueKind == JsonValueKind.False)
                                _audio.SetMute(false);

                            CommandExecuted?.Invoke("relay", $"Volume Set {level}%");
                        }
                        EmitCommandResult(requestId, new { status = "ok", type = cmdType });
                        break;
                    }

                    case "GET_PC_BATTERY":
                    case "PC_BATTERY":
                    case "GET_BATTERY":
                    case "BATTERY_STATUS":
                    case "LAPTOP_BATTERY":
                    case "GET_LAPTOP_BATTERY":
                    case "GET_POWER_STATUS":
                    case "PC_POWER_STATUS":
                    case "POWER_STATUS":
                    case "GET_POWER_DETAILS":
                    case "PC_POWER_DETAILS":
                    case "GET_PC_STATUS":
                    case "PC_STATUS":
                    case "LAPTOP_STATUS":
                    case "GET_SYSTEM_STATUS":
                    {
                        var pwr = _hardware.GetPcPowerStatus(_lastPcState == "LOCKED" ? "LOCKED" : "ON");
                        var resultObj = new
                        {
                            status = "ok",
                            type = "PC_POWER_STATUS",
                            pcId = _pcId,
                            pcName = Environment.MachineName,
                            isPowerOn = true,
                            hasBattery = pwr.hasBattery,
                            batteryPercentage = pwr.batteryPercentage,
                            isCharging = pwr.isCharging,
                            acOnline = pwr.acOnline,
                            powerStatus = pwr.powerStatus,
                            powerState = pwr.powerState,
                            batteryLifeRemainingSeconds = pwr.batteryLifeRemainingSeconds,
                            pcState = _lastPcState,
                            doNotDisturb = _commandProcessor.CurrentDevice.DoNotDisturb || _hardware.GetDoNotDisturb(),
                            timestamp = DateTime.UtcNow.ToString("O")
                        };
                        EmitCommandResult(requestId, resultObj);
                        SendPcStateToRelay();
                        break;
                    }

                    case "SHUTDOWN":
                    case "POWER_OFF":
                    case "RESTART":
                    case "REBOOT":
                    case "SLEEP":
                    case "SYSTEM_POWER":
                    case "POWER":
                    {
                        string powerAction = cmdType;
                        if (cmdType == "SYSTEM_POWER" || cmdType == "POWER")
                        {
                            powerAction = payload.TryGetProperty("action", out var pa)
                                ? (pa.GetString() ?? "").Trim().ToUpperInvariant()
                                : "";
                        }

                        string powerStateLabel = powerAction switch
                        {
                            "SHUTDOWN" or "POWER_OFF" => "SHUTTING_DOWN",
                            "RESTART" or "REBOOT" => "RESTARTING",
                            "SLEEP" => "SLEEPING",
                            "LOCK" or "LOCK_PC" => "LOCKED",
                            _ => "OFF"
                        };

                        if (_socket?.Connected == true)
                        {
                            var pwr = _hardware.GetPcPowerStatus(powerStateLabel);
                            _ = _socket.EmitAsync("pc-state", new
                            {
                                pcId = _pcId,
                                pcName = Environment.MachineName,
                                pcState = powerStateLabel,
                                powerState = powerStateLabel,
                                hasBattery = pwr.hasBattery,
                                batteryPercentage = pwr.batteryPercentage,
                                isCharging = pwr.isCharging,
                                acOnline = pwr.acOnline,
                                powerStatus = pwr.powerStatus,
                                status = powerStateLabel == "LOCKED" ? "online" : "offline",
                                timestamp = DateTime.UtcNow.ToString("O")
                            });
                        }

                        EmitCommandResult(requestId, new { status = "ok", type = cmdType, action = powerAction, powerState = powerStateLabel });

                        if (powerAction == "SHUTDOWN" || powerAction == "POWER_OFF") _hardware.ShutdownComputer();
                        else if (powerAction == "RESTART" || powerAction == "REBOOT") _hardware.RestartComputer();
                        else if (powerAction == "SLEEP") _hardware.SleepComputer();
                        else if (powerAction == "LOCK" || powerAction == "LOCK_PC") _hardware.LockScreen();

                        CommandExecuted?.Invoke("relay", $"Power: {powerAction}");
                        break;
                    }

                    case "GET_WALLPAPER":
                    {
                        _cachedWallpaperBase64 = _hardware.GetWallpaperBase64() ?? _cachedWallpaperBase64;
                        EmitCommandResult(requestId, new
                        {
                            status    = !string.IsNullOrEmpty(_cachedWallpaperBase64) ? "ok" : "error",
                            type      = "WALLPAPER",
                            wallpaper = _cachedWallpaperBase64 ?? string.Empty
                        });
                        break;
                    }

                    case "APP_LIST":
                    case "GET_APPS":
                    case "SUBSCRIBE_APPS":
                    {
                        bool subscribe = true;
                        if (payload.TryGetProperty("subscribe", out var subProp) && subProp.ValueKind == JsonValueKind.False)
                            subscribe = false;
                        else if (payload.TryGetProperty("enabled", out var enProp) && enProp.ValueKind == JsonValueKind.False)
                            subscribe = false;

                        bool forceFullIcons =
                            (payload.TryGetProperty("fullIcons", out var fiProp) && fiProp.ValueKind == JsonValueKind.True) ||
                            (payload.TryGetProperty("force", out var fProp) && fProp.ValueKind == JsonValueKind.True);

                        if (subscribe) StartAppsPushLoop();
                        else StopAppsPushLoop();

                        var appPayload = BuildDeltaAppListPayload(forceFullIcons);
                        EmitCommandResult(requestId, appPayload);
                        break;
                    }

                    case "UNSUBSCRIBE_APPS":
                    {
                        StopAppsPushLoop();
                        EmitCommandResult(requestId, new { status = "ok", type = "UNSUBSCRIBE_APPS" });
                        break;
                    }

                    default:
                    {
                        string rawJson = payload.GetRawText();
                        string result = _commandProcessor.ExecuteCommandPayload(rawJson, "relay");
                        if (cmdType is "TOGGLE_DND" or "SET_DND" or "DND" or "TOGGLE_MUTE" or "MUTE")
                        {
                            SendPcStateToRelay();
                        }
                        object? parsedResult = string.IsNullOrWhiteSpace(result)
                            ? new { status = "ok", type = cmdType }
                            : JsonSerializer.Deserialize<object>(result);
                        EmitCommandResult(requestId, parsedResult);
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                Notify($"Command error: {ex.Message}");
                EmitCommandResult(requestId, new { status = "error", message = ex.Message });
            }
        }

        private void EmitCommandResult(string? requestId, object? result)
        {
            if (_socket?.Connected != true) return;
            _ = _socket.EmitAsync("command_result", new
            {
                pcId      = _pcId,
                requestId = requestId,
                result    = result
            });
        }

        private async void OnPing(SocketIOResponse resp)
        {
            if (_socket?.Connected == true)
            {
                await _socket.EmitAsync("pong", new
                {
                    pcId = _pcId,
                    time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                });
            }
        }

        // ─── Delta Icon Caching & Event-Driven Task Manager ──────────────────

        private void ClearSentIcons()
        {
            lock (_iconLock) _sentIconKeys.Clear();
        }

        private object BuildDeltaAppListPayload(bool forceFullIcons = false)
        {
            var (apps, allIcons) = _hardware.GetTaskManagerProcessesWithIcons();
            var deltaIcons = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            lock (_iconLock)
            {
                if (forceFullIcons)
                {
                    _sentIconKeys.Clear();
                }
                foreach (var kvp in allIcons)
                {
                    if (_sentIconKeys.Add(kvp.Key))
                    {
                        deltaIcons[kvp.Key] = kvp.Value;
                    }
                }
            }

            int appCount = 0, bgCount = 0, sysCount = 0;
            double totalMemMb = 0, totalCpuPct = 0;
            foreach (var p in apps)
            {
                if (p.category == "app") appCount++;
                else if (p.category == "background") bgCount++;
                else sysCount++;
                totalMemMb += p.memoryUsageMb;
                totalCpuPct += p.cpuUsage;
            }

            return new
            {
                status = "ok",
                type   = "APP_LIST",
                apps,
                icons  = deltaIcons,
                summary = new
                {
                    totalCount      = apps.Count,
                    appCount,
                    backgroundCount = bgCount,
                    systemCount     = sysCount,
                    totalMemoryMb   = Math.Round(totalMemMb, 1),
                    totalCpuPercent = Math.Round(Math.Clamp(totalCpuPct, 0.0, 100.0), 1),
                    cpuCount        = Environment.ProcessorCount
                }
            };
        }

        private void StartAppsPushLoop()
        {
            if (_appsSubscribed) return;
            _appsSubscribed = true;
            _appsLoopCts?.Cancel();
            _appsLoopCts = new CancellationTokenSource();
            var ct = _appsLoopCts.Token;

            _ = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested && _appsSubscribed)
                {
                    try
                    {
                        await Task.Delay(3000, ct);
                        if (!_pairedMobileActive || _socket?.Connected != true)
                        {
                            _appsSubscribed = false;
                            break;
                        }
                        var payload = BuildDeltaAppListPayload();
                        EmitCommandResult(null, payload);
                    }
                    catch (OperationCanceledException) { break; }
                    catch { }
                }
            }, ct);
        }

        private void StopAppsPushLoop()
        {
            _appsSubscribed = false;
            try { _appsLoopCts?.Cancel(); } catch { }
        }

        // ─── Session Persistence ─────────────────────────────────────────────

        private void LoadPersistedSession()
        {
            try
            {
                if (File.Exists(SessionFilePath))
                {
                    var json = File.ReadAllText(SessionFilePath);
                    var doc = JsonSerializer.Deserialize<JsonElement>(json);
                    if (doc.TryGetProperty("roomId", out var r) && r.ValueKind == JsonValueKind.String)
                        RoomId = r.GetString() ?? string.Empty;
                    if (doc.TryGetProperty("secretKey", out var sk) && sk.ValueKind == JsonValueKind.String)
                        _secretKey = sk.GetString() ?? string.Empty;
                }
            }
            catch { }

            if (string.IsNullOrWhiteSpace(RoomId))
            {
                RoomId = _pcId;
                SavePersistedSession();
            }
        }

        private void SavePersistedSession()
        {
            try
            {
                string? dir = Path.GetDirectoryName(SessionFilePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var json = JsonSerializer.Serialize(new { roomId = RoomId, secretKey = _secretKey });
                File.WriteAllText(SessionFilePath, json);
            }
            catch { }
        }

        // ─── Proactive pc-state Telemetry (Volume, Lock, Media) ──────────────

        private CancellationTokenSource? _mediaPollCts;

        private void StartTelemetryHooks()
        {
            _lastVolume = _audio.GetMasterVolumePercent();
            _lastMuted  = _audio.GetMute();

            SystemEvents.SessionSwitch += OnSessionSwitch;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            _audio.VolumeChanged       += OnAudioVolumeChanged;
            _audio.StartVolumeNotifications();

            _mediaPollCts?.Cancel();
            _mediaPollCts = new CancellationTokenSource();
            _ = PollGsmtcMediaLoopAsync(_mediaPollCts.Token);
        }

        private void StopTelemetryHooks()
        {
            try { SystemEvents.SessionSwitch -= OnSessionSwitch; } catch { }
            try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch { }
            try { _audio.VolumeChanged -= OnAudioVolumeChanged; } catch { }
            _audio.StopVolumeNotifications();
            try { _mediaPollCts?.Cancel(); } catch { }
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Suspend)
            {
                if (_socket?.Connected == true)
                {
                    var pwr = _hardware.GetPcPowerStatus("SLEEPING");
                    _ = _socket.EmitAsync("pc-state", new
                    {
                        pcId = _pcId,
                        pcName = Environment.MachineName,
                        pcState = "SLEEPING",
                        powerState = "SLEEPING",
                        hasBattery = pwr.hasBattery,
                        batteryPercentage = pwr.batteryPercentage,
                        isCharging = pwr.isCharging,
                        acOnline = pwr.acOnline,
                        powerStatus = pwr.powerStatus,
                        status = "offline",
                        timestamp = DateTime.UtcNow.ToString("O")
                    });
                }
            }
            else if (e.Mode == PowerModes.Resume || e.Mode == PowerModes.StatusChange)
            {
                SendPcStateToRelay();
            }
        }

        private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.SessionLock)
                UpdateAndPushTelemetry(pcState: "LOCKED");
            else if (e.Reason == SessionSwitchReason.SessionUnlock)
                UpdateAndPushTelemetry(pcState: "UNLOCKED");
        }

        private void OnAudioVolumeChanged(int volume, bool muted)
        {
            UpdateAndPushTelemetry(volume: volume, muted: muted);
        }

        private async Task PollGsmtcMediaLoopAsync(CancellationToken ct)
        {
            try
            {
                var manager = await Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        var session = manager.GetCurrentSession();
                        string title = string.Empty;
                        bool isPlaying = false;

                        if (session != null)
                        {
                            var playback = session.GetPlaybackInfo();
                            isPlaying = playback?.PlaybackStatus ==
                                Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                            var props = await session.TryGetMediaPropertiesAsync();
                            title = props?.Title ?? string.Empty;
                        }

                        UpdateAndPushTelemetry(mediaTitle: title, isPlaying: isPlaying);
                    }
                    catch { }

                    await Task.Delay(3000, ct);
                }
            }
            catch { }
        }

        private void UpdateAndPushTelemetry(
            string? pcState = null,
            int? volume = null,
            bool? muted = null,
            string? mediaTitle = null,
            bool? isPlaying = null)
        {
            bool changed = false;
            string curPcState;
            int curVol;
            bool curMuted;
            string curMedia;
            bool curPlaying;

            lock (_telemetryLock)
            {
                if (pcState != null && pcState != _lastPcState) { _lastPcState = pcState; changed = true; }
                if (volume.HasValue && volume.Value != _lastVolume) { _lastVolume = volume.Value; changed = true; }
                if (muted.HasValue && muted.Value != _lastMuted) { _lastMuted = muted.Value; changed = true; }
                if (mediaTitle != null && mediaTitle != _lastMediaTitle) { _lastMediaTitle = mediaTitle; changed = true; }
                if (isPlaying.HasValue && isPlaying.Value != _lastIsPlaying) { _lastIsPlaying = isPlaying.Value; changed = true; }

                curPcState = _lastPcState;
                curVol     = _lastVolume;
                curMuted   = _lastMuted;
                curMedia   = _lastMediaTitle;
                curPlaying = _lastIsPlaying;
            }

            if (changed && _socket?.Connected == true)
            {
                _ = _socket.EmitAsync("pc-state", new
                {
                    pcId       = _pcId,
                    pcState    = curPcState,
                    volume     = curVol,
                    muted      = curMuted,
                    mediaTitle = curMedia,
                    isPlaying  = curPlaying,
                    timestamp  = DateTime.UtcNow.ToString("O")
                });
            }
        }

        // ─── Helpers ─────────────────────────────────────────────────────────

        private static string SafeGetString(SocketIOResponse resp, string key)
        {
            try
            {
                var el = resp.GetValue<JsonElement>(0);
                return el.TryGetProperty(key, out var v) ? v.GetString() ?? "?" : "?";
            }
            catch { return "?"; }
        }

        private void Notify(string msg) => StatusChanged?.Invoke(msg);

        // ─── IDisposable ─────────────────────────────────────────────────────

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Stop();
            _socket?.Dispose();
        }
    }
}
