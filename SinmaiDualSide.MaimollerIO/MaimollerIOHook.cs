// Derived from AquaMai MaimollerIO (Copyright 2024 MuNET Team, Apache-2.0);
// modified by violetc (2026) for SinmaiDualSide dual-process seat isolation.

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using AMDaemon;
using HarmonyLib;
using IO;
using Main;
using Manager;
using Mecha;
using MelonLoader;
using Process;
using UnityEngine;
using Jvs = IO.Jvs;

namespace SinmaiDualSide.MaimollerIO;

[HarmonyPatch]
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class MaimollerIOHook
{
    private const int PlayerCount = 2;
    private static readonly IMaimollerDevice[] Devices = new IMaimollerDevice[PlayerCount];
    private static bool _initialized;
    private static bool _hasEnteredAdvertise;

    internal static void Initialize()
    {
        if (_initialized) return;
        _initialized = true;

        if (DualSideApi.IsSidecar)
        {
            _hasEnteredAdvertise = true;
            var device2P = new MaimollerDeviceNative(1);
            Devices[1] = device2P;
            device2P.Open();
        }
        else
        {
            for (var player = 0; player < PlayerCount; player++)
            {
                var device = new MaimollerDeviceNative(player);
                Devices[player] = device;
                device.Open();
            }
        }

        DualSideApi.SplitEntered += OnSplitOwnershipChanged;
        DualSideApi.SplitExited += OnSplitExited;
        MelonLogger.Msg(DualSideApi.IsSidecar ? "[MaimollerIO] Enable (Sidecar 2P only)" : "[MaimollerIO] Enable");
    }

    internal static void Shutdown()
    {
        DualSideApi.SplitEntered -= OnSplitOwnershipChanged;
        DualSideApi.SplitExited -= OnSplitExited;
        for (var player = 0; player < PlayerCount; player++)
        {
            var device = Interlocked.Exchange(ref Devices[player], null);
            if (device == null) continue;
            try { device.Close(); }
            catch { /* ignore on shutdown */ }
        }
        MelonLogger.Msg("[MaimollerIO] Shutdown");
    }

    private static void OnSplitExited(DualSideSplitExitReason _) => OnSplitOwnershipChanged();

    private static void OnSplitOwnershipChanged()
    {
        for (var player = 0; player < PlayerCount; player++)
        {
            var device = Devices[player];
            if (device == null) continue;
            device.ClearInputLatch();
            if (IsPlayerEnabled(player)) device.ForceLedRefresh();
        }
    }

    private static bool HasDevice(int playerNo) => playerNo is >= 0 and < PlayerCount && Devices[playerNo] != null;
    private static bool IsPlayerEnabled(int playerNo) => HasDevice(playerNo) && DualSideApi.OwnsSeat(playerNo);
    private static bool IsAnyPlayerEnabled() => IsPlayerEnabled(0) || IsPlayerEnabled(1);

    [HarmonyPrefix]
    [HarmonyPatch(typeof(GameMain), "Update")]
    private static void GameMainUpdatePrefix(bool ____isInitialize)
    {
        if (!____isInitialize) return;
        for (var player = 0; player < PlayerCount; player++)
            if (IsPlayerEnabled(player)) Devices[player].Update();
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(NewTouchPanel), "Start")]
    private static bool NewTouchPanelStartPrefix(uint ____monitorIndex, ref NewTouchPanel.StatusEnum ___Status, ref bool ____isRunning)
    {
        if (!HasDevice((int)____monitorIndex)) return true;
        ___Status = NewTouchPanel.StatusEnum.Drive;
        ____isRunning = true;
        MelonLogger.Msg($"[MaimollerIO] {____monitorIndex + 1}P Touch by Maimoller");
        return false;
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(NewTouchPanel), "Execute")]
    private static bool NewTouchPanelExecutePrefix(uint ____monitorIndex, ref uint ____dataCounter)
    {
        if (!HasDevice((int)____monitorIndex)) return true;
        if (!DualSideApi.OwnsSeat((int)____monitorIndex))
        {
            if (!DualSideApi.IsSidecar)
                InputManager.SetNewTouchPanel(____monitorIndex, 0UL, ++____dataCounter);
            return false;
        }
        InputManager.SetNewTouchPanel(____monitorIndex, Devices[____monitorIndex].GetTouchState(), ++____dataCounter);
        return false;
    }

    [HarmonyPatch]
    private static class JvsSwitchExecutePatch
    {
        private static MethodBase TargetMethod()
        {
            var jvsSwitch = typeof(Jvs).GetNestedType("JvsSwitch", BindingFlags.NonPublic | BindingFlags.Public);
            return jvsSwitch?.GetMethod("Execute", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        }

        private static bool Prefix(
            int ____playerNo,
            InputId ____inputId,
            KeyCode ____subKey,
            SwitchInput ____switchInput,
            bool ____invert,
            ref bool ____isStateOnOld,
            ref bool ____isStateOnOld2,
            ref bool ____isStateOn,
            ref bool ____isTriggerOn,
            ref bool ____isTriggerOff)
        {
            if (!IsAnyPlayerEnabled()) return true;

            ____isStateOnOld2 = ____isStateOnOld;
            ____isStateOnOld = ____isStateOn;

            var flag = false;
            flag |= IsInputPushed(____playerNo, ____inputId);
            flag |= DebugInput.GetKey(____subKey);
            if (!DualSideApi.IsSidecar)
            {
                flag |= ____invert
                    ? !____switchInput.IsOn || ____switchInput.HasOffNow
                    : ____switchInput.IsOn || ____switchInput.HasOnNow;
            }

            if (____isStateOnOld2 && !____isStateOnOld && flag) flag = false;

            ____isStateOn = flag;
            ____isTriggerOn = flag && flag ^ ____isStateOnOld;
            ____isTriggerOff = !flag && flag ^ ____isStateOnOld;
            return false;
        }
    }

    private static bool IsInputPushed(int playerNo, InputId inputId)
    {
        var inputName = inputId?.Value;
        if (string.IsNullOrEmpty(inputName)) return false;

        if (inputName.StartsWith("button_0", StringComparison.Ordinal))
        {
            return int.TryParse(inputName.Substring("button_0".Length), out var buttonIndex)
                   && IsPlayerEnabled(playerNo)
                   && Devices[playerNo].IsButtonPressed(buttonIndex);
        }

        return inputName switch
        {
            "select" => IsPlayerEnabled(playerNo) && Devices[playerNo].IsSystemButtonPressed(MaimollerSystemButton.Select),
            "service" => IsSystemButtonPushed(MaimollerSystemButton.Service),
            "test" => IsSystemButtonPushed(MaimollerSystemButton.Test),
            _ => false
        };
    }

    private static bool IsSystemButtonPushed(MaimollerSystemButton button)
    {
        if (DualSideApi.IsSidecar && button is MaimollerSystemButton.Service or MaimollerSystemButton.Test)
            return false;
        for (var player = 0; player < PlayerCount; player++)
            if (IsPlayerEnabled(player) && Devices[player].IsSystemButtonPressed(button)) return true;
        return false;
    }

    [HarmonyPatch]
    private static class JvsOutputPwmPatch
    {
        private static MethodBase TargetMethod()
        {
            var pwm = typeof(Jvs).GetNestedType("JvsOutputPwm", BindingFlags.NonPublic | BindingFlags.Public);
            return pwm?.GetMethod("Set", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        }

        private static void Prefix(byte index, Color32 color)
        {
            if (IsPlayerEnabled(index)) Devices[index].SetBillboardColor(color);
        }
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(Bd15070_4IF), nameof(Bd15070_4IF.PreExecute))]
    private static void Bd15070PreExecutePostfix(Bd15070_4IF.InitParam ____initParam)
    {
        if (IsPlayerEnabled(____initParam.index)) Devices[____initParam.index].LedPreExecute();
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(Bd15070_4IF), "_setColor")]
    private static void SetColorPrefix(byte ledPos, Color32 color, Bd15070_4IF.InitParam ____initParam)
    {
        if (IsPlayerEnabled(____initParam.index)) Devices[____initParam.index].SetButtonColor(ledPos, color);
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(Bd15070_4IF), "_setColorMulti")]
    private static void SetColorMultiPrefix(Color32 color, Bd15070_4IF.InitParam ____initParam)
    {
        if (IsPlayerEnabled(____initParam.index)) Devices[____initParam.index].SetButtonColor(-1, color);
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(Bd15070_4IF), "_setColorMultiFade")]
    private static void SetColorMultiFadePrefix(Color32 color, byte speed, Bd15070_4IF.InitParam ____initParam)
    {
        if (IsPlayerEnabled(____initParam.index)) Devices[____initParam.index].SetButtonColorFade(-1, color, ByteToMSec(speed));
    }

    [HarmonyPriority(Priority.First)]
    [HarmonyPrefix]
    [HarmonyPatch(typeof(AdvertiseProcess), "OnStart")]
    private static void AdvertiseProcessOnStartPrefix() => _hasEnteredAdvertise = true;

    [HarmonyPrefix]
    [HarmonyPatch(typeof(Bd15070_4IF), "_setColorMultiFet")]
    private static void SetColorMultiFetPrefix(Color32 color, Bd15070_4IF.InitParam ____initParam)
    {
        if (!IsPlayerEnabled(____initParam.index) || !_hasEnteredAdvertise) return;
        var device = Devices[____initParam.index];
        device.SetBodyIntensity(8, color.r);
        device.SetBodyIntensity(9, color.g);
        device.SetBodyIntensity(10, color.b);
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(Bd15070_4IF), "_setColorFet")]
    private static void SetColorFetPrefix(byte ledPos, byte color, Bd15070_4IF.InitParam ____initParam)
    {
        if (IsPlayerEnabled(____initParam.index) && _hasEnteredAdvertise)
            Devices[____initParam.index].SetBodyIntensity(ledPos, color);
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(Bd15070_4IF), "_setLedAllOff")]
    private static void SetLedAllOffPrefix(Bd15070_4IF.InitParam ____initParam)
    {
        if (!IsPlayerEnabled(____initParam.index)) return;
        var device = Devices[____initParam.index];
        device.SetBodyIntensity(-1, _hasEnteredAdvertise ? (byte)0 : byte.MaxValue);
        device.SetButtonColor(-1, new Color32(0, 0, 0, byte.MaxValue));
    }

    private static long ByteToMSec(byte speed) => speed == 0 ? 0L : (long)Math.Round(4095.0 / speed * 8.0);
}