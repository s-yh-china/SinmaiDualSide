using System.Diagnostics.CodeAnalysis;
using System.IO.MemoryMappedFiles;
using System.Reflection;
using DB;
using HarmonyLib;
using IO;
using Manager;

namespace SinmaiDualSide.Sidecar;

// Lightweight 64-byte shared-memory bridge forwarding native IO4 / Segatools 2P button & touch states
// from Host to Sidecar as a fallback when direct per-side hardware IO (e.g. Maimoller HID) is absent.
// Bitwise-OR merged on Sidecar so direct 2P HID mods remain unaffected and zero-conflict.
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class SidecarInputBridge
{
    private const int MapSize = 64;
    private const int OffActive = 0;
    private const int OffButtons = 4;
    private const int OffTouch = 8;

    private static readonly FieldInfo TpNowField = AccessTools.Field(typeof(InputManager), "TpNow");
    private static readonly FieldInfo TpCounterNowField = AccessTools.Field(typeof(InputManager), "TpCounterNow");

    private static MemoryMappedFile _mmf;
    private static MemoryMappedViewAccessor _view;
    private static int _curButtons;
    private static int _trigButtons;
    private static int _prevButtons;
    private static ulong _prevTouch;

    private static string MapName => $"SinmaiDualSide.IoBridge.{SidecarRole.Port}";

    internal static void InitHost()
    {
        if (_view != null) return;
        try
        {
            _mmf = MemoryMappedFile.CreateOrOpen(MapName, MapSize);
            _view = _mmf.CreateViewAccessor(0, MapSize, MemoryMappedFileAccess.ReadWrite);
            ClearHost();
        }
        catch { /* non-fatal fallback */ }
    }

    internal static void ClearHost()
    {
        if (_view == null) return;
        _view.Write(OffButtons, 0);
        _view.Write(OffTouch, 0UL);
        _view.Write(OffActive, 0);
    }

    internal static void Dispose()
    {
        try { _view?.Dispose(); } catch { /* ignore */ }
        try { _mmf?.Dispose(); } catch { /* ignore */ }
        _view = null;
        _mmf = null;
    }

    internal static void HostCaptureButtons()
    {
        if (_view == null) return;
        if (!DualProcessHost.IsSplit)
        {
            ClearHost();
            return;
        }
        if (!MechaManager.IsInitialized || MechaManager.Jvs == null) return;

        var mask = 0;
        var table = InputManager.InputPlayerTable;
        for (var i = 0; i < 9; i++)
            if (MechaManager.Jvs.GetRawState(table[1, i])) mask |= 1 << i;

        _view.Write(OffButtons, mask);
        _view.Write(OffActive, 1);
    }

    internal static void HostCaptureTouch()
    {
        if (_view == null || !DualProcessHost.IsSplit) return;
        if (TpNowField?.GetValue(null) is not ulong[] tpNow || tpNow.Length < 2) return;
        _view.Write(OffTouch, tpNow[1]);
        _view.Write(OffActive, 1);
    }

    internal static void EnsureSidecarOpen()
    {
        if (_view != null) return;
        try
        {
            _mmf = MemoryMappedFile.OpenExisting(MapName, MemoryMappedFileRights.Read);
            _view = _mmf.CreateViewAccessor(0, MapSize, MemoryMappedFileAccess.Read);
        }
        catch { /* host bridge not ready yet */ }
    }

    internal static void SidecarPumpButtons()
    {
        if (!SidecarSession.IsSessionActive)
        {
            _curButtons = _trigButtons = _prevButtons = 0;
            return;
        }
        EnsureSidecarOpen();
        if (_view == null || _view.ReadInt32(OffActive) == 0)
        {
            _curButtons = _trigButtons = _prevButtons = 0;
            return;
        }
        var mask = _view.ReadInt32(OffButtons);
        _trigButtons = mask & ~_prevButtons;
        _curButtons = mask;
        _prevButtons = mask;
    }

    internal static void SidecarPumpTouch()
    {
        if (!SidecarSession.IsSessionActive)
        {
            _prevTouch = 0;
            return;
        }
        EnsureSidecarOpen();
        if (_view == null || _view.ReadInt32(OffActive) == 0)
        {
            _prevTouch = 0;
            return;
        }
        var touch = _view.ReadUInt64(OffTouch);
        if (touch == 0 && _prevTouch == 0) return;
        _prevTouch = touch;

        if (touch == 0) return;
        if (TpNowField?.GetValue(null) is ulong[] tpNow && tpNow.Length >= 2)
        {
            tpNow[1] |= touch;
            if (TpCounterNowField?.GetValue(null) is uint[] counters && counters.Length >= 2)
                counters[1]++;
        }
    }

    internal static bool IsButtonRaw(JvsButtonID button)
    {
        var idx = MapSeat1Button(button);
        return idx >= 0 && (_curButtons & (1 << idx)) != 0;
    }

    internal static bool IsButtonTrigger(JvsButtonID button)
    {
        var idx = MapSeat1Button(button);
        return idx >= 0 && (_trigButtons & (1 << idx)) != 0;
    }

    private static int MapSeat1Button(JvsButtonID button) => button switch
    {
        JvsButtonID.Button1_2P => 0,
        JvsButtonID.Button2_2P => 1,
        JvsButtonID.Button3_2P => 2,
        JvsButtonID.Button4_2P => 3,
        JvsButtonID.Button5_2P => 4,
        JvsButtonID.Button6_2P => 5,
        JvsButtonID.Button7_2P => 6,
        JvsButtonID.Button8_2P => 7,
        JvsButtonID.Select_2P => 8,
        _ => -1
    };
}