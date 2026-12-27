using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using HarmonyLib;
using IO;
using Manager;
using Mecha;
using SinmaiDualSide.Sidecar;
using Type = System.Type;

namespace SinmaiDualSide.Core;

// Masks 2P input rows and blocks 2P LED/lamp writes on Host while split in dual-process mode.
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class SideInput
{
    private sealed class Rows
    {
        private readonly Array _table;
        private readonly int _row, _frames;
        private readonly byte[] _kept, _idle;

        internal Rows(Array table, long idle = 0)
        {
            _table = table;
            _frames = table.Rank == 3 ? table.GetLength(0) : 1;
            if (table.GetLength(table.Rank == 3 ? 1 : 0) != 2) throw new NotSupportedException("input table without two players");
            _row = Buffer.ByteLength(table) / _frames / 2;
            _kept = new byte[_row * _frames];
            _idle = new byte[_row * _frames];
            if (idle != 0)
                for (var at = 0; at < _idle.Length; at += 8) Buffer.BlockCopy(BitConverter.GetBytes(idle), 0, _idle, at, 8);
        }

        internal void ClearPlayer(int player)
        {
            for (var f = 0; f < _frames; f++)
                Buffer.BlockCopy(_idle, f * _row, _table, (f * 2 + player) * _row, _row);
        }
    }

    private const long NoRepeat = 4294967295L;
    private static Rows[] _rows;
    private static List<int>[][] _lists;
    private static bool _maskSeat1;

    internal static void Install(HarmonyLib.Harmony h)
    {
        var rows = new List<Rows>();
        foreach (var name in new[]
        {
            "PlayerButtonPush", "PlayerButtonDown", "GameButtonPush", "GameButtonDown", "GamePanelPush", "GamePanelDown",
            "PlayerButtonPushTime", "PlayerTouchPanelPushTime", "AnyButtonDown", "AnyButtonPush", "AnyTouchPanelDown", "AnyTouchPanelPush"
        })
            rows.Add(new Rows(Table<Array>(name)));
        foreach (var name in new[] { "PlayerButtonRepeatTime", "PlayerTouchPanelRepeatTime" })
            rows.Add(new Rows(Table<Array>(name), NoRepeat));
        _lists = [Table<List<int>[]>("DownButtonList"), Table<List<int>[]>("PushButtonList")];

        h.Patch(Need(typeof(InputManager), "UpdateAmInput"),
            prefix: new HarmonyMethod(typeof(SideInput), nameof(CaptureSeat1Buttons)),
            postfix: new HarmonyMethod(typeof(SideInput), nameof(ClearMaskedRows)));
        h.Patch(Need(typeof(InputManager), "UpdateTouchPanel"),
            prefix: new HarmonyMethod(typeof(SideInput), nameof(CaptureSeat1Touch)),
            postfix: new HarmonyMethod(typeof(SideInput), nameof(ClearMaskedRows)));

        var log = AccessTools.TypeByName("IO.TouchPanel.GameInputLog") ?? throw new TypeLoadException("GameInputLog");
        foreach (var name in new[] { "StateOn", "TriggerOn" })
            h.Patch(Need(log, name), prefix: new HarmonyMethod(typeof(SideInput), nameof(OwnPanel)));
        var slide = AccessTools.TypeByName("IO.TouchPanelSlideAssist") ?? throw new TypeLoadException("TouchPanelSlideAssist");
        foreach (var name in new[] { "IsMoveLr", "IsMoveRl" })
            h.Patch(Need(slide, name), prefix: new HarmonyMethod(typeof(SideInput), nameof(OwnSlide)));

        foreach (var name in new[]
        {
            "SetColor", "SetColorFet", "SetColorMultiFet", "SetColorFetAutoFade", "SetColorMulti", "SetColorMultiFade",
            "SetColorMultiAutoFade", "SetColorSwitch", "ButtonLedReset", "SetColorButton", "SetColorButtonPressed", "SetColorUpdate", "SetLedAllOff"
        })
            h.Patch(Need(typeof(Bd15070_4IF), name), prefix: new HarmonyMethod(typeof(SideInput), nameof(OwnBoard)));
        foreach (var name in new[] { "SetPwmOutput", "SetPwmAutoFade" })
            h.Patch(Need(typeof(Jvs), name), prefix: new HarmonyMethod(typeof(SideInput), nameof(OwnLamp)));
        _rows = [.. rows];
        return;

        T Table<T>(string name) where T : class =>
            AccessTools.Field(typeof(InputManager), name)?.GetValue(null) as T ?? throw new MissingFieldException("InputManager", name);
    }

    private static MethodInfo Need(Type type, string name) =>
        AccessTools.Method(type, name) ?? throw new MissingMethodException(type.Name, name);

    internal static void SetMaskSeat1(bool mask)
    {
        _maskSeat1 = mask;
        if (mask) ClearMaskedRows();
        else SidecarInputBridge.ClearHost();
    }

    private static void CaptureSeat1Buttons()
    {
        if (_maskSeat1) SidecarInputBridge.HostCaptureButtons();
    }

    private static void CaptureSeat1Touch()
    {
        if (_maskSeat1) SidecarInputBridge.HostCaptureTouch();
    }

    private static void ClearMaskedRows()
    {
        if (!_maskSeat1 || _rows == null) return;
        foreach (var rows in _rows) rows.ClearPlayer(1);
        for (var i = 0; i < _lists.Length; i++) _lists[i][1]?.Clear();
    }

    private static bool Foreign(int player) => _maskSeat1 && DualProcessHost.IsSplit && player == 1;
    private static bool OwnPanel(uint side, ref bool __result) { if (!Foreign((int)side)) return true; __result = false; return false; }
    private static bool OwnSlide(uint playerID, ref bool __result) { if (!Foreign((int)playerID)) return true; __result = false; return false; }
    private static bool OwnBoard(Bd15070_4IF.InitParam ____initParam) => !Foreign(____initParam.index);
    private static bool OwnLamp(byte index) => !Foreign(index);
}