using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PCControl.Core
{
    public class CommandPacket
    {
        public string? type { get; set; }
        public double? dx { get; set; }
        public double? dy { get; set; }
        public int? x { get; set; }
        public int? y { get; set; }
        public string? button { get; set; }
        public string? state { get; set; }
        public int? delta { get; set; }
        public double? deltaY { get; set; }
        public string? text { get; set; }
        public string? key { get; set; }
        public string? combo { get; set; }
        public int? percent { get; set; }
        public bool? mute { get; set; }
        public string? action { get; set; }
        public string? pin { get; set; }
        public string? token { get; set; }
        public long? hwnd { get; set; }
        public int? pid { get; set; }
        public int? level { get; set; }
        public double? sensitivity { get; set; }
        public bool? autoStart { get; set; }
        public string? deviceName { get; set; }
        public string? name { get; set; }
        public string? mobileName { get; set; }
        public string? phoneName { get; set; }
        public string? model { get; set; }
        public int? battery { get; set; }
        public int? batteryPercentage { get; set; }
        public int? batteryLevel { get; set; }
        public bool? isCharging { get; set; }
        public int? wifiSignal { get; set; }
        public int? wifiLevel { get; set; }
        public int? cellularSignal { get; set; }
        public int? cellLevel { get; set; }
        public int? signalStrength { get; set; }
        public int? signal { get; set; }
        public bool? bluetoothEnabled { get; set; }
        public bool? bluetooth { get; set; }
        public bool? doNotDisturb { get; set; }
        public bool? dnd { get; set; }
        public bool? isMuted { get; set; }
        public bool? muted { get; set; }
        public string? wallpaper { get; set; }
        public string? phoneWallpaper { get; set; }
        public string? wallpaperBase64 { get; set; }
        public string? image { get; set; }
        public string? data { get; set; }
        public string? base64 { get; set; }
    }

    public class ConnectedDeviceInfo
    {
        public bool IsConnected { get; set; } = false;
        public string DeviceName { get; set; } = "No Mobile Device";
        public string Model { get; set; } = "Awaiting Pairing";
        public int BatteryPercentage { get; set; } = 0;
        public bool IsCharging { get; set; } = false;
        public int WifiSignal { get; set; } = 4;
        public int CellularSignal { get; set; } = 4;
        public bool BluetoothEnabled { get; set; } = true;
        public bool DoNotDisturb { get; set; } = false;
        public bool IsMuted { get; set; } = false;
        public string PhoneWallpaper { get; set; } = "";
        public string Endpoint { get; set; } = "";
        public DateTime LastSeen { get; set; } = DateTime.MinValue;
    }

    public class WebSocketAccessPointServer
    {
        private readonly int _port;
        private readonly NativeHardwareController _hardware;
        private readonly AudioEndpointController _audio;
        private TcpListener? _tcpListener;
        private CancellationTokenSource? _cts;
        private readonly ConcurrentDictionary<string, NetworkStream> _clients = new();

        private UdpClient? _udpDiscoveryClient;
        private CancellationTokenSource? _udpCts;

        public ConnectedDeviceInfo CurrentDevice { get; } = new();

        public event Action<string>? ClientConnected;
        public event Action<string>? ClientDisconnected;
        public event Action<ConnectedDeviceInfo>? DeviceStateChanged;
        public event Action<string, string>? CommandExecuted;
        public event Action? PacketReceived;

        public void TriggerDeviceStateChanged() => DeviceStateChanged?.Invoke(CurrentDevice);

        public bool IsRunning { get; private set; }
        public int ConnectedClientsCount => _clients.Count;

        public WebSocketAccessPointServer(int port, NativeHardwareController hardware, AudioEndpointController audio)
        {
            _port = port;
            _hardware = hardware;
            _audio = audio;
        }

        public void Start()
        {
            if (IsRunning) return;

            try
            {
                _cts = new CancellationTokenSource();
                _tcpListener = new TcpListener(IPAddress.Any, _port);
                _tcpListener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                _tcpListener.Server.NoDelay = true;
                _tcpListener.Start();
                IsRunning = true;

                Task.Run(() => AcceptLoopAsync(_cts.Token));

                // Launch high-speed UDP auto-discovery on port (port + 1) e.g. 8081
                StartUdpDiscovery();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[WebSocketServer] Failed to start on port {_port}: {ex.Message}");
            }
        }

        public void Stop()
        {
            if (!IsRunning) return;

            IsRunning = false;
            _cts?.Cancel();
            _udpCts?.Cancel();

            try { _tcpListener?.Stop(); } catch { }
            try { _udpDiscoveryClient?.Close(); } catch { }

            foreach (var stream in _clients.Values)
            {
                try { stream.Close(); } catch { }
            }
            _clients.Clear();
        }

        public void SetSimulatedDevice(string deviceName, int batteryPercentage, bool isCharging, bool isConnected = true)
        {
            CurrentDevice.IsConnected = isConnected;
            CurrentDevice.DeviceName = isConnected ? deviceName : "Disconnected";
            CurrentDevice.Model = isConnected ? "Simulated Mobile Device" : "Awaiting Pairing";
            CurrentDevice.BatteryPercentage = batteryPercentage;
            CurrentDevice.IsCharging = isCharging;
            CurrentDevice.Endpoint = isConnected ? "127.0.0.1:simulated" : "";
            CurrentDevice.LastSeen = DateTime.UtcNow;
            DeviceStateChanged?.Invoke(CurrentDevice);
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && IsRunning)
            {
                try
                {
                    TcpClient client = await _tcpListener!.AcceptTcpClientAsync(ct);
                    client.NoDelay = true;
                    string endpoint = client.Client.RemoteEndPoint?.ToString() ?? "Unknown";

                    _ = Task.Run(() => HandleClientAsync(client, endpoint, ct), ct);
                }
                catch when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception)
                {
                    if (!IsRunning) break;
                    await Task.Delay(100, ct);
                }
            }
        }

        private async Task HandleClientAsync(TcpClient client, string endpoint, CancellationToken ct)
        {
            using (client)
            using (NetworkStream stream = client.GetStream())
            {
                _clients[endpoint] = stream;
                CurrentDevice.IsConnected = true;
                CurrentDevice.Endpoint = endpoint;
                CurrentDevice.LastSeen = DateTime.UtcNow;
                if (CurrentDevice.DeviceName == "No Mobile Device" || CurrentDevice.DeviceName == "Disconnected")
                {
                    CurrentDevice.DeviceName = $"Mobile Client ({endpoint})";
                }
                ClientConnected?.Invoke(endpoint);
                DeviceStateChanged?.Invoke(CurrentDevice);

                try
                {
                    byte[] buffer = new byte[8192];
                    int bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length, ct);
                    if (bytesRead <= 0) return;

                    string initialData = Encoding.UTF8.GetString(buffer, 0, bytesRead);

                    // Check if HTTP WebSocket upgrade request
                    if (initialData.Contains("Upgrade: websocket", StringComparison.OrdinalIgnoreCase))
                    {
                        await PerformWebSocketHandshake(stream, initialData, ct);
                        await ProcessWebSocketFramesAsync(stream, endpoint, ct);
                    }
                    else
                    {
                        // Direct Raw TCP streaming protocol (supports newline-delimited text & JSON)
                        await ProcessRawTcpStreamAsync(stream, initialData, endpoint, ct);
                    }
                }
                catch { }
                finally
                {
                    _clients.TryRemove(endpoint, out _);
                    ClientDisconnected?.Invoke(endpoint);
                    if (_clients.IsEmpty)
                    {
                        CurrentDevice.IsConnected = false;
                        CurrentDevice.DeviceName = "Disconnected";
                        CurrentDevice.BatteryPercentage = 0;
                        CurrentDevice.IsCharging = false;
                        CurrentDevice.PhoneWallpaper = "";
                        CurrentDevice.Endpoint = "";
                        DeviceStateChanged?.Invoke(CurrentDevice);
                    }
                }
            }
        }

        #region WebSocket RFC 6455 Framing

        private async Task PerformWebSocketHandshake(NetworkStream stream, string header, CancellationToken ct)
        {
            string secKey = "";
            var match = Regex.Match(header, @"Sec-WebSocket-Key:\s*(.*)\r\n", RegexOptions.IgnoreCase);
            if (match.Success)
            {
                secKey = match.Groups[1].Value.Trim();
            }

            string acceptKey = Convert.ToBase64String(
                SHA1.Create().ComputeHash(Encoding.UTF8.GetBytes(secKey + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"))
            );

            string response = "HTTP/1.1 101 Switching Protocols\r\n" +
                              "Upgrade: websocket\r\n" +
                              "Connection: Upgrade\r\n" +
                              $"Sec-WebSocket-Accept: {acceptKey}\r\n\r\n";

            byte[] responseBytes = Encoding.UTF8.GetBytes(response);
            await stream.WriteAsync(responseBytes, 0, responseBytes.Length, ct);
            await stream.FlushAsync(ct);
        }

        private async Task ProcessWebSocketFramesAsync(NetworkStream stream, string endpoint, CancellationToken ct)
        {
            byte[] header = new byte[2];

            while (!ct.IsCancellationRequested && IsRunning)
            {
                int read = await stream.ReadAsync(header, 0, 2, ct);
                if (read < 2) break;

                int opcode = header[0] & 0x0F;
                if (opcode == 0x8) // Connection Close
                {
                    try
                    {
                        await stream.WriteAsync(new byte[] { 0x88, 0x00 }, 0, 2, ct);
                        await stream.FlushAsync(ct);
                    }
                    catch { }
                    break;
                }

                bool isMasked = (header[1] & 0x80) != 0;
                ulong payloadLen = (ulong)(header[1] & 0x7F);

                if (payloadLen == 126)
                {
                    byte[] ext = new byte[2];
                    await stream.ReadAsync(ext, 0, 2, ct);
                    payloadLen = (ulong)((ext[0] << 8) | ext[1]);
                }
                else if (payloadLen == 127)
                {
                    byte[] ext = new byte[8];
                    await stream.ReadAsync(ext, 0, 8, ct);
                    payloadLen = BitConverter.ToUInt64(ext, 0);
                }

                byte[] masks = new byte[4];
                if (isMasked)
                {
                    await stream.ReadAsync(masks, 0, 4, ct);
                }

                byte[] payload = new byte[payloadLen];
                ulong totalRead = 0;
                while (totalRead < payloadLen)
                {
                    int r = await stream.ReadAsync(payload, (int)totalRead, (int)(payloadLen - totalRead), ct);
                    if (r <= 0) break;
                    totalRead += (ulong)r;
                }

                if (isMasked)
                {
                    for (ulong i = 0; i < payloadLen; i++)
                    {
                        payload[i] = (byte)(payload[i] ^ masks[i % 4]);
                    }
                }

                // Ping frame (0x9): Respond with Pong (0xA) immediately!
                if (opcode == 0x9)
                {
                    byte[] pongHeader = new byte[] { 0x8A, (byte)payload.Length };
                    await stream.WriteAsync(pongHeader, 0, pongHeader.Length, ct);
                    if (payload.Length > 0)
                    {
                        await stream.WriteAsync(payload, 0, payload.Length, ct);
                    }
                    await stream.FlushAsync(ct);
                    continue;
                }

                // Pong frame (0xA)
                if (opcode == 0xA)
                {
                    continue;
                }

                string message = Encoding.UTF8.GetString(payload);
                PacketReceived?.Invoke();
                string responseJson = ExecuteCommandPayload(message, endpoint);

                if (!string.IsNullOrEmpty(responseJson))
                {
                    await SendWebSocketFrameAsync(stream, responseJson, ct);
                }
            }
        }

        private async Task SendWebSocketFrameAsync(NetworkStream stream, string text, CancellationToken ct)
        {
            byte[] payload = Encoding.UTF8.GetBytes(text);
            List<byte> frame = new() { 0x81 }; // FIN + Text frame

            if (payload.Length <= 125)
            {
                frame.Add((byte)payload.Length);
            }
            else if (payload.Length <= 65535)
            {
                frame.Add(126);
                frame.Add((byte)((payload.Length >> 8) & 0xFF));
                frame.Add((byte)(payload.Length & 0xFF));
            }
            else
            {
                frame.Add(127);
                long len64 = payload.Length;
                for (int i = 7; i >= 0; i--)
                    frame.Add((byte)((len64 >> (8 * i)) & 0xFF));
            }

            frame.AddRange(payload);
            byte[] data = frame.ToArray();
            await stream.WriteAsync(data, 0, data.Length, ct);
            await stream.FlushAsync(ct);
        }

        #endregion

        #region Raw TCP Stream Handler

        private async Task ProcessRawTcpStreamAsync(NetworkStream stream, string initialData, string endpoint, CancellationToken ct)
        {
            byte[] banner = Encoding.UTF8.GetBytes("{\"status\":\"READY\",\"server\":\"PCControl\",\"version\":\"1.0\"}\n");
            await stream.WriteAsync(banner, 0, banner.Length, ct);

            StringBuilder sb = new(initialData);
            byte[] buffer = new byte[4096];

            while (!ct.IsCancellationRequested && IsRunning)
            {
                string accumulated = sb.ToString();
                int newlineIdx;
                while ((newlineIdx = accumulated.IndexOf('\n')) >= 0)
                {
                    string line = accumulated.Substring(0, newlineIdx).Trim('\r', ' ', '\t');
                    accumulated = accumulated.Substring(newlineIdx + 1);
                    sb.Clear();
                    sb.Append(accumulated);

                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        PacketReceived?.Invoke();
                        string resp = ExecuteCommandPayload(line, endpoint);
                        byte[] respBytes = Encoding.UTF8.GetBytes(resp + "\n");
                        await stream.WriteAsync(respBytes, 0, respBytes.Length, ct);
                    }
                }

                int read = await stream.ReadAsync(buffer, 0, buffer.Length, ct);
                if (read <= 0) break;
                sb.Append(Encoding.UTF8.GetString(buffer, 0, read));
            }
        }

        #endregion

        #region Command Parsing & Execution

        public string ExecuteCommandPayload(string payload, string endpoint)
        {
            try
            {
                payload = payload.Trim();
                if (payload.StartsWith("{") && payload.EndsWith("}"))
                {
                    CommandPacket? packet = JsonSerializer.Deserialize<CommandPacket>(payload);
                    if (packet != null && (!string.IsNullOrEmpty(packet.type) || !string.IsNullOrEmpty(packet.action)))
                    {
                        return HandleJsonCommand(packet, endpoint);
                    }
                }
                else
                {
                    // Fallback to plain text tokens: MOVE 10 5, CLICK LEFT, etc.
                    return HandlePlainCommand(payload, endpoint);
                }
            }
            catch (Exception ex)
            {
                return JsonSerializer.Serialize(new { status = "error", message = ex.Message });
            }

            return JsonSerializer.Serialize(new { status = "ok" });
        }

        private string HandleJsonCommand(CommandPacket cmd, string endpoint)
        {
            string type = (!string.IsNullOrEmpty(cmd.type) ? cmd.type : cmd.action)?.ToLowerInvariant() ?? "";

            switch (type)
            {
                case "mouse_move":
                case "trackpad-move":
                    int moveDx = (int)Math.Round(cmd.dx ?? 0);
                    int moveDy = (int)Math.Round(cmd.dy ?? 0);
                    _hardware.MoveMouseRelative(moveDx, moveDy);
                    CommandExecuted?.Invoke(endpoint, $"Move ({moveDx}, {moveDy})");
                    break;

                case "config":
                case "app_config":
                    CommandExecuted?.Invoke(endpoint, $"Config updated (sensitivity={cmd.sensitivity?.ToString("0.00") ?? "-"})");
                    return JsonSerializer.Serialize(new { status = "ok", sensitivity = cmd.sensitivity, autoStart = cmd.autoStart });

                case "mouse_setpos":
                    _hardware.SetMousePosition(cmd.x ?? 0, cmd.y ?? 0);
                    CommandExecuted?.Invoke(endpoint, $"SetPos ({cmd.x}, {cmd.y})");
                    break;

                case "mouse_click":
                case "mouse-click":
                    MouseButton btn = ResolveButton(cmd.button);
                    string clickState = cmd.state?.ToLowerInvariant() ?? "tap";
                    if (clickState == "double")
                        _hardware.MouseDoubleClick(btn);
                    else if (clickState == "down")
                        _hardware.MouseButtonDown(btn);
                    else if (clickState == "up")
                        _hardware.MouseButtonUp(btn);
                    else
                        _hardware.MouseClick(btn);
                    CommandExecuted?.Invoke(endpoint, $"Click {btn} ({clickState})");
                    break;

                case "mouse_dblclick":
                    _hardware.MouseDoubleClick(ResolveButton(cmd.button));
                    CommandExecuted?.Invoke(endpoint, $"DblClick");
                    break;

                case "mouse_down":
                    _hardware.MouseButtonDown(ResolveButton(cmd.button));
                    CommandExecuted?.Invoke(endpoint, $"MouseDown");
                    break;

                case "mouse_up":
                    _hardware.MouseButtonUp(ResolveButton(cmd.button));
                    CommandExecuted?.Invoke(endpoint, $"MouseUp");
                    break;

                case "mouse_scroll":
                case "mouse-scroll":
                    int scrollAmount = cmd.delta ?? (cmd.deltaY.HasValue ? (int)Math.Round(-cmd.deltaY.Value * 1.5) : 0);
                    _hardware.MouseScrollVertical(scrollAmount);
                    break;

                case "mouse_hscroll":
                    _hardware.MouseScrollHorizontal(cmd.delta ?? 0);
                    break;

                case "type_text":
                case "keyboard_input":
                    _hardware.TypeText(cmd.text ?? "");
                    CommandExecuted?.Invoke(endpoint, $"Typed text ({cmd.text?.Length} chars)");
                    break;

                case "key_press":
                    ushort vk = ResolveVirtualKey(cmd.key ?? "");
                    if (vk != 0) _hardware.KeyPress(vk);
                    CommandExecuted?.Invoke(endpoint, $"Key {cmd.key}");
                    break;

                case "hotkey":
                    ExecuteHotkey(cmd.combo ?? "");
                    CommandExecuted?.Invoke(endpoint, $"Hotkey {cmd.combo}");
                    break;

                case "volume_set":
                case "volume-change":
                    if (cmd.mute == true)
                    {
                        _audio.SetMute(true);
                        CommandExecuted?.Invoke(endpoint, "Volume Set Mute");
                    }
                    else
                    {
                        int volTarget = cmd.percent ?? cmd.level ?? 50;
                        _audio.SetMasterVolumePercent(volTarget);
                        if (cmd.mute == false) _audio.SetMute(false);
                        CommandExecuted?.Invoke(endpoint, $"Volume Set {volTarget}%");
                    }
                    return JsonSerializer.Serialize(new { status = "ok", volume = _audio.GetMasterVolumePercent(), mute = _audio.GetMute() });

                case "volume_get":
                    return JsonSerializer.Serialize(new { status = "ok", volume = _audio.GetMasterVolumePercent(), mute = _audio.GetMute() });

                case "volume_mute":
                    if (cmd.mute.HasValue) _audio.SetMute(cmd.mute.Value);
                    else _audio.ToggleMute();
                    CommandExecuted?.Invoke(endpoint, $"Mute: {_audio.GetMute()}");
                    break;

                case "media":
                case "media_control":
                    ExecuteMediaAction(cmd.action ?? "");
                    CommandExecuted?.Invoke(endpoint, $"Media {cmd.action}");
                    break;

                case "lock":
                case "lock_pc":
                    _hardware.LockScreen();
                    CommandExecuted?.Invoke(endpoint, "Screen Locked");
                    return JsonSerializer.Serialize(new { status = "ok", action = "locked" });

                case "shutdown":
                case "power_off":
                    _hardware.ShutdownComputer();
                    CommandExecuted?.Invoke(endpoint, "Power: shutdown");
                    return JsonSerializer.Serialize(new { status = "ok", action = "shutdown" });

                case "restart":
                case "reboot":
                    _hardware.RestartComputer();
                    CommandExecuted?.Invoke(endpoint, "Power: restart");
                    return JsonSerializer.Serialize(new { status = "ok", action = "restart" });

                case "sleep":
                    _hardware.SleepComputer();
                    CommandExecuted?.Invoke(endpoint, "Power: sleep");
                    return JsonSerializer.Serialize(new { status = "ok", action = "sleep" });

                case "toggle_mute":
                case "mute":
                    _audio.ToggleMute();
                    CommandExecuted?.Invoke(endpoint, $"Mute: {_audio.GetMute()}");
                    return JsonSerializer.Serialize(new { status = "ok", mute = _audio.GetMute() });

                case "unlock":
                case "system_unlock":
                    string pinToUse = cmd.pin ?? cmd.token ?? "";
                    bool unlocked = _hardware.UnlockWithPin(pinToUse);
                    CommandExecuted?.Invoke(endpoint, $"Screen Unlock (Result: {unlocked})");
                    return JsonSerializer.Serialize(new { status = unlocked ? "ok" : "fail", action = "unlocked" });

                case "get_apps":
                case "app_list":
                    var (apps, icons) = _hardware.GetTaskManagerProcessesWithIcons();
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
                    return JsonSerializer.Serialize(new
                    {
                        status = "ok",
                        type = "APP_LIST",
                        apps,
                        icons,
                        summary = new
                        {
                            totalCount = apps.Count,
                            appCount,
                            backgroundCount = bgCount,
                            systemCount = sysCount,
                            totalMemoryMb = Math.Round(totalMemMb, 1),
                            totalCpuPercent = Math.Round(Math.Clamp(totalCpuPct, 0.0, 100.0), 1),
                            cpuCount = Environment.ProcessorCount
                        }
                    });

                case "get_wallpaper":
                    string? wpBase64 = _hardware.GetWallpaperBase64();
                    return JsonSerializer.Serialize(new
                    {
                        status = wpBase64 != null ? "ok" : "error",
                        type = "WALLPAPER",
                        wallpaper = wpBase64 ?? ""
                    });

                case "close_app":
                    if (cmd.hwnd.HasValue)
                    {
                        _hardware.CloseWindow((IntPtr)cmd.hwnd.Value);
                        CommandExecuted?.Invoke(endpoint, $"Closed Window Hwnd {cmd.hwnd.Value}");
                    }
                    break;

                case "app_action":
                    string appAct = cmd.action?.ToLowerInvariant() ?? "";
                    if (appAct == "kill" && cmd.pid.HasValue)
                    {
                        try
                        {
                            using var proc = System.Diagnostics.Process.GetProcessById(cmd.pid.Value);
                            string pname = proc.ProcessName;
                            proc.Kill();
                            CommandExecuted?.Invoke(endpoint, $"Killed PID {cmd.pid.Value} ({pname})");
                            return JsonSerializer.Serialize(new { status = "ok", action = "kill", pid = cmd.pid.Value, processName = pname });
                        }
                        catch (Exception ex)
                        {
                            CommandExecuted?.Invoke(endpoint, $"Kill error: {ex.Message}");
                            return JsonSerializer.Serialize(new { status = "error", action = "kill", pid = cmd.pid.Value, message = ex.Message });
                        }
                    }
                    else if (appAct == "focus" && cmd.pid.HasValue)
                    {
                        bool focused = _hardware.FocusProcess(cmd.pid.Value);
                        CommandExecuted?.Invoke(endpoint, focused ? $"Focused PID {cmd.pid.Value}" : $"Focus failed PID {cmd.pid.Value}");
                        return JsonSerializer.Serialize(new { status = focused ? "ok" : "error", action = "focus", pid = cmd.pid.Value, message = focused ? "focused" : "No visible window found" });
                    }
                    else if (appAct == "close" && cmd.pid.HasValue)
                    {
                        bool closed = _hardware.CloseProcessWindow(cmd.pid.Value);
                        CommandExecuted?.Invoke(endpoint, closed ? $"Closed PID {cmd.pid.Value}" : $"Close failed PID {cmd.pid.Value}");
                        return JsonSerializer.Serialize(new { status = closed ? "ok" : "error", action = "close", pid = cmd.pid.Value, message = closed ? "closed" : "No visible window found" });
                    }
                    break;

                case "set_brightness":
                    _hardware.SetBrightness(cmd.level ?? 100);
                    CommandExecuted?.Invoke(endpoint, $"Brightness {cmd.level}%");
                    break;

                case "power":
                case "system_power":
                    string act = cmd.action?.ToLowerInvariant() ?? "";
                    if (act == "sleep") _hardware.SleepComputer();
                    else if (act == "restart") _hardware.RestartComputer();
                    else if (act == "shutdown") _hardware.ShutdownComputer();
                    else if (act == "lock") _hardware.LockScreen();
                    CommandExecuted?.Invoke(endpoint, $"Power: {act}");
                    break;

                case "device_info":
                case "register":
                case "telemetry":
                    CurrentDevice.IsConnected = true;
                    string? incomingName = !string.IsNullOrEmpty(cmd.deviceName) ? cmd.deviceName
                        : !string.IsNullOrEmpty(cmd.mobileName) ? cmd.mobileName
                        : !string.IsNullOrEmpty(cmd.phoneName) ? cmd.phoneName
                        : cmd.name;
                    if (!string.IsNullOrEmpty(incomingName)) CurrentDevice.DeviceName = incomingName;
                    if (!string.IsNullOrEmpty(cmd.model)) CurrentDevice.Model = cmd.model;
                    int? incomingBattery = cmd.battery ?? cmd.batteryPercentage ?? cmd.batteryLevel;
                    if (incomingBattery.HasValue) CurrentDevice.BatteryPercentage = Math.Clamp(incomingBattery.Value, 0, 100);
                    if (cmd.isCharging.HasValue) CurrentDevice.IsCharging = cmd.isCharging.Value;
                    int? incomingWifi = cmd.wifiSignal ?? cmd.wifiLevel;
                    if (incomingWifi.HasValue) CurrentDevice.WifiSignal = NormalizeSignalBars(incomingWifi.Value);
                    int? incomingCell = cmd.cellularSignal ?? cmd.cellLevel ?? cmd.signalStrength ?? cmd.signal;
                    if (incomingCell.HasValue) CurrentDevice.CellularSignal = NormalizeSignalBars(incomingCell.Value);
                    bool? incomingBt = cmd.bluetoothEnabled ?? cmd.bluetooth;
                    if (incomingBt.HasValue) CurrentDevice.BluetoothEnabled = incomingBt.Value;
                    bool? incomingDnd = cmd.doNotDisturb ?? cmd.dnd;
                    if (incomingDnd.HasValue)
                    {
                        CurrentDevice.DoNotDisturb = incomingDnd.Value;
                        _hardware.SetDoNotDisturb(incomingDnd.Value);
                    }
                    bool? incomingMute = cmd.isMuted ?? cmd.muted;
                    if (incomingMute.HasValue) CurrentDevice.IsMuted = incomingMute.Value;
                    string? incomingWallpaper = FirstNonEmpty(cmd.phoneWallpaper, cmd.wallpaper, cmd.wallpaperBase64, cmd.image, cmd.data, cmd.base64);
                    if (!string.IsNullOrEmpty(incomingWallpaper)) CurrentDevice.PhoneWallpaper = incomingWallpaper;

                    CurrentDevice.Endpoint = endpoint;
                    CurrentDevice.LastSeen = DateTime.UtcNow;
                    DeviceStateChanged?.Invoke(CurrentDevice);
                    CommandExecuted?.Invoke(endpoint, $"Registered Device: {CurrentDevice.DeviceName} ({CurrentDevice.BatteryPercentage}%)");
                    return JsonSerializer.Serialize(new { status = "ok", message = "device_registered" });

                case "phone_wallpaper":
                case "wallpaper":
                    string? wp = FirstNonEmpty(cmd.phoneWallpaper, cmd.wallpaper, cmd.wallpaperBase64, cmd.image, cmd.data, cmd.base64);
                    if (!string.IsNullOrEmpty(wp))
                    {
                        CurrentDevice.PhoneWallpaper = wp;
                        CurrentDevice.LastSeen = DateTime.UtcNow;
                        DeviceStateChanged?.Invoke(CurrentDevice);
                    }
                    return JsonSerializer.Serialize(new { status = "ok", message = "phone_wallpaper_updated" });

                case "toggle_dnd":
                case "set_dnd":
                case "dnd":
                    bool targetDnd = cmd.doNotDisturb ?? cmd.dnd ?? !CurrentDevice.DoNotDisturb;
                    CurrentDevice.DoNotDisturb = targetDnd;
                    _hardware.SetDoNotDisturb(targetDnd);
                    DeviceStateChanged?.Invoke(CurrentDevice);
                    CommandExecuted?.Invoke(endpoint, $"DND: {targetDnd}");
                    return JsonSerializer.Serialize(new { status = "ok", doNotDisturb = targetDnd });

                case "toggle_bluetooth":
                case "set_bluetooth":
                case "bluetooth":
                    bool targetBt = cmd.bluetoothEnabled ?? cmd.bluetooth ?? !CurrentDevice.BluetoothEnabled;
                    CurrentDevice.BluetoothEnabled = targetBt;
                    DeviceStateChanged?.Invoke(CurrentDevice);
                    CommandExecuted?.Invoke(endpoint, $"Bluetooth: {targetBt}");
                    return JsonSerializer.Serialize(new { status = "ok", bluetoothEnabled = targetBt });

                case "get_pc_battery":
                case "pc_battery":
                case "get_battery":
                case "battery_status":
                case "laptop_battery":
                case "get_laptop_battery":
                case "get_power_status":
                case "pc_power_status":
                case "power_status":
                case "get_power_details":
                case "pc_power_details":
                case "get_pc_status":
                case "pc_status":
                case "laptop_status":
                case "get_system_status":
                    var pwr = _hardware.GetPcPowerStatus();
                    return JsonSerializer.Serialize(new
                    {
                        status = "ok",
                        type = "PC_POWER_STATUS",
                        isPowerOn = true,
                        hasBattery = pwr.hasBattery,
                        batteryPercentage = pwr.batteryPercentage,
                        isCharging = pwr.isCharging,
                        acOnline = pwr.acOnline,
                        powerStatus = pwr.powerStatus,
                        powerState = pwr.powerState,
                        batteryLifeRemainingSeconds = pwr.batteryLifeRemainingSeconds,
                        doNotDisturb = CurrentDevice.DoNotDisturb || _hardware.GetDoNotDisturb(),
                        timestamp = DateTime.UtcNow.ToString("O")
                    });

                case "battery":
                    int? bat = cmd.battery ?? cmd.batteryPercentage ?? cmd.batteryLevel;
                    if (bat.HasValue) CurrentDevice.BatteryPercentage = Math.Clamp(bat.Value, 0, 100);
                    if (cmd.isCharging.HasValue) CurrentDevice.IsCharging = cmd.isCharging.Value;
                    CurrentDevice.LastSeen = DateTime.UtcNow;
                    DeviceStateChanged?.Invoke(CurrentDevice);
                    CommandExecuted?.Invoke(endpoint, $"Battery update: {CurrentDevice.BatteryPercentage}% (Charging: {CurrentDevice.IsCharging})");
                    return JsonSerializer.Serialize(new { status = "ok", battery = CurrentDevice.BatteryPercentage, isCharging = CurrentDevice.IsCharging });

                case "get_device_status":
                    return JsonSerializer.Serialize(new { 
                        status = "ok", 
                        device = CurrentDevice 
                    });

                case "ping":
                    return JsonSerializer.Serialize(new { status = "pong", time = DateTime.UtcNow.ToString("O") });

                default:
                    return JsonSerializer.Serialize(new { status = "error", message = "unknown_command" });
            }

            return JsonSerializer.Serialize(new { status = "ok" });
        }

        private string HandlePlainCommand(string line, string endpoint)
        {
            string[] parts = line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return "OK";

            string cmd = parts[0].ToUpperInvariant();
            string args = parts.Length > 1 ? parts[1].Trim() : "";

            switch (cmd)
            {
                case "MOVE":
                    var coords = args.Split(' ');
                    if (coords.Length >= 2 && int.TryParse(coords[0], out int dx) && int.TryParse(coords[1], out int dy))
                    {
                        _hardware.MoveMouseRelative(dx, dy);
                    }
                    break;
                case "CLICK":
                    _hardware.MouseClick(ResolveButton(args));
                    break;
                case "TYPE":
                    _hardware.TypeText(args);
                    break;
                case "HOTKEY":
                    ExecuteHotkey(args);
                    break;
                case "LOCK":
                    _hardware.LockScreen();
                    break;
                case "PING":
                    return "PONG";
            }

            return "OK";
        }

        private static string? FirstNonEmpty(params string?[] values)
        {
            foreach (var v in values)
            {
                if (!string.IsNullOrWhiteSpace(v)) return v;
            }
            return null;
        }

        public static int NormalizeSignalBars(int value)
        {
            if (value < 0)
            {
                // RSSI dBm
                if (value >= -60) return 4;
                if (value >= -75) return 3;
                if (value >= -90) return 2;
                if (value >= -105) return 1;
                return 0;
            }
            if (value <= 4) return value;
            if (value <= 100) return Math.Clamp((int)Math.Ceiling(value / 25.0), 1, 4);
            return 4;
        }

        private static MouseButton ResolveButton(string? btn)
        {
            return (btn?.ToUpperInvariant()) switch
            {
                "RIGHT" => MouseButton.Right,
                "MIDDLE" => MouseButton.Middle,
                _ => MouseButton.Left
            };
        }

        private void ExecuteHotkey(string combo)
        {
            var parts = combo.Split('+');
            List<ushort> keys = new();
            foreach (var p in parts)
            {
                ushort vk = ResolveVirtualKey(p.Trim());
                if (vk != 0) keys.Add(vk);
            }
            if (keys.Count > 0)
            {
                _hardware.SendHotkey(keys.ToArray());
            }
        }

        private void ExecuteMediaAction(string action)
        {
            switch (action.ToLowerInvariant())
            {
                case "play_pause": _audio.PlayPause(); break;
                case "next": _audio.NextTrack(); break;
                case "prev": _audio.PreviousTrack(); break;
                case "vol_up": _audio.VolumeUp(); break;
                case "vol_down": _audio.VolumeDown(); break;
                case "mute": _audio.ToggleMute(); break;
            }
        }

        private static ushort ResolveVirtualKey(string keyName)
        {
            return keyName.ToUpperInvariant() switch
            {
                "ENTER" or "RETURN" => 0x0D,
                "ESC" or "ESCAPE" => 0x1B,
                "BACKSPACE" or "BKSP" => 0x08,
                "TAB" => 0x09,
                "SPACE" => 0x20,
                "DELETE" or "DEL" => 0x2E,
                "INSERT" => 0x2D,
                "HOME" => 0x24,
                "END" => 0x23,
                "PAGEUP" => 0x21,
                "PAGEDOWN" => 0x22,
                "UP" => 0x26,
                "DOWN" => 0x28,
                "LEFT" => 0x25,
                "RIGHT" => 0x27,
                "CTRL" or "CONTROL" => 0x11,
                "ALT" => 0x12,
                "SHIFT" => 0x10,
                "WIN" or "WINDOWS" => 0x5B,
                "F1" => 0x70, "F2" => 0x71, "F3" => 0x72, "F4" => 0x73,
                "F5" => 0x74, "F6" => 0x75, "F7" => 0x76, "F8" => 0x77,
                "F9" => 0x78, "F10" => 0x79, "F11" => 0x7A, "F12" => 0x7B,
                _ when keyName.Length == 1 && char.IsLetterOrDigit(keyName[0]) => (ushort)char.ToUpper(keyName[0]),
                _ => 0
            };
        }

        #endregion

        #region UDP Auto-Discovery (Port 8081)

        private void StartUdpDiscovery()
        {
            try
            {
                int discoveryPort = _port + 1; // 8081
                _udpDiscoveryClient = new UdpClient();
                _udpDiscoveryClient.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                _udpDiscoveryClient.EnableBroadcast = true;
                _udpDiscoveryClient.Client.Bind(new IPEndPoint(IPAddress.Any, discoveryPort));

                _udpCts = new CancellationTokenSource();
                Task.Run(() => RunUdpDiscoveryLoopAsync(_udpCts.Token));
                Task.Run(() => RunUdpBeaconLoopAsync(_udpCts.Token));
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[UDP Discovery] Failed to bind port {_port + 1}: {ex.Message}");
            }
        }

        private async Task RunUdpDiscoveryLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && IsRunning)
            {
                try
                {
                    var result = await _udpDiscoveryClient!.ReceiveAsync(ct);
                    string msg = Encoding.UTF8.GetString(result.Buffer);

                    if (msg.Contains("ZPC_DISCOVER", StringComparison.OrdinalIgnoreCase) ||
                        msg.Contains("DISCOVER", StringComparison.OrdinalIgnoreCase))
                    {
                        string localIp = GetBestLocalIPv4Address();
                        string responseStr = $"ZPC_RESPONSE:ws://{localIp}:{_port}";
                        byte[] respBytes = Encoding.UTF8.GetBytes(responseStr);

                        await _udpDiscoveryClient.SendAsync(respBytes, respBytes.Length, result.RemoteEndPoint);
                        System.Diagnostics.Debug.WriteLine($"[UDP Discovery] Responded to {result.RemoteEndPoint} with {responseStr}");
                    }
                }
                catch when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                    if (!IsRunning) break;
                    await Task.Delay(200, ct);
                }
            }
        }

        private async Task RunUdpBeaconLoopAsync(CancellationToken ct)
        {
            int discoveryPort = _port + 1;
            var broadcastEp = new IPEndPoint(IPAddress.Broadcast, discoveryPort);

            while (!ct.IsCancellationRequested && IsRunning)
            {
                try
                {
                    string localIp = GetBestLocalIPv4Address();
                    if (!string.IsNullOrEmpty(localIp) && localIp != "127.0.0.1")
                    {
                        string beaconStr = $"ZPC_RESPONSE:ws://{localIp}:{_port}";
                        byte[] beaconBytes = Encoding.UTF8.GetBytes(beaconStr);
                        await _udpDiscoveryClient!.SendAsync(beaconBytes, beaconBytes.Length, broadcastEp);
                    }
                }
                catch { }

                try
                {
                    await Task.Delay(2500, ct);
                }
                catch when (ct.IsCancellationRequested) { break; }
            }
        }

        public static string GetBestLocalIPv4Address()
        {
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up ||
                        ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                        continue;

                    var ipProps = ni.GetIPProperties();
                    foreach (var addr in ipProps.UnicastAddresses)
                    {
                        if (addr.Address.AddressFamily == AddressFamily.InterNetwork &&
                            !IPAddress.IsLoopback(addr.Address))
                        {
                            string ip = addr.Address.ToString();
                            if (!ip.StartsWith("169.254.")) // Ignore APIPA
                            {
                                return ip;
                            }
                        }
                    }
                }
            }
            catch { }
            return "127.0.0.1";
        }

        #endregion
    }
}
