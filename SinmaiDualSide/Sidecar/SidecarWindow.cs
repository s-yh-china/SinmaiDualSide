using System.Runtime.InteropServices;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace SinmaiDualSide.Sidecar;

// Manages Win32 borderless positioning, non-activating topmost overlay, and hide/show transitions for the Sidecar window.
internal static class SidecarWindow
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Rect
    {
        internal int Left, Top, Right, Bottom;
        internal int Width => Right - Left;
        internal int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { internal int X, Y; }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    private const int GwlStyle = -16;
    private const int GwlExStyle = -20;
    private const long WsPopup = 0x80000000L;
    private const long WsCaption = 0x00C00000L;
    private const long WsThickFrame = 0x00040000L;
    private const long WsExToolWindow = 0x00000080L;
    private const long WsExAppWindow = 0x00040000L;
    private const long WsExNoActivate = 0x08000000L;

    private static readonly IntPtr HwndTopMost = new(-1);
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;
    private const uint SwpHideWindow = 0x0080;
    private const uint SwpFrameChanged = 0x0020;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpAsyncWindowPos = 0x4000;

    private static IntPtr _cachedHwnd;

    // Blocks third-party window/resolution mods inside Sidecar from switching fullscreen or resizing the right-half overlay.
    internal static void InstallSidecarGuards(HarmonyLib.Harmony h)
    {
        var skip = new HarmonyMethod(typeof(SidecarWindow), nameof(SkipScreenChange));
        foreach (var m in typeof(Screen).GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
            if (m.Name == nameof(Screen.SetResolution)) h.Patch(m, prefix: skip);
        var setFs = AccessTools.PropertySetter(typeof(Screen), nameof(Screen.fullScreen));
        if (setFs != null) h.Patch(setFs, prefix: skip);
        var setFsMode = AccessTools.PropertySetter(typeof(Screen), nameof(Screen.fullScreenMode));
        if (setFsMode != null) h.Patch(setFsMode, prefix: skip);
    }

    private static bool SkipScreenChange() => false;

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool EnumThreadWindows(uint threadId, EnumWindowsProc cb, IntPtr lParam);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hWnd, out Rect rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr hWnd, ref Point pt);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString { internal ushort Length, MaximumLength; internal IntPtr Buffer; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemHandleEntryEx
    {
        internal IntPtr Object;
        internal IntPtr UniqueProcessId;
        internal IntPtr HandleValue;
        internal uint GrantedAccess;
        internal ushort CreatorBackTraceIndex;
        internal ushort ObjectTypeIndex;
        internal uint HandleAttributes;
        internal uint Reserved;
    }

    [DllImport("ntdll.dll")] private static extern int NtQuerySystemInformation(int infoClass, IntPtr buf, int len, out int retLen);
    [DllImport("ntdll.dll")] private static extern int NtQueryObject(IntPtr handle, int infoClass, IntPtr buf, int len, out int retLen);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr hObject);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool RemoveDirectoryW(string lpPathName);
    [DllImport("kernel32.dll")] private static extern bool SetProcessInformation(IntPtr hProcess, int infoClass, ref ProcessPowerThrottlingState info, int size);

    internal static bool TryRemoveEmptyOrJunctionDir(string path)
    {
        try { return RemoveDirectoryW(path); }
        catch { return false; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessPowerThrottlingState
    {
        internal uint Version;
        internal uint ControlMask;
        internal uint StateMask;
    }

    private const int ProcessPowerThrottling = 4;
    private const uint ProcessPowerThrottlingCurrentVersion = 1;
    private const uint ProcessPowerThrottlingExecutionSpeed = 0x1;
    private const uint ProcessPowerThrottlingIgnoreTimerResolution = 0x4;

    private static bool _ecoDisabled;
    private static System.Diagnostics.ProcessPriorityClass _lastPriority = System.Diagnostics.ProcessPriorityClass.Normal;

    // Disables Windows 11 EcoQoS / background timer throttling so an unfocused/half-screen game process never gets parked on E-cores.
    internal static void DisablePowerThrottling()
    {
        if (_ecoDisabled) return;
        _ecoDisabled = true;
        try
        {
            var state = new ProcessPowerThrottlingState
            {
                Version = ProcessPowerThrottlingCurrentVersion,
                ControlMask = ProcessPowerThrottlingExecutionSpeed | ProcessPowerThrottlingIgnoreTimerResolution,
                StateMask = 0
            };
            SetProcessInformation(System.Diagnostics.Process.GetCurrentProcess().Handle, ProcessPowerThrottling, ref state, Marshal.SizeOf<ProcessPowerThrottlingState>());
        }
        catch { /* older Windows */ }
    }

    // Dynamically boosts the playing process to High priority and yields the non-playing peer to BelowNormal.
    internal static void UpdateSchedulingPriority(bool selfInSong, bool peerInSong)
    {
        DisablePowerThrottling();
        var target = selfInSong
            ? System.Diagnostics.ProcessPriorityClass.High
            : peerInSong
                ? System.Diagnostics.ProcessPriorityClass.BelowNormal
                : System.Diagnostics.ProcessPriorityClass.Normal;
        if (target == _lastPriority) return;
        _lastPriority = target;
        try { System.Diagnostics.Process.GetCurrentProcess().PriorityClass = target; }
        catch { /* ignore */ }
    }

    // Closes this process's own Unity SingleInstanceMutex handle so the Sidecar Sinmai.exe can launch without editing boot.config.
    internal static int ReleaseUnitySingleInstanceMutex()
    {
        var myPid = System.Diagnostics.Process.GetCurrentProcess().Id;
        var closed = 0;
        var size = 1 << 20;
        var buf = Marshal.AllocHGlobal(size);
        var typeBuf = Marshal.AllocHGlobal(4096);
        var nameBuf = Marshal.AllocHGlobal(4096);
        try
        {
            while (NtQuerySystemInformation(64, buf, size, out var ret) == unchecked((int)0xC0000004))
            {
                size = Math.Max(size * 2, ret + 65536);
                buf = Marshal.ReAllocHGlobal(buf, new IntPtr(size));
            }
            var count = Marshal.ReadIntPtr(buf).ToInt64();
            var stride = Marshal.SizeOf(typeof(SystemHandleEntryEx));
            var entryPtr = IntPtr.Add(buf, IntPtr.Size * 2);
            for (long i = 0; i < count; i++)
            {
                var e = (SystemHandleEntryEx)Marshal.PtrToStructure(IntPtr.Add(entryPtr, (int)(i * stride)), typeof(SystemHandleEntryEx));
                if (e.UniqueProcessId.ToInt64() != myPid) continue;
                var h = e.HandleValue;
                if (NtQueryObject(h, 2, typeBuf, 4096, out _) != 0) continue;
                var ts = (UnicodeString)Marshal.PtrToStructure(typeBuf, typeof(UnicodeString));
                var tname = ts.Length > 0 ? Marshal.PtrToStringUni(ts.Buffer, ts.Length / 2) : string.Empty;
                if (tname != "Mutant") continue;
                if (NtQueryObject(h, 1, nameBuf, 4096, out _) != 0) continue;
                var ns = (UnicodeString)Marshal.PtrToStructure(nameBuf, typeof(UnicodeString));
                var nname = ns.Length > 0 ? Marshal.PtrToStringUni(ns.Buffer, ns.Length / 2) : string.Empty;
                if (nname.IndexOf("SingleInstanceMutex", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    if (CloseHandle(h)) closed++;
                }
            }
        }
        catch { /* ignore */ }
        finally
        {
            Marshal.FreeHGlobal(nameBuf);
            Marshal.FreeHGlobal(typeBuf);
            Marshal.FreeHGlobal(buf);
        }
        return closed;
    }

    internal static IntPtr FindOwnUnityWindow()
    {
        if (_cachedHwnd != IntPtr.Zero) return _cachedHwnd;
        IntPtr found = IntPtr.Zero;
        IntPtr fallback = IntPtr.Zero;
        var sb = new StringBuilder(64);
        EnumThreadWindows(GetCurrentThreadId(), (hWnd, _) =>
        {
            sb.Clear();
            GetClassName(hWnd, sb, sb.Capacity);
            var cls = sb.ToString();
            if (cls.StartsWith("Unity", StringComparison.Ordinal))
            {
                found = hWnd;
                return false;
            }
            if (fallback == IntPtr.Zero) fallback = hWnd;
            return true;
        }, IntPtr.Zero);
        _cachedHwnd = found != IntPtr.Zero ? found : fallback;
        return _cachedHwnd;
    }

    internal static bool TryGetClientScreenRect(out Rect screenRect)
    {
        screenRect = default;
        var hWnd = FindOwnUnityWindow();
        if (hWnd == IntPtr.Zero || !GetClientRect(hWnd, out var rc)) return false;
        var pt = new Point { X = rc.Left, Y = rc.Top };
        if (!ClientToScreen(hWnd, ref pt)) return false;
        screenRect = new Rect { Left = pt.X, Top = pt.Y, Right = pt.X + rc.Width, Bottom = pt.Y + rc.Height };
        return screenRect.Width > 0 && screenRect.Height > 0;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        internal int cb;
        internal string lpReserved, lpDesktop, lpTitle;
        internal int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute;
        internal uint dwFlags;
        internal ushort wShowWindow, cbReserved2;
        internal IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        internal IntPtr hProcess, hThread;
        internal int dwProcessId, dwThreadId;
    }

    private const uint StartfUseShowWindow = 0x00000001;
    private const uint StartfUsePosition = 0x00000004;
    private const uint CreateNoWindow = 0x08000000;
    private const ushort SwHide = 0;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string appName, StringBuilder cmdLine, IntPtr procAttr, IntPtr threadAttr,
        bool inheritHandles, uint creationFlags, IntPtr env, string currentDir, ref StartupInfo si, out ProcessInformation pi);

    // Launches Sidecar via Win32 CreateProcessW with STARTF_USESHOWWINDOW=SW_HIDE + off-screen position + CREATE_NO_WINDOW
    // so neither console windows nor initial Unity windows flash on top of Host during boot.
    internal static int SpawnHiddenProcess(string exePath, string arguments, string workDir)
    {
        var si = new StartupInfo
        {
            cb = Marshal.SizeOf<StartupInfo>(),
            dwFlags = StartfUseShowWindow | StartfUsePosition,
            wShowWindow = SwHide,
            dwX = -32000,
            dwY = -32000
        };
        var cmd = new StringBuilder($"\"{exePath}\" {arguments}");
        if (!CreateProcessW(exePath, cmd, IntPtr.Zero, IntPtr.Zero, false, CreateNoWindow, IntPtr.Zero, workDir, ref si, out var pi))
            return -1;
        CloseHandle(pi.hThread);
        CloseHandle(pi.hProcess);
        return pi.dwProcessId;
    }

    internal static void ApplyOverlayStyleTo(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero) return;
        var style = GetWindowLongPtr(hWnd, GwlStyle).ToInt64();
        style = (style & ~(WsCaption | WsThickFrame)) | WsPopup;
        SetWindowLongPtr(hWnd, GwlStyle, new IntPtr(style));

        var exStyle = GetWindowLongPtr(hWnd, GwlExStyle).ToInt64();
        exStyle = (exStyle & ~WsExAppWindow) | WsExToolWindow | WsExNoActivate;
        SetWindowLongPtr(hWnd, GwlExStyle, new IntPtr(exStyle));
        SetWindowPos(hWnd, IntPtr.Zero, 0, 0, 0, 0, SwpFrameChanged | SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate);
    }

    internal static void ApplyOverlayStyle() => ApplyOverlayStyleTo(FindOwnUnityWindow());

    // Keeps the Sidecar's initial Unity/console windows hidden until split activates using non-blocking Win32 calls.
    // Never spams synchronous cross-process SetWindowPos/SWP_FRAMECHANGED on already-hidden windows (which deadlocks Unity boot).
    internal static void HideProcessWindowEarly(int targetPid, Func<bool> stopWhen)
    {
        if (targetPid <= 0) return;
        var t = new Thread(() =>
        {
            var sb = new StringBuilder(64);
            while (!stopWhen())
            {
                EnumWindows((hWnd, _) =>
                {
                    GetWindowThreadProcessId(hWnd, out var pid);
                    if (pid != (uint)targetPid) return true;
                    if (!IsWindowVisible(hWnd)) return true;
                    sb.Clear();
                    GetClassName(hWnd, sb, sb.Capacity);
                    var cls = sb.ToString();
                    if (cls.StartsWith("Unity", StringComparison.Ordinal) || cls == "ConsoleWindowClass")
                    {
                        ShowWindowAsync(hWnd, SwHide);
                        SetWindowPos(hWnd, IntPtr.Zero, -32000, -32000, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpHideWindow | SwpAsyncWindowPos);
                    }
                    return true;
                }, IntPtr.Zero);
                Thread.Sleep(15);
            }
        }) { IsBackground = true, Name = "DualSide.HideSidecarEarly" };
        t.Start();
    }

    // Computes the exact 9:16 screen-space rectangle of RightMonitor inside Host's client area.
    internal static bool TryGetRightMonitorScreenRect(out Rect rightScreenRect)
    {
        rightScreenRect = default;
        if (!TryGetClientScreenRect(out var client)) return false;

        // Host renders 2160x1920 centered at x=0 (RightMonitor occupies [0..1080, -960..+960]).
        const double dualAspect = 2160.0 / 1920.0;
        var clientAspect = (double)client.Width / client.Height;
        int left, top, w, h;
        if (clientAspect >= dualAspect)
        {
            h = client.Height;
            w = (int)Math.Round(h * (1080.0 / 1920.0));
            left = client.Left + client.Width / 2;
            top = client.Top;
        }
        else
        {
            w = client.Width - client.Width / 2;
            h = (int)Math.Round(w * (1920.0 / 1080.0));
            left = client.Left + client.Width / 2;
            top = client.Top + (client.Height - h) / 2;
        }
        if (w <= 0 || h <= 0) return false;
        rightScreenRect = new Rect { Left = left, Top = top, Right = left + w, Bottom = top + h };
        return true;
    }

    internal static void ShowAtExactRect(int x, int y, int w, int h)
    {
        var hWnd = FindOwnUnityWindow();
        if (hWnd == IntPtr.Zero || w <= 0 || h <= 0) return;
        SetWindowPos(hWnd, HwndTopMost, x, y, w, h, SwpNoActivate | SwpShowWindow);
    }

    internal static void Hide()
    {
        var hWnd = FindOwnUnityWindow();
        if (hWnd == IntPtr.Zero) return;
        SetWindowPos(hWnd, IntPtr.Zero, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpHideWindow);
    }
}