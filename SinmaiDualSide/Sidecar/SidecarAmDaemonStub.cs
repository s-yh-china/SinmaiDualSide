using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.Serialization;
using AMDaemon;
using AMDaemon.Allnet;
using HarmonyLib;
using IO;
using MAI2System;
using Manager;
using MelonLoader;
using UnityEngine;
using IoJvs = IO.Jvs;
using SysPath = System.IO.Path;
using Type = System.Type;

namespace SinmaiDualSide.Sidecar;

// Managed-boundary AMDaemon / hardware stub so the Sidecar process boots cleanly without amdaemon.exe or mai2hook.dll.
[SuppressMessage("ReSharper", "InconsistentNaming")]
[SuppressMessage("ReSharper", "RedundantAssignment")]
internal static class SidecarAmDaemonStub
{
    internal sealed class AuthSnapshot
    {
        internal bool IsGood { get; set; }
        internal string GameServerUri = string.Empty;
        internal string GameServerHost = string.Empty;
        internal uint LocationId = 1;
        internal string LocationName = "Sidecar";
        internal int RegionCode = 1;
        internal string CountryCode = "JPN";
        internal string AuthData = string.Empty;
        internal string Keychip = "A63E-01E88888888";
        internal string BoardId = "A63E-01E88888888";
        internal string GameId = "SDEZ";
        internal string OptionMountRootPath;
        internal uint AppVersionRaw = 1u << 16 | 70u << 8 | 0u;
        internal int CreditNow = 24;
        internal int CreditRemain;
        internal int CoinToCredit = 1;
        internal bool CreditFreePlay;
        internal bool IsOnline = true;
    }

    internal static AuthSnapshot AuthState { get; } = new();

    private static readonly bool[] SeqPlaying = new bool[2];
    private static bool _seqTest;
    private static SerialId _cachedKeychip;
    private static SerialId _cachedBoardId;
    private static bool _serialsBuilt;

    private static readonly PropertyInfo AmIsReadyProp = AccessTools.Property(typeof(AmManager), nameof(AmManager.IsReady));
    private static readonly PropertyInfo AmVersionProp = AccessTools.Property(typeof(AmManager), nameof(AmManager.VersionNo));
    private static readonly PropertyInfo AmBackupProp = AccessTools.Property(typeof(AmManager), nameof(AmManager.Backup));
    private static readonly PropertyInfo AmCreditProp = AccessTools.Property(typeof(AmManager), nameof(AmManager.Credit));
    private static readonly PropertyInfo AmAimeProp = AccessTools.Property(typeof(AmManager), nameof(AmManager.AimeReader));
    private static readonly PropertyInfo AmEmoneyProp = AccessTools.Property(typeof(AmManager), nameof(AmManager.Emoney));
    private static readonly PropertyInfo AmAccProp = AccessTools.Property(typeof(AmManager), nameof(AmManager.Accounting));
    private static readonly PropertyInfo AmNetProp = AccessTools.Property(typeof(AmManager), nameof(AmManager.Network));
    private static readonly PropertyInfo AmDelProp = AccessTools.Property(typeof(AmManager), nameof(AmManager.Delivery));
    private static readonly PropertyInfo AmTouchProp = AccessTools.Property(typeof(AmManager), nameof(AmManager.NewTouchPanel));
    private static readonly PropertyInfo AmLanProp = AccessTools.Property(typeof(AmManager), nameof(AmManager.IsLanAvailable));
    private static readonly MethodInfo AmSetNextState = AccessTools.Method(typeof(AmManager), "setNextState", [typeof(AmManager.EState)]);

    private static readonly FieldInfo JvsSwitchPlayerNo = AccessTools.Field(typeof(IoJvs).GetNestedType("JvsSwitch", BindingFlags.NonPublic), "_playerNo");
    private static readonly FieldInfo JvsSwitchInputId = AccessTools.Field(typeof(IoJvs).GetNestedType("JvsSwitch", BindingFlags.NonPublic), "_inputId");
    private static readonly FieldInfo JvsSwitchSubKey = AccessTools.Field(typeof(IoJvs).GetNestedType("JvsSwitch", BindingFlags.NonPublic), "_subKey");
    private static readonly FieldInfo JvsSwitchInvert = AccessTools.Field(typeof(IoJvs).GetNestedType("JvsSwitch", BindingFlags.NonPublic), "_invert");
    private static readonly FieldInfo JvsSwitchOld2 = AccessTools.Field(typeof(IoJvs).GetNestedType("JvsSwitch", BindingFlags.NonPublic), "_isStateOnOld2");
    private static readonly FieldInfo JvsSwitchOld = AccessTools.Field(typeof(IoJvs).GetNestedType("JvsSwitch", BindingFlags.NonPublic), "_isStateOnOld");
    private static readonly FieldInfo JvsSwitchOn = AccessTools.Field(typeof(IoJvs).GetNestedType("JvsSwitch", BindingFlags.NonPublic), "_isStateOn");
    private static readonly FieldInfo JvsSwitchTrigOn = AccessTools.Field(typeof(IoJvs).GetNestedType("JvsSwitch", BindingFlags.NonPublic), "_isTriggerOn");
    private static readonly FieldInfo JvsSwitchTrigOff = AccessTools.Field(typeof(IoJvs).GetNestedType("JvsSwitch", BindingFlags.NonPublic), "_isTriggerOff");
    private static readonly FieldInfo InputIdValueField = AccessTools.Field(typeof(InputId), "<Value>k__BackingField");
    private static readonly FieldInfo TouchMonitorIndexField = AccessTools.Field(typeof(NewTouchPanel), "_monitorIndex");

    internal static void InstallSharedAudioPatch(HarmonyLib.Harmony h)
    {
        var shareMode = AccessTools.Method(typeof(CriAtomUserExtension), nameof(CriAtomUserExtension.SetAudioClientShareMode),
            [typeof(CriAtomUserExtension.AudioClientShareMode)]);
        if (shareMode != null) h.Patch(shareMode, prefix: new HarmonyMethod(typeof(SidecarAmDaemonStub), nameof(ForceSharedShareMode)));

        var bufferTime = AccessTools.Method(typeof(CriAtomUserExtension), nameof(CriAtomUserExtension.SetAudioBufferTime),
            [typeof(ulong)]);
        if (bufferTime != null) h.Patch(bufferTime, prefix: new HarmonyMethod(typeof(SidecarAmDaemonStub), nameof(TuneSharedAudioBufferTime)));
    }

    internal static void Install(HarmonyLib.Harmony h)
    {
        InitDefaultPaths();
        InstallSharedAudioPatch(h);

        // Prevent Sidecar from ever loading amdaemon_api.dll (avoid touching Host's amdaemon client0 shared-memory slot).
        var apiType = typeof(AMDaemon.Core).Assembly.GetType("AMDaemon.Api");
        if (apiType != null)
        {
            var apiCctor = apiType.TypeInitializer;
            if (apiCctor != null) h.Patch(apiCctor, prefix: new HarmonyMethod(typeof(SidecarAmDaemonStub), nameof(SkipVoid)));
        }
        var coreCctor = typeof(AMDaemon.Core).TypeInitializer;
        if (coreCctor != null) h.Patch(coreCctor, prefix: new HarmonyMethod(typeof(SidecarAmDaemonStub), nameof(SkipVoid)));

        // AMDaemon.Core
        PatchGetter(h, typeof(AMDaemon.Core), nameof(AMDaemon.Core.IsReady), nameof(RetTrue));
        PatchGetter(h, typeof(AMDaemon.Core), nameof(AMDaemon.Core.IsExited), nameof(RetFalse));
        PatchGetter(h, typeof(AMDaemon.Core), nameof(AMDaemon.Core.PlayerCount), nameof(RetInt2));
        PatchNoOp(h, typeof(AMDaemon.Core), nameof(AMDaemon.Core.Execute));
        PatchNoOp(h, typeof(AMDaemon.Core), nameof(AMDaemon.Core.Kill), Type.EmptyTypes);
        PatchNoOp(h, typeof(AMDaemon.Core), nameof(AMDaemon.Core.Kill), [typeof(NextProcess)]);
        PatchNoOp(h, typeof(AMDaemon.Core), nameof(AMDaemon.Core.Reboot));

        // AMDaemon.Error
        PatchGetter(h, typeof(Error), nameof(Error.IsOccurred), nameof(RetFalse));
        PatchGetter(h, typeof(Error), nameof(Error.Number), nameof(RetInt0));
        PatchGetter(h, typeof(Error), nameof(Error.Message), nameof(RetEmptyString));
        PatchPrefix(h, typeof(Error), nameof(Error.Set), [typeof(int)], nameof(OnErrorSet));
        PatchPrefix(h, typeof(Error), nameof(Error.Set), [typeof(int), typeof(int)], nameof(OnErrorSet));

        // AMDaemon.Sequence
        PatchPrefix(h, typeof(Sequence), nameof(Sequence.IsPlaying), [typeof(int)], nameof(OnSeqIsPlaying));
        PatchGetter(h, typeof(Sequence), nameof(Sequence.IsTest), nameof(OnSeqIsTest));
        PatchPrefix(h, typeof(Sequence), nameof(Sequence.BeginPlay), [typeof(int)], nameof(OnSeqBeginPlay));
        PatchPrefix(h, typeof(Sequence), nameof(Sequence.EndPlay), [typeof(int)], nameof(OnSeqEndPlay));
        PatchPrefix(h, typeof(Sequence), nameof(Sequence.BeginTest), Type.EmptyTypes, nameof(OnSeqBeginTest));
        PatchPrefix(h, typeof(Sequence), nameof(Sequence.EndTest), Type.EmptyTypes, nameof(OnSeqEndTest));

        // AMDaemon.Network / LanInstall / NetDelivery / Aime / Accounting / EMoney
        PatchGetter(h, typeof(AMDaemon.Network), nameof(AMDaemon.Network.IsLanAvailable), nameof(RetTrue));
        PatchGetter(h, typeof(LanInstall), nameof(LanInstall.IsServer), nameof(RetFalse));
        PatchGetter(h, typeof(LanInstall), nameof(LanInstall.IsExitNeeded), nameof(RetFalse));
        PatchGetter(h, typeof(NetDelivery), nameof(NetDelivery.IsExitNeeded), nameof(RetFalse));
        PatchGetter(h, typeof(Aime), nameof(Aime.IsDBAlive), nameof(RetTrue));
        PatchGetter(h, typeof(Aime), nameof(Aime.UnitCount), nameof(RetInt0));
        PatchGetter(h, typeof(Aime), nameof(Aime.IsFirmUpdating), nameof(RetFalse));
        PatchAllOverloadsNoOp(h, typeof(Aime), nameof(Aime.SendLog));

        PatchGetter(h, typeof(AMDaemon.Allnet.Accounting), nameof(AMDaemon.Allnet.Accounting.IsAvailable), nameof(RetFalse));
        PatchGetter(h, typeof(AMDaemon.Allnet.Accounting), nameof(AMDaemon.Allnet.Accounting.IsReporting), nameof(RetFalse));
        PatchGetter(h, typeof(AMDaemon.Allnet.Accounting), nameof(AMDaemon.Allnet.Accounting.PlayerCount), nameof(RetInt0));

        PatchGetter(h, typeof(AMDaemon.EMoney), nameof(AMDaemon.EMoney.IsAvailable), nameof(RetFalse));
        PatchGetter(h, typeof(AMDaemon.EMoney), nameof(AMDaemon.EMoney.IsServiceAlive), nameof(RetFalse));
        PatchGetter(h, typeof(AMDaemon.EMoney), nameof(AMDaemon.EMoney.IsAuthCompleted), nameof(RetFalse));
        PatchGetter(h, typeof(AMDaemon.EMoney), nameof(AMDaemon.EMoney.IsReporting), nameof(RetFalse));
        PatchPrefix(h, typeof(AMDaemon.EMoney), nameof(AMDaemon.EMoney.AvailableBrandCount), null, nameof(RetInt0));

        // AMDaemon.Allnet.Auth
        PatchGetter(h, typeof(Auth), nameof(Auth.IsAvailable), nameof(RetTrue));
        PatchGetter(h, typeof(Auth), nameof(Auth.IsGood), nameof(GetAuthIsGood));
        PatchGetter(h, typeof(Auth), nameof(Auth.IsDevelop), nameof(RetFalse));
        PatchGetter(h, typeof(Auth), nameof(Auth.AuthTime), nameof(GetAuthTime));
        PatchGetter(h, typeof(Auth), nameof(Auth.GameServerUri), nameof(GetAuthUri));
        PatchGetter(h, typeof(Auth), nameof(Auth.GameServerHost), nameof(GetAuthHost));
        PatchGetter(h, typeof(Auth), nameof(Auth.LocationId), nameof(GetAuthLocId));
        PatchGetter(h, typeof(Auth), nameof(Auth.LocationName), nameof(GetAuthLocName));
        PatchGetter(h, typeof(Auth), nameof(Auth.RegionCode), nameof(GetAuthRegionCode));
        PatchGetter(h, typeof(Auth), nameof(Auth.CountryCode), nameof(GetAuthCountry));
        PatchGetter(h, typeof(Auth), nameof(Auth.AuthData), nameof(GetAuthData));

        // AMDaemon.System & AMDaemon.Version & AMDaemon.AppImage
        PatchGetter(h, typeof(AMDaemon.System), nameof(AMDaemon.System.GameId), nameof(GetSysGameId));
        PatchGetter(h, typeof(AMDaemon.System), nameof(AMDaemon.System.IsDevelop), nameof(RetFalse));
        PatchGetter(h, typeof(AMDaemon.System), nameof(AMDaemon.System.RegionCode), nameof(GetSysRegion));
        PatchGetter(h, typeof(AMDaemon.System), nameof(AMDaemon.System.KeychipId), nameof(GetSysKeychip));
        PatchGetter(h, typeof(AMDaemon.System), nameof(AMDaemon.System.BoardId), nameof(GetSysBoardId));
        PatchGetter(h, typeof(AMDaemon.System), nameof(AMDaemon.System.AppRootPath), nameof(GetSysAppRoot));

        PatchGetter(h, typeof(AMDaemon.Version), nameof(AMDaemon.Version.Major), nameof(GetVersionMajor));
        PatchGetter(h, typeof(AMDaemon.Version), nameof(AMDaemon.Version.Minor), nameof(GetVersionMinor));
        PatchGetter(h, typeof(AMDaemon.Version), nameof(AMDaemon.Version.Patch), nameof(GetVersionPatch));
        PatchPrefix(h, typeof(AMDaemon.Version), nameof(AMDaemon.Version.ToString), [typeof(bool)], nameof(VersionToString));

        PatchGetter(h, typeof(AppImage), nameof(AppImage.CurrentVersion), nameof(GetAppVersion));
        PatchGetter(h, typeof(AppImage), nameof(AppImage.OptionMountRootPath), nameof(GetOptionRoot));
        PatchGetter(h, typeof(AppImage), nameof(AppImage.OptionCount), nameof(RetInt0));

        // Manager.AmManager & sub-managers (bypass native AMDaemon calls completely)
        PatchPrefix(h, typeof(AmManager), "Execute_WaitAmDaemonReady", Type.EmptyTypes, nameof(OnAmManagerWaitReady));
        PatchPrefix(h, typeof(AmManager), "Execute_Run", Type.EmptyTypes, nameof(OnAmManagerRun));
        PatchNoOp(h, typeof(AmManager), nameof(AmManager.Terminate));

        PatchNoOp(h, typeof(Manager.Backup), "Enter_SetupRecords");
        PatchNoOp(h, typeof(Manager.Backup), "Execute_SetupRecords");
        PatchNoOp(h, typeof(Manager.Backup), "Execute_Ready");
        PatchNoOp(h, typeof(BackupBookkeep), nameof(BackupBookkeep.updateCredit));
        PatchNoOp(h, typeof(BackupBookkeep), nameof(BackupBookkeep.updateDaily));

        PatchNoOp(h, typeof(Manager.Credit), nameof(Manager.Credit.Initialize));
        PatchNoOp(h, typeof(Manager.Credit), nameof(Manager.Credit.Execute));
        PatchNoOp(h, typeof(Manager.Credit), nameof(Manager.Credit.Terminate));
        PatchNoOp(h, typeof(Manager.Credit), nameof(Manager.Credit.ClearPaydCost));
        PatchAllOverloadsNoOp(h, typeof(Manager.Credit), nameof(Manager.Credit.SendAimeLog));
        PatchGetter(h, typeof(Manager.Credit), nameof(Manager.Credit.NowCredit), nameof(GetCreditNow));
        PatchGetter(h, typeof(Manager.Credit), nameof(Manager.Credit.Remain), nameof(GetCreditRemain));
        PatchGetter(h, typeof(Manager.Credit), nameof(Manager.Credit.CoinToCredit), nameof(GetCoinToCredit));
        PatchPrefix(h, typeof(Manager.Credit), nameof(Manager.Credit.IsFreePlay), Type.EmptyTypes, nameof(GetCreditFreePlay));
        PatchPrefix(h, typeof(Manager.Credit), nameof(Manager.Credit.IsGameCostEnough), Type.EmptyTypes, nameof(GetGameCostEnough));
        PatchPrefix(h, typeof(Manager.Credit), nameof(Manager.Credit.IsGameCostEnoughFreedom), Type.EmptyTypes, nameof(GetGameCostEnoughFreedom));
        PatchPrefix(h, typeof(Manager.Credit), nameof(Manager.Credit.IsZero), Type.EmptyTypes, nameof(GetCreditIsZero));
        PatchGetter(h, typeof(Manager.Credit), nameof(Manager.Credit.AddableCoin), nameof(RetInt0));
        PatchPrefix(h, typeof(Manager.Credit), nameof(Manager.Credit.GameCostEnoughPlay), Type.EmptyTypes, nameof(RetInt1));
        PatchPrefix(h, typeof(Manager.Credit), nameof(Manager.Credit.GameCostEnoughFreedom), Type.EmptyTypes, nameof(RetInt2));

        PatchNoOp(h, typeof(Manager.EMoney), nameof(Manager.EMoney.Initialize));
        PatchNoOp(h, typeof(Manager.EMoney), nameof(Manager.EMoney.Update));
        PatchNoOp(h, typeof(Manager.Accounting), nameof(Manager.Accounting.initialize));
        PatchNoOp(h, typeof(Manager.Accounting), nameof(Manager.Accounting.execute));
        PatchNoOp(h, typeof(Manager.Accounting), nameof(Manager.Accounting.terminate));
        PatchNoOp(h, typeof(AimeReaderManager), nameof(AimeReaderManager.Initialize));
        PatchNoOp(h, typeof(AimeReaderManager), nameof(AimeReaderManager.Execute));
        PatchNoOp(h, typeof(Manager.Network), nameof(Manager.Network.initialize));
        PatchNoOp(h, typeof(Manager.Network), nameof(Manager.Network.execute));
        PatchNoOp(h, typeof(Manager.Network), nameof(Manager.Network.terminate));
        PatchNoOp(h, typeof(Delivery), nameof(Delivery.initialize));
        PatchNoOp(h, typeof(Delivery), nameof(Delivery.execute));
        PatchNoOp(h, typeof(Delivery), nameof(Delivery.terminate));
        PatchNoOp(h, typeof(OperationManager), nameof(OperationManager.Initialize), [typeof(bool)]);
        PatchNoOp(h, typeof(OperationManager), nameof(OperationManager.Execute));
        PatchNoOp(h, typeof(OperationManager), nameof(OperationManager.Terminate));

        // IO.Jvs nested types (skip AMDaemon.Input / Output / UsbIO P/Invoke, but keep JvsSwitch metadata and run Execute at Priority.Last so external HID mods take precedence)
        var jvsSwitch = typeof(IoJvs).GetNestedType("JvsSwitch", BindingFlags.NonPublic);
        if (jvsSwitch != null)
        {
            var ctor = jvsSwitch.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).FirstOrDefault();
            if (ctor != null) h.Patch(ctor, prefix: new HarmonyMethod(typeof(SidecarAmDaemonStub), nameof(OnJvsSwitchCtor)));
            var exec = AccessTools.Method(jvsSwitch, "Execute", Type.EmptyTypes);
            if (exec != null) h.Patch(exec, prefix: new HarmonyMethod(typeof(SidecarAmDaemonStub), nameof(OnJvsSwitchExecute)) { priority = Priority.Last });
        }

        // Prevent NewTouchPanel from opening Host's COM serial ports if no external HID touch mod overrides it.
        var touchStart = AccessTools.Method(typeof(NewTouchPanel), "Start", Type.EmptyTypes);
        if (touchStart != null) h.Patch(touchStart, prefix: new HarmonyMethod(typeof(SidecarAmDaemonStub), nameof(SkipVoid)) { priority = Priority.Last });
        var touchExec = AccessTools.Method(typeof(NewTouchPanel), nameof(NewTouchPanel.Execute), Type.EmptyTypes);
        if (touchExec != null) h.Patch(touchExec, prefix: new HarmonyMethod(typeof(SidecarAmDaemonStub), nameof(SkipVoid)) { priority = Priority.Last });
        var jvsOut = typeof(IoJvs).GetNestedType("JvsOutput", BindingFlags.NonPublic);
        if (jvsOut != null)
        {
            var ctor = jvsOut.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).FirstOrDefault();
            if (ctor != null) h.Patch(ctor, prefix: new HarmonyMethod(typeof(SidecarAmDaemonStub), nameof(SkipVoid)));
            PatchNoOp(h, jvsOut, "Set", [typeof(bool)]);
        }
        var jvsPwm = typeof(IoJvs).GetNestedType("JvsOutputPwm", BindingFlags.NonPublic);
        if (jvsPwm != null)
        {
            var ctor = jvsPwm.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).FirstOrDefault();
            if (ctor != null) h.Patch(ctor, prefix: new HarmonyMethod(typeof(SidecarAmDaemonStub), nameof(SkipVoid)));
            PatchNoOp(h, jvsPwm, "Set", [typeof(byte), typeof(Color32), typeof(bool)]);
            PatchNoOp(h, jvsPwm, "UpdatePwmFade", Type.EmptyTypes);
        }

        // Prevent PartyLink sockets from binding UDP/TCP ports against Host while keeping managers non-null for Awake.
        PatchNoOp(h, typeof(PartyLink.DeliveryChecker), "destroyManager");
        PatchNoOp(h, typeof(PartyLink.Setting), "destroyManager");
        PatchNoOp(h, typeof(PartyLink.Advertise), "destroyManager");
        PatchNoOp(h, typeof(Manager.Party.Party.Party), "DestroyManager");
        foreach (var tName in new[] { "PartyLink.Setting+Manager", "PartyLink.DeliveryChecker+Manager", "PartyLink.Advertise+Manager", "Manager.Party.Party.Party+Manager" })
        {
            var t = AccessTools.TypeByName(tName);
            if (t == null) continue;
            PatchNoOp(h, t, "initialize");
            PatchNoOp(h, t, "execute");
            PatchNoOp(h, t, "terminate");
            PatchNoOp(h, t, "Execute");
            PatchNoOp(h, t, "Terminate");
            PatchNoOp(h, t, "Start");
        }

        SidecarRole.Log($"SidecarAmDaemonStub installed (optionRoot={AuthState.OptionMountRootPath})");
    }

    private static void InitDefaultPaths()
    {
        if (!string.IsNullOrEmpty(SidecarRole.OptionRootOverride))
        {
            AuthState.OptionMountRootPath = SidecarRole.OptionRootOverride;
            return;
        }
        var pkgRoot = SysPath.GetFullPath(SysPath.Combine(Application.dataPath, ".."));
        var optDir = SysPath.Combine(pkgRoot, "option");
        AuthState.OptionMountRootPath = Directory.Exists(optDir) ? optDir : pkgRoot;
    }

    private const ulong SharedAudioBufferTimeHns = 100000uL; // 10ms, aligns with Windows WASAPI Shared default 10ms engine period

    private static void ForceSharedShareMode(ref CriAtomUserExtension.AudioClientShareMode mode)
    {
        if (mode != CriAtomUserExtension.AudioClientShareMode.Shared)
        {
            mode = CriAtomUserExtension.AudioClientShareMode.Shared;
            if (SidecarRole.IsSidecar) SidecarRole.Log("AudioClientShareMode forced to Shared");
            else MelonLogger.Msg("[DualSide] AudioClientShareMode forced to Shared");
        }
    }

    private static void TuneSharedAudioBufferTime(ref ulong ref_time)
    {
        if (ref_time <= SharedAudioBufferTimeHns) return;
        var prev = ref_time;
        ref_time = SharedAudioBufferTimeHns;
        var msg = $"AudioBufferTime lowered for Shared WASAPI: {prev / 10000}ms -> {ref_time / 10000}ms";
        if (SidecarRole.IsSidecar) SidecarRole.Log(msg);
        else MelonLogger.Msg($"[DualSide] {msg}");
    }

    private static SerialId MakeSerialId(string full)
    {
        var raw = string.IsNullOrEmpty(full) ? "A63E-01E88888888" : full;
        var compact = raw.Replace("-", string.Empty);
        if (compact.Length > 11) compact = compact.Substring(0, 11);
        var boxed = FormatterServices.GetUninitializedObject(typeof(SerialId));
        AccessTools.Field(typeof(SerialId), "<ValueRaw>k__BackingField")?.SetValue(boxed, raw);
        AccessTools.Field(typeof(SerialId), "<ShortValueRaw>k__BackingField")?.SetValue(boxed, compact);
        return (SerialId)boxed;
    }

    private static void EnsureSerials()
    {
        if (_serialsBuilt) return;
        _cachedKeychip = MakeSerialId(AuthState.Keychip);
        _cachedBoardId = MakeSerialId(AuthState.BoardId);
        _serialsBuilt = true;
    }

    private static bool OnAmManagerWaitReady(AmManager __instance)
    {
        var v = AuthState.AppVersionRaw;
        AmVersionProp?.SetValue(__instance, new VersionNo(v >> 16 & 0xFFu, v >> 8 & 0xFFu, v & 0xFFu), null);
        AmBackupProp?.SetValue(__instance, new Manager.Backup(), null);
        AmCreditProp?.SetValue(__instance, new Manager.Credit(), null);
        AmEmoneyProp?.SetValue(__instance, new Manager.EMoney(), null);
        AmAccProp?.SetValue(__instance, new Manager.Accounting(), null);
        AmAimeProp?.SetValue(__instance, new AimeReaderManager(), null);
        AmNetProp?.SetValue(__instance, new Manager.Network(), null);
        AmDelProp?.SetValue(__instance, new Delivery(), null);
        AmLanProp?.SetValue(__instance, true, null);
        var panels = new NewTouchPanel[2];
        for (var i = 0; i < 2; i++)
        {
            panels[i] = new NewTouchPanel();
            TouchMonitorIndexField?.SetValue(panels[i], (uint)i);
        }
        AmTouchProp?.SetValue(__instance, panels, null);
        panels[1].Initialize(1u);
        AmIsReadyProp?.SetValue(__instance, true, null);
        AmSetNextState?.Invoke(__instance, [AmManager.EState.Run]);
        SidecarRole.Log("AmManager ready (stubbed without AMDaemon)");
        return false;
    }

    private static bool OnAmManagerRun(AmManager __instance)
    {
        if (SidecarSession.IsSessionActive)
        {
            var panels = __instance?.NewTouchPanel;
            if (panels is { Length: > 1 }) panels[1]?.Execute();
        }
        return false;
    }

    private static InputId MakeInputId(string value)
    {
        if (value == null) return null;
        var boxed = FormatterServices.GetUninitializedObject(typeof(InputId));
        InputIdValueField?.SetValue(boxed, value);
        return (InputId)boxed;
    }

    private static bool OnJvsSwitchCtor(object __instance, int __0, string __1, KeyCode __2, bool __3)
    {
        JvsSwitchPlayerNo?.SetValue(__instance, __0);
        JvsSwitchInputId?.SetValue(__instance, MakeInputId(__1));
        JvsSwitchSubKey?.SetValue(__instance, __2);
        JvsSwitchInvert?.SetValue(__instance, __3);
        return false;
    }

    private static bool OnJvsSwitchExecute(object __instance, bool __runOriginal)
    {
        if (!__runOriginal) return false;
        var old = (bool)(JvsSwitchOn?.GetValue(__instance) ?? false);
        var old2 = (bool)(JvsSwitchOld?.GetValue(__instance) ?? false);
        JvsSwitchOld2?.SetValue(__instance, old2);
        JvsSwitchOld?.SetValue(__instance, old);
        var key = JvsSwitchSubKey != null ? (KeyCode)JvsSwitchSubKey.GetValue(__instance) : KeyCode.None;
        var flag = key != KeyCode.None && DebugInput.GetKey(key);
        if (old2 && !old && flag) flag = false;
        JvsSwitchOn?.SetValue(__instance, flag);
        JvsSwitchTrigOn?.SetValue(__instance, flag && flag ^ old);
        JvsSwitchTrigOff?.SetValue(__instance, !flag && flag ^ old);
        return false;
    }

    private static bool SkipVoid() => false;
    private static bool RetTrue(ref bool __result) { __result = true; return false; }
    private static bool RetFalse(ref bool __result) { __result = false; return false; }
    private static bool RetInt0(ref int __result) { __result = 0; return false; }
    private static bool RetInt1(ref int __result) { __result = 1; return false; }
    private static bool RetInt2(ref int __result) { __result = 2; return false; }
    private static bool RetEmptyString(ref string __result) { __result = string.Empty; return false; }
    private static bool GetCreditNow(ref int __result) { __result = AuthState.CreditNow; return false; }
    private static bool GetCreditRemain(ref int __result) { __result = AuthState.CreditRemain; return false; }
    private static bool GetCoinToCredit(ref int __result) { __result = Math.Max(1, AuthState.CoinToCredit); return false; }
    private static bool GetCreditFreePlay(ref bool __result) { __result = AuthState.CreditFreePlay; return false; }
    private static bool GetGameCostEnough(ref bool __result) { __result = AuthState.CreditFreePlay || AuthState.CreditNow >= 1; return false; }
    private static bool GetGameCostEnoughFreedom(ref bool __result) { __result = AuthState.CreditFreePlay || AuthState.CreditNow >= 2; return false; }
    private static bool GetCreditIsZero(ref bool __result) { __result = !AuthState.CreditFreePlay && AuthState.CreditNow <= 0 && AuthState.CreditRemain <= 0; return false; }

    private static bool OnErrorSet(int __0, ref bool __result) { SidecarRole.Warn($"Suppressed AMDaemon.Error.Set({__0})"); __result = true; return false; }
    private static bool OnSeqIsPlaying(int __0, ref bool __result) { __result = __0 is 0 or 1 && SeqPlaying[__0]; return false; }
    private static bool OnSeqIsTest(ref bool __result) { __result = _seqTest; return false; }
    private static bool OnSeqBeginPlay(int __0, ref bool __result) { if (__0 is 0 or 1) SeqPlaying[__0] = true; __result = true; return false; }
    private static bool OnSeqEndPlay(int __0, ref bool __result) { if (__0 is 0 or 1) SeqPlaying[__0] = false; __result = true; return false; }
    private static bool OnSeqBeginTest(ref bool __result) { _seqTest = true; __result = true; return false; }
    private static bool OnSeqEndTest(ref bool __result) { _seqTest = false; __result = true; return false; }

    private static bool GetAuthIsGood(ref bool __result) { __result = AuthState.IsGood; return false; }
    private static bool GetAuthTime(ref DateTime __result) { __result = DateTime.Now; return false; }
    private static bool GetAuthUri(ref string __result) { __result = AuthState.GameServerUri; return false; }
    private static bool GetAuthHost(ref string __result) { __result = AuthState.GameServerHost; return false; }
    private static bool GetAuthLocId(ref uint __result) { __result = AuthState.LocationId; return false; }
    private static bool GetAuthLocName(ref string __result) { __result = AuthState.LocationName; return false; }
    private static bool GetAuthRegionCode(ref int __result) { __result = AuthState.RegionCode; return false; }
    private static bool GetAuthCountry(ref string __result) { __result = AuthState.CountryCode; return false; }
    private static bool GetAuthData(ref string __result) { __result = AuthState.AuthData; return false; }

    private static bool GetSysGameId(ref string __result) { __result = AuthState.GameId; return false; }
    private static bool GetSysRegion(ref RegionCode __result) { __result = (RegionCode)AuthState.RegionCode; return false; }
    private static bool GetSysKeychip(ref SerialId __result) { EnsureSerials(); __result = _cachedKeychip; return false; }
    private static bool GetSysBoardId(ref SerialId __result) { EnsureSerials(); __result = _cachedBoardId; return false; }
    private static bool GetSysAppRoot(ref string __result) { __result = SysPath.GetFullPath(SysPath.Combine(Application.dataPath, "..")); return false; }

    private static bool GetVersionMajor(AMDaemon.Version __instance, ref uint __result) { __result = __instance.Value >> 16 & 0xFFu; return false; }
    private static bool GetVersionMinor(AMDaemon.Version __instance, ref uint __result) { __result = __instance.Value >> 8 & 0xFFu; return false; }
    private static bool GetVersionPatch(AMDaemon.Version __instance, ref uint __result) { __result = __instance.Value & 0xFFu; return false; }
    private static bool VersionToString(AMDaemon.Version __instance, bool __0, ref string __result)
    {
        uint maj = __instance.Value >> 16 & 0xFFu, min = __instance.Value >> 8 & 0xFFu, pat = __instance.Value & 0xFFu;
        __result = __0 ? $"{maj}.{min:00}" : $"{maj}.{min:00}.{pat:00}";
        return false;
    }

    private static bool GetAppVersion(ref AMDaemon.Version __result)
    {
        var boxed = FormatterServices.GetUninitializedObject(typeof(AMDaemon.Version));
        AccessTools.Field(typeof(AMDaemon.Version), "<Value>k__BackingField")?.SetValue(boxed, AuthState.AppVersionRaw);
        __result = (AMDaemon.Version)boxed;
        return false;
    }

    private static bool GetOptionRoot(ref string __result) { __result = AuthState.OptionMountRootPath ?? string.Empty; return false; }

    private static void PatchGetter(HarmonyLib.Harmony h, Type type, string propName, string hookName)
    {
        var m = AccessTools.PropertyGetter(type, propName);
        if (m != null) h.Patch(m, prefix: new HarmonyMethod(typeof(SidecarAmDaemonStub), hookName));
    }

    private static void PatchPrefix(HarmonyLib.Harmony h, Type type, string methodName, Type[] args, string hookName)
    {
        var m = args != null ? AccessTools.Method(type, methodName, args) : AccessTools.Method(type, methodName);
        if (m != null) h.Patch(m, prefix: new HarmonyMethod(typeof(SidecarAmDaemonStub), hookName));
    }

    private static void PatchNoOp(HarmonyLib.Harmony h, Type type, string methodName, Type[] args = null)
    {
        var m = args != null ? AccessTools.Method(type, methodName, args) : AccessTools.Method(type, methodName);
        if (m != null) h.Patch(m, prefix: new HarmonyMethod(typeof(SidecarAmDaemonStub), nameof(SkipVoid)));
    }

    private static void PatchAllOverloadsNoOp(HarmonyLib.Harmony h, Type type, string methodName)
    {
        foreach (var m in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            if (m.Name == methodName && !m.IsAbstract)
                h.Patch(m, prefix: new HarmonyMethod(typeof(SidecarAmDaemonStub), nameof(SkipVoid)));
    }
}