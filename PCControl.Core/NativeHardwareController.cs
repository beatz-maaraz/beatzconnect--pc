using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading;

namespace PCControl.Core
{
    public enum MouseButton
    {
        Left,
        Right,
        Middle
    }

    public record WindowInfo(
        [property: JsonIgnore] IntPtr Handle,
        string Title,
        string ProcessName,
        int ProcessId)
    {
        public long Hwnd => Handle.ToInt64();
    }

    public class TaskProcessInfo
    {
        public int pid { get; set; }
        public string title { get; set; } = string.Empty;
        public string processName { get; set; } = string.Empty;
        public string imageName { get; set; } = string.Empty;
        public long hwnd { get; set; }
        public string category { get; set; } = "background"; // "app" | "background" | "system"
        public bool isBackground { get; set; }
        public double cpuUsage { get; set; }
        public double memoryUsageMb { get; set; }
        public int threads { get; set; }
        public string status { get; set; } = "Running";
    }

    public class NativeHardwareController
    {
        #region Win32 P/Invoke & Constants

        private const int INPUT_MOUSE = 0;
        private const int INPUT_KEYBOARD = 1;

        private const uint MOUSEEVENTF_MOVE = 0x0001;
        private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        private const uint MOUSEEVENTF_LEFTUP = 0x0004;
        private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
        private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
        private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
        private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
        private const uint MOUSEEVENTF_WHEEL = 0x0800;
        private const uint MOUSEEVENTF_HWHEEL = 0x1000;
        private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;

        private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private const uint KEYEVENTF_UNICODE = 0x0004;
        private const uint KEYEVENTF_SCANCODE = 0x0008;

        private const int SM_CXSCREEN = 0;
        private const int SM_CYSCREEN = 1;
        private const int SM_XVIRTUALSCREEN = 76;
        private const int SM_YVIRTUALSCREEN = 77;
        private const int SM_CXVIRTUALSCREEN = 78;
        private const int SM_CYVIRTUALSCREEN = 79;

        private const uint WM_CLOSE = 0x0010;

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HARDWAREINPUT
        {
            public uint uMsg;
            public ushort wParamL;
            public ushort wParamH;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct INPUTUNION
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
            [FieldOffset(0)] public HARDWAREINPUT hi;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public int type;
            public INPUTUNION u;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        private static extern bool SetCursorPos(int X, int Y);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);

        [DllImport("user32.dll")]
        public static extern bool LockWorkStation();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetThreadDesktop(IntPtr hDesktop);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseDesktop(IntPtr hDesktop);

        [DllImport("user32.dll")]
        private static extern uint MapVirtualKey(uint uCode, uint uMapType);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern int GetWindowTextLength(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam, uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

        [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")]
        private static extern IntPtr GetClassLongPtr64(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "GetClassLongW")]
        private static extern uint GetClassLong32(IntPtr hWnd, int nIndex);

        private static IntPtr GetClassLongPtrSafe(IntPtr hWnd, int nIndex) =>
            IntPtr.Size == 8 ? GetClassLongPtr64(hWnd, nIndex) : new IntPtr(GetClassLong32(hWnd, nIndex));

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SHFILEINFO
        {
            public IntPtr hIcon;
            public int iIcon;
            public uint dwAttributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szDisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
            public string szTypeName;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes, ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        private const uint WM_GETICON = 0x007F;
        private const int GCLP_HICON = -14;
        private const int GCLP_HICONSM = -34;
        private const uint SHGFI_ICON = 0x000000100;
        private const uint SHGFI_LARGEICON = 0x000000000;
        private const uint SMTO_ABORTIFHUNG = 0x0002;

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        private const int SW_RESTORE = 9;
        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool QueryFullProcessImageName(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref int lpdwSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("powrprof.dll", SetLastError = true)]
        private static extern bool SetSuspendState(bool hibernate, bool forceCritical, bool disableWakeEvent);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetProcessDpiAwarenessContext(IntPtr dpiContext);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, System.Text.StringBuilder pvParam, uint fWinIni);

        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_POWER_STATUS
        {
            public byte ACLineStatus;
            public byte BatteryFlag;
            public byte BatteryLifePercent;
            public byte SystemStatusFlag;
            public int BatteryLifeTime;
            public int BatteryFullLifeTime;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

        private const uint SPI_GETDESKWALLPAPER = 0x0073;

        private static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = (IntPtr)(-4);

        #endregion

        static NativeHardwareController()
        {
            try
            {
                SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
            }
            catch { }
        }

        #region Mouse Control

        public void MoveMouseRelative(int dx, int dy)
        {
            if (GetCursorPos(out POINT pt))
            {
                int screenX = GetSystemMetrics(SM_XVIRTUALSCREEN);
                int screenY = GetSystemMetrics(SM_YVIRTUALSCREEN);
                int screenW = GetSystemMetrics(SM_CXVIRTUALSCREEN);
                int screenH = GetSystemMetrics(SM_CYVIRTUALSCREEN);

                if (screenW == 0) screenW = GetSystemMetrics(SM_CXSCREEN);
                if (screenH == 0) screenH = GetSystemMetrics(SM_CYSCREEN);

                int targetX = Math.Clamp(pt.X + dx, screenX, screenX + screenW - 1);
                int targetY = Math.Clamp(pt.Y + dy, screenY, screenY + screenH - 1);

                SetCursorPos(targetX, targetY);
            }
            else
            {
                INPUT input = new()
                {
                    type = INPUT_MOUSE,
                    u = new INPUTUNION
                    {
                        mi = new MOUSEINPUT
                        {
                            dx = dx,
                            dy = dy,
                            dwFlags = MOUSEEVENTF_MOVE
                        }
                    }
                };
                SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
            }
        }

        public void SetMousePosition(int x, int y)
        {
            SetCursorPos(x, y);
        }

        public (int X, int Y) GetMousePosition()
        {
            if (GetCursorPos(out POINT pt))
                return (pt.X, pt.Y);
            return (0, 0);
        }

        public (int Width, int Height) GetScreenResolution()
        {
            return (GetSystemMetrics(SM_CXSCREEN), GetSystemMetrics(SM_CYSCREEN));
        }

        public void MouseButtonDown(MouseButton button)
        {
            uint flag = button switch
            {
                MouseButton.Left => MOUSEEVENTF_LEFTDOWN,
                MouseButton.Right => MOUSEEVENTF_RIGHTDOWN,
                MouseButton.Middle => MOUSEEVENTF_MIDDLEDOWN,
                _ => MOUSEEVENTF_LEFTDOWN
            };

            INPUT input = new()
            {
                type = INPUT_MOUSE,
                u = new INPUTUNION { mi = new MOUSEINPUT { dwFlags = flag } }
            };
            SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
        }

        public void MouseButtonUp(MouseButton button)
        {
            uint flag = button switch
            {
                MouseButton.Left => MOUSEEVENTF_LEFTUP,
                MouseButton.Right => MOUSEEVENTF_RIGHTUP,
                MouseButton.Middle => MOUSEEVENTF_MIDDLEUP,
                _ => MOUSEEVENTF_LEFTUP
            };

            INPUT input = new()
            {
                type = INPUT_MOUSE,
                u = new INPUTUNION { mi = new MOUSEINPUT { dwFlags = flag } }
            };
            SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
        }

        public void MouseClick(MouseButton button)
        {
            MouseButtonDown(button);
            Thread.Sleep(15);
            MouseButtonUp(button);
        }

        public void MouseDoubleClick(MouseButton button)
        {
            MouseClick(button);
            Thread.Sleep(80);
            MouseClick(button);
        }

        public void MouseScrollVertical(int delta)
        {
            INPUT input = new()
            {
                type = INPUT_MOUSE,
                u = new INPUTUNION
                {
                    mi = new MOUSEINPUT
                    {
                        dwFlags = MOUSEEVENTF_WHEEL,
                        mouseData = unchecked((uint)delta)
                    }
                }
            };
            SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
        }

        public void MouseScrollHorizontal(int delta)
        {
            INPUT input = new()
            {
                type = INPUT_MOUSE,
                u = new INPUTUNION
                {
                    mi = new MOUSEINPUT
                    {
                        dwFlags = MOUSEEVENTF_HWHEEL,
                        mouseData = unchecked((uint)delta)
                    }
                }
            };
            SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
        }

        #endregion

        #region Keyboard & Typing Control

        public void KeyDown(ushort vkCode)
        {
            uint flags = 0;
            if (IsExtendedKey(vkCode)) flags |= KEYEVENTF_EXTENDEDKEY;

            INPUT input = new()
            {
                type = INPUT_KEYBOARD,
                u = new INPUTUNION
                {
                    ki = new KEYBDINPUT
                    {
                        wVk = vkCode,
                        wScan = (ushort)MapVirtualKey(vkCode, 0),
                        dwFlags = flags
                    }
                }
            };
            SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
        }

        public void KeyUp(ushort vkCode)
        {
            uint flags = KEYEVENTF_KEYUP;
            if (IsExtendedKey(vkCode)) flags |= KEYEVENTF_EXTENDEDKEY;

            INPUT input = new()
            {
                type = INPUT_KEYBOARD,
                u = new INPUTUNION
                {
                    ki = new KEYBDINPUT
                    {
                        wVk = vkCode,
                        wScan = (ushort)MapVirtualKey(vkCode, 0),
                        dwFlags = flags
                    }
                }
            };
            SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
        }

        public void KeyPress(ushort vkCode)
        {
            KeyDown(vkCode);
            Thread.Sleep(15);
            KeyUp(vkCode);
        }

        public void SendHotkey(params ushort[] vkCodes)
        {
            if (vkCodes == null || vkCodes.Length == 0) return;

            foreach (var vk in vkCodes)
            {
                KeyDown(vk);
                Thread.Sleep(5);
            }

            Thread.Sleep(20);

            for (int i = vkCodes.Length - 1; i >= 0; i--)
            {
                KeyUp(vkCodes[i]);
                Thread.Sleep(5);
            }
        }

        public void TypeText(string text)
        {
            if (string.IsNullOrEmpty(text)) return;

            List<INPUT> inputs = new(text.Length * 2);

            foreach (char c in text)
            {
                if (c == '\r') continue;
                if (c == '\n')
                {
                    inputs.Add(CreateKeyInput(0x0D, 0, false));
                    inputs.Add(CreateKeyInput(0x0D, 0, true));
                    continue;
                }
                if (c == '\t')
                {
                    inputs.Add(CreateKeyInput(0x09, 0, false));
                    inputs.Add(CreateKeyInput(0x09, 0, true));
                    continue;
                }

                // Unicode character injection
                inputs.Add(new INPUT
                {
                    type = INPUT_KEYBOARD,
                    u = new INPUTUNION
                    {
                        ki = new KEYBDINPUT
                        {
                            wVk = 0,
                            wScan = c,
                            dwFlags = KEYEVENTF_UNICODE
                        }
                    }
                });

                inputs.Add(new INPUT
                {
                    type = INPUT_KEYBOARD,
                    u = new INPUTUNION
                    {
                        ki = new KEYBDINPUT
                        {
                            wVk = 0,
                            wScan = c,
                            dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP
                        }
                    }
                });
            }

            if (inputs.Count > 0)
            {
                SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<INPUT>());
            }
        }

        private static INPUT CreateKeyInput(ushort vk, ushort scan, bool keyUp)
        {
            uint flags = keyUp ? KEYEVENTF_KEYUP : 0;
            if (IsExtendedKey(vk)) flags |= KEYEVENTF_EXTENDEDKEY;

            return new INPUT
            {
                type = INPUT_KEYBOARD,
                u = new INPUTUNION
                {
                    ki = new KEYBDINPUT
                    {
                        wVk = vk,
                        wScan = scan,
                        dwFlags = flags
                    }
                }
            };
        }

        private static bool IsExtendedKey(ushort vk)
        {
            return vk switch
            {
                0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28 or 0x2D or 0x2E or 0x90 or 0xA3 or 0xA5 => true,
                _ => false
            };
        }

        #endregion

        #region Windows Lock Screen & Pre-Login Unlocking

        public bool LockScreen()
        {
            return LockWorkStation();
        }

        /// <summary>
        /// Secure Pre-Login / Lock Screen Unlock Mechanism
        /// Injects keystrokes directly into the Winlogon desktop session to wake and submit PIN.
        /// </summary>
        public bool UnlockWithPin(string pin)
        {
            try
            {
                // Switch thread desktop to the active input desktop (which on the lock screen is Winlogon)
                IntPtr hDesktop = OpenInputDesktop(0, false, 0x01FF);
                if (hDesktop != IntPtr.Zero)
                {
                    SetThreadDesktop(hDesktop);
                }

                // 1. Wake screen / bring up PIN entry prompt (Space or Enter)
                KeyPress(0x20); // Spacebar
                Thread.Sleep(300);

                // 2. Type PIN digits
                TypeText(pin);
                Thread.Sleep(100);

                // 3. Press Enter to submit
                KeyPress(0x0D); // Enter

                if (hDesktop != IntPtr.Zero)
                {
                    CloseDesktop(hDesktop);
                }

                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[LockScreenManager] Error unlocking: {ex.Message}");
                return false;
            }
        }

        #endregion

        #region Power & System Actions

        public void SleepComputer()
        {
            SetSuspendState(false, true, false);
        }

        public void RestartComputer()
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo
                {
                    FileName = "shutdown",
                    Arguments = "/r /t 0",
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                });
            }
            catch { }
        }

        public void ShutdownComputer()
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo
                {
                    FileName = "shutdown",
                    Arguments = "/s /t 0",
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                });
            }
            catch { }
        }

        public record PcPowerStatus(
            bool hasBattery,
            int batteryPercentage,
            bool isCharging,
            bool acOnline,
            string powerStatus,
            string powerState,
            int batteryLifeRemainingSeconds
        );

        public PcPowerStatus GetPcPowerStatus(string currentPowerState = "ON")
        {
            try
            {
                if (GetSystemPowerStatus(out var sps))
                {
                    bool noBattery = (sps.BatteryFlag & 128) != 0;
                    bool hasBattery = !noBattery && sps.BatteryLifePercent <= 100;
                    int pct = sps.BatteryLifePercent <= 100 ? sps.BatteryLifePercent : 100;
                    bool acOnline = sps.ACLineStatus == 1;
                    bool isCharging = (sps.BatteryFlag & 8) != 0;

                    string statusText;
                    if (!hasBattery)
                        statusText = acOnline ? "AC Power (Desktop)" : "Power Unknown";
                    else if (isCharging)
                        statusText = "Plugged In (Charging)";
                    else if (acOnline)
                        statusText = "Plugged In";
                    else
                        statusText = "On Battery";

                    return new PcPowerStatus(
                        hasBattery,
                        pct,
                        isCharging,
                        acOnline,
                        statusText,
                        currentPowerState,
                        sps.BatteryLifeTime
                    );
                }
            }
            catch { }

            return new PcPowerStatus(false, 100, false, true, "AC Power", currentPowerState, -1);
        }

        public bool GetDoNotDisturb()
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Notifications\Settings", false);
                if (key?.GetValue("NOC_GLOBAL_SETTING_TOASTS_ENABLED") is int val)
                {
                    return val == 0;
                }
            }
            catch { }
            return false;
        }

        public bool SetDoNotDisturb(bool enabled)
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Notifications\Settings");
                key?.SetValue("NOC_GLOBAL_SETTING_TOASTS_ENABLED", enabled ? 0 : 1, Microsoft.Win32.RegistryValueKind.DWord);
                return true;
            }
            catch
            {
                return false;
            }
        }

        #endregion

        #region Active Window & App Management

        private static readonly HashSet<string> _knownSystemProcesses = new(StringComparer.OrdinalIgnoreCase)
        {
            "System", "Idle", "Registry", "Memory Compression", "Secure System",
            "smss", "csrss", "wininit", "services", "lsass", "lsm", "svchost",
            "winlogon", "fontdrvhost", "dwm", "sihost", "taskhostw", "ctfmon",
            "conhost", "dllhost", "RuntimeBroker", "SearchIndexer", "SearchHost",
            "StartMenuExperienceHost", "ShellExperienceHost", "spoolsv",
            "SecurityHealthService", "SecurityHealthSystray", "MsMpEng", "NisSrv",
            "audiodg", "WmiPrvSE", "dasHost", "AggregatorHost", "wlanext",
            "ApplicationFrameHost", "SystemSettings", "UserOOBEBroker", "MoUsoCoreWorker"
        };

        private readonly object _cpuSnapshotLock = new();
        private readonly Dictionary<int, (DateTime Timestamp, TimeSpan TotalCpu)> _lastCpuSnapshots = new();
        private readonly Dictionary<string, string> _friendlyNameCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string?> _iconCacheByPath = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _exePathByProcessName = new(StringComparer.OrdinalIgnoreCase);

        public List<WindowInfo> GetActiveWindows()
        {
            List<WindowInfo> windows = new();

            EnumWindows((hWnd, lParam) =>
            {
                if (!IsWindowVisible(hWnd)) return true;

                int length = GetWindowTextLength(hWnd);
                if (length == 0) return true;

                StringBuilder sb = new(length + 1);
                GetWindowText(hWnd, sb, sb.Capacity);
                string title = sb.ToString();

                if (string.IsNullOrWhiteSpace(title) || title == "Program Manager") return true;

                GetWindowThreadProcessId(hWnd, out uint processId);
                string procName = "Unknown";
                try
                {
                    using Process proc = Process.GetProcessById((int)processId);
                    procName = proc.ProcessName;
                }
                catch { }

                windows.Add(new WindowInfo(hWnd, title, procName, (int)processId));
                return true;
            }, IntPtr.Zero);

            return windows;
        }

        /// <summary>
        /// Enumerates all running Windows Task Manager processes (foreground apps,
        /// background processes, and system processes) with live CPU %, Memory MB,
        /// thread count, and window handles.
        /// </summary>
        public List<TaskProcessInfo> GetTaskManagerProcesses()
        {
            return GetTaskManagerProcessesWithIcons().Processes;
        }

        public (List<TaskProcessInfo> Processes, Dictionary<string, string> Icons) GetTaskManagerProcessesWithIcons()
        {
            var windowByPid = new Dictionary<int, (IntPtr Hwnd, string Title)>();
            foreach (var win in GetActiveWindows())
            {
                if (!windowByPid.ContainsKey(win.ProcessId))
                {
                    windowByPid[win.ProcessId] = (win.Handle, win.Title);
                }
            }

            Process[] allProcs = Process.GetProcesses();
            bool needWarmup = false;
            lock (_cpuSnapshotLock)
            {
                if (_lastCpuSnapshots.Count == 0)
                {
                    DateTime t0 = DateTime.UtcNow;
                    foreach (var p in allProcs)
                    {
                        try
                        {
                            _lastCpuSnapshots[p.Id] = (t0, p.TotalProcessorTime);
                        }
                        catch { }
                    }
                    needWarmup = true;
                }
            }

            if (needWarmup)
            {
                Thread.Sleep(120);
                foreach (var p in allProcs) { try { p.Dispose(); } catch { } }
                allProcs = Process.GetProcesses();
            }

            int cpuCount = Math.Max(1, Environment.ProcessorCount);
            DateTime now = DateTime.UtcNow;
            var nextSnapshots = new Dictionary<int, (DateTime Timestamp, TimeSpan TotalCpu)>(allProcs.Length);
            var results = new List<TaskProcessInfo>(allProcs.Length);
            var icons = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var proc in allProcs)
            {
                try
                {
                    int pid = proc.Id;
                    if (pid == 0) continue; // Idle pseudo-process

                    string procName = proc.ProcessName;
                    double memMb = 0;
                    try { memMb = Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 1); } catch { }

                    int threadCount = 0;
                    try { threadCount = proc.Threads.Count; } catch { }

                    int sessionId = 1;
                    try { sessionId = proc.SessionId; } catch { }

                    double cpuPct = 0.0;
                    try
                    {
                        TimeSpan totalCpu = proc.TotalProcessorTime;
                        nextSnapshots[pid] = (now, totalCpu);

                        lock (_cpuSnapshotLock)
                        {
                            if (_lastCpuSnapshots.TryGetValue(pid, out var prev))
                            {
                                double elapsedMs = (now - prev.Timestamp).TotalMilliseconds;
                                if (elapsedMs > 10)
                                {
                                    double cpuUsedMs = (totalCpu - prev.TotalCpu).TotalMilliseconds;
                                    cpuPct = Math.Clamp((cpuUsedMs / (elapsedMs * cpuCount)) * 100.0, 0.0, 100.0);
                                    cpuPct = Math.Round(cpuPct, 1);
                                }
                            }
                        }
                    }
                    catch { }

                    bool hasWindow = windowByPid.TryGetValue(pid, out var winInfo);
                    long hwndVal = hasWindow ? winInfo.Hwnd.ToInt64() : 0;
                    string winTitle = hasWindow ? winInfo.Title : string.Empty;

                    if (!hasWindow)
                    {
                        try
                        {
                            if (proc.MainWindowHandle != IntPtr.Zero && !string.IsNullOrWhiteSpace(proc.MainWindowTitle))
                            {
                                hasWindow = true;
                                hwndVal = proc.MainWindowHandle.ToInt64();
                                winTitle = proc.MainWindowTitle;
                            }
                        }
                        catch { }
                    }

                    string category;
                    if (hasWindow)
                    {
                        category = "app";
                    }
                    else if (sessionId == 0 || _knownSystemProcesses.Contains(procName))
                    {
                        category = "system";
                    }
                    else
                    {
                        category = "background";
                    }

                    string? exePath = ResolveProcessExePath(pid, procName);
                    string imageName = !string.IsNullOrWhiteSpace(exePath)
                        ? Path.GetFileName(exePath)
                        : (procName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? procName : $"{procName}.exe");

                    string title;
                    if (hasWindow && !string.IsNullOrWhiteSpace(winTitle))
                    {
                        title = winTitle;
                    }
                    else
                    {
                        title = ResolveFriendlyName(proc, procName, exePath);
                    }

                    string? iconB64 = null;
                    if (category != "system" && !icons.TryGetValue(procName, out iconB64))
                    {
                        if (!string.IsNullOrWhiteSpace(exePath))
                        {
                            iconB64 = ResolveIconBase64(exePath);
                        }
                        if (string.IsNullOrEmpty(iconB64) && hwndVal != 0)
                        {
                            iconB64 = ResolveWindowIconBase64(new IntPtr(hwndVal));
                        }
                        if (!string.IsNullOrEmpty(iconB64))
                        {
                            icons[procName] = iconB64;
                        }
                    }

                    string status = "Running";
                    try
                    {
                        if (hasWindow && !proc.Responding) status = "Not Responding";
                    }
                    catch { }

                    results.Add(new TaskProcessInfo
                    {
                        pid = pid,
                        title = title,
                        processName = procName,
                        imageName = imageName,
                        hwnd = hwndVal,
                        category = category,
                        isBackground = category != "app",
                        cpuUsage = cpuPct,
                        memoryUsageMb = memMb,
                        threads = threadCount,
                        status = status
                    });
                }
                catch { }
                finally
                {
                    try { proc.Dispose(); } catch { }
                }
            }

            lock (_cpuSnapshotLock)
            {
                _lastCpuSnapshots.Clear();
                foreach (var kv in nextSnapshots)
                {
                    _lastCpuSnapshots[kv.Key] = kv.Value;
                }
            }

            results.Sort((a, b) =>
            {
                int catOrder(string c) => c == "app" ? 0 : (c == "background" ? 1 : 2);
                int cmp = catOrder(a.category).CompareTo(catOrder(b.category));
                if (cmp != 0) return cmp;
                cmp = b.cpuUsage.CompareTo(a.cpuUsage);
                if (cmp != 0) return cmp;
                return b.memoryUsageMb.CompareTo(a.memoryUsageMb);
            });

            return (results, icons);
        }

        private string? ResolveProcessExePath(int pid, string procName)
        {
            lock (_exePathByProcessName)
            {
                if (_exePathByProcessName.TryGetValue(procName, out var cachedPath))
                    return cachedPath;
            }

            string? path = null;
            IntPtr hProcess = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (hProcess != IntPtr.Zero)
            {
                try
                {
                    var sb = new StringBuilder(1024);
                    int size = sb.Capacity;
                    if (QueryFullProcessImageName(hProcess, 0, sb, ref size) && size > 0)
                    {
                        path = sb.ToString(0, size);
                    }
                }
                finally
                {
                    CloseHandle(hProcess);
                }
            }

            if (!string.IsNullOrWhiteSpace(path))
            {
                lock (_exePathByProcessName)
                {
                    if (_exePathByProcessName.Count > 500) _exePathByProcessName.Clear();
                    _exePathByProcessName[procName] = path;
                }
            }
            return path;
        }

        private static string? IconToBase64Png(Icon? icon)
        {
            if (icon == null) return null;
            using Bitmap rawBmp = icon.ToBitmap();
            using Bitmap scaled = new(32, 32);
            using (Graphics g = Graphics.FromImage(scaled))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.SmoothingMode = SmoothingMode.HighQuality;
                g.Clear(Color.Transparent);
                g.DrawImage(rawBmp, 0, 0, 32, 32);
            }
            using MemoryStream ms = new();
            scaled.Save(ms, ImageFormat.Png);
            return Convert.ToBase64String(ms.ToArray());
        }

        private string? ResolveWindowIconBase64(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero) return null;
            try
            {
                IntPtr hIcon = IntPtr.Zero;
                SendMessageTimeout(hWnd, WM_GETICON, new IntPtr(1), IntPtr.Zero, SMTO_ABORTIFHUNG, 50, out hIcon);
                if (hIcon == IntPtr.Zero)
                    SendMessageTimeout(hWnd, WM_GETICON, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, 50, out hIcon);
                if (hIcon == IntPtr.Zero)
                    hIcon = GetClassLongPtrSafe(hWnd, GCLP_HICON);
                if (hIcon == IntPtr.Zero)
                    hIcon = GetClassLongPtrSafe(hWnd, GCLP_HICONSM);

                if (hIcon != IntPtr.Zero)
                {
                    using var icon = Icon.FromHandle(hIcon);
                    return IconToBase64Png(icon);
                }
            }
            catch { }
            return null;
        }

        private string? ResolveIconBase64(string exePath)
        {
            lock (_iconCacheByPath)
            {
                if (_iconCacheByPath.TryGetValue(exePath, out var cached))
                    return cached;
            }

            string? base64 = null;
            try
            {
                if (File.Exists(exePath))
                {
                    using Icon? icon = Icon.ExtractAssociatedIcon(exePath);
                    base64 = IconToBase64Png(icon);

                    if (string.IsNullOrEmpty(base64))
                    {
                        var shinfo = new SHFILEINFO();
                        if (SHGetFileInfo(exePath, 0, ref shinfo, (uint)Marshal.SizeOf(shinfo), SHGFI_ICON | SHGFI_LARGEICON) != IntPtr.Zero &&
                            shinfo.hIcon != IntPtr.Zero)
                        {
                            try
                            {
                                using var shIcon = Icon.FromHandle(shinfo.hIcon);
                                base64 = IconToBase64Png(shIcon);
                            }
                            finally
                            {
                                DestroyIcon(shinfo.hIcon);
                            }
                        }
                    }
                }
            }
            catch { }

            lock (_iconCacheByPath)
            {
                if (_iconCacheByPath.Count > 500) _iconCacheByPath.Clear();
                _iconCacheByPath[exePath] = base64;
            }
            return base64;
        }

        private string ResolveFriendlyName(Process proc, string procName, string? exePath)
        {
            lock (_friendlyNameCache)
            {
                if (_friendlyNameCache.TryGetValue(procName, out var cached))
                    return cached;
            }

            string friendly = procName;
            try
            {
                string? desc = null;
                if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
                {
                    desc = FileVersionInfo.GetVersionInfo(exePath).FileDescription;
                }
                else
                {
                    desc = proc.MainModule?.FileVersionInfo?.FileDescription;
                }
                if (!string.IsNullOrWhiteSpace(desc))
                {
                    friendly = desc.Trim();
                }
            }
            catch { }

            lock (_friendlyNameCache)
            {
                if (_friendlyNameCache.Count > 500) _friendlyNameCache.Clear();
                _friendlyNameCache[procName] = friendly;
            }
            return friendly;
        }

        public bool FocusProcess(int pid)
        {
            try
            {
                IntPtr targetHwnd = IntPtr.Zero;
                using (var proc = Process.GetProcessById(pid))
                {
                    targetHwnd = proc.MainWindowHandle;
                }

                if (targetHwnd == IntPtr.Zero)
                {
                    foreach (var win in GetActiveWindows())
                    {
                        if (win.ProcessId == pid)
                        {
                            targetHwnd = win.Handle;
                            break;
                        }
                    }
                }

                if (targetHwnd != IntPtr.Zero)
                {
                    if (IsIconic(targetHwnd))
                    {
                        ShowWindow(targetHwnd, SW_RESTORE);
                    }
                    return SetForegroundWindow(targetHwnd);
                }
            }
            catch { }
            return false;
        }

        public bool CloseProcessWindow(int pid)
        {
            try
            {
                IntPtr targetHwnd = IntPtr.Zero;
                using (var proc = Process.GetProcessById(pid))
                {
                    targetHwnd = proc.MainWindowHandle;
                }
                if (targetHwnd == IntPtr.Zero)
                {
                    foreach (var win in GetActiveWindows())
                    {
                        if (win.ProcessId == pid)
                        {
                            targetHwnd = win.Handle;
                            break;
                        }
                    }
                }
                if (targetHwnd != IntPtr.Zero)
                {
                    return CloseWindow(targetHwnd);
                }
            }
            catch { }
            return false;
        }

        public bool CloseWindow(IntPtr hWnd)
        {
            try
            {
                SendMessage(hWnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public bool SetBrightness(int percent)
        {
            try
            {
                percent = Math.Clamp(percent, 0, 100);
                using var searcher = new ManagementObjectSearcher(
                    new ManagementScope("root\\wmi"),
                    new SelectQuery("WmiMonitorBrightnessMethods")
                );

                using var instances = searcher.Get();
                foreach (ManagementObject instance in instances)
                {
                    instance.InvokeMethod("WmiSetBrightness", new object[] { uint.MaxValue, percent });
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        #endregion

        #region Wallpaper Extraction

        /// <summary>
        /// Reads the current desktop wallpaper from %AppData%\Microsoft\Windows\Themes\TranscodedWallpaper
        /// (with SystemParametersInfo SPI_GETDESKWALLPAPER as fallback), resizes to ~640x400,
        /// JPEG-compresses at ~75% quality, and returns the base64 string.
        /// </summary>
        public string? GetWallpaperBase64(int targetWidth = 640, int targetHeight = 400, long jpegQuality = 75L)
        {
            try
            {
                string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                string transcodedPath = System.IO.Path.Combine(appData, "Microsoft", "Windows", "Themes", "TranscodedWallpaper");

                string? sourcePath = null;
                if (System.IO.File.Exists(transcodedPath))
                {
                    sourcePath = transcodedPath;
                }
                else
                {
                    var sb = new System.Text.StringBuilder(260);
                    if (SystemParametersInfo(SPI_GETDESKWALLPAPER, (uint)sb.Capacity, sb, 0))
                    {
                        string fallback = sb.ToString();
                        if (!string.IsNullOrWhiteSpace(fallback) && System.IO.File.Exists(fallback))
                        {
                            sourcePath = fallback;
                        }
                    }
                }

                if (sourcePath == null) return null;

                using var fs = new System.IO.FileStream(sourcePath, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite);
                using var srcImage = System.Drawing.Image.FromStream(fs);

                // Compute aspect-preserving dimensions fitting within targetWidth x targetHeight
                double ratioX = (double)targetWidth / srcImage.Width;
                double ratioY = (double)targetHeight / srcImage.Height;
                double ratio = Math.Min(ratioX, ratioY);
                int newW = Math.Max(1, (int)Math.Round(srcImage.Width * ratio));
                int newH = Math.Max(1, (int)Math.Round(srcImage.Height * ratio));

                using var destBitmap = new System.Drawing.Bitmap(newW, newH);
                using (var g = System.Drawing.Graphics.FromImage(destBitmap))
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
                    g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                    g.CompositingQuality = System.Drawing.Drawing2D.CompositingQuality.HighQuality;
                    g.DrawImage(srcImage, 0, 0, newW, newH);
                }

                var jpegEncoder = Array.Find(
                    System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders(),
                    c => c.FormatID == System.Drawing.Imaging.ImageFormat.Jpeg.Guid);

                using var ms = new System.IO.MemoryStream();
                if (jpegEncoder != null)
                {
                    using var encParams = new System.Drawing.Imaging.EncoderParameters(1);
                    encParams.Param[0] = new System.Drawing.Imaging.EncoderParameter(
                        System.Drawing.Imaging.Encoder.Quality, jpegQuality);
                    destBitmap.Save(ms, jpegEncoder, encParams);
                }
                else
                {
                    destBitmap.Save(ms, System.Drawing.Imaging.ImageFormat.Jpeg);
                }

                return Convert.ToBase64String(ms.ToArray());
            }
            catch
            {
                return null;
            }
        }

        #endregion
    }
}
