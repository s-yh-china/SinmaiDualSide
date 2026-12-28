using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using HarmonyLib;
using MAI2.Util;
using Manager;
using MelonLoader;
using Monitor.Entry;
using Net;
using Process;
using Process.Entry;
using SinmaiDualSide.Core;
using Type = System.Type;

namespace SinmaiDualSide.Sidecar;

// Enforces single-side Advertise/Entry isolation while split and blocks logging in the same non-guest Aime account on both sides.
[SuppressMessage("ReSharper", "InconsistentNaming")]
[SuppressMessage("ReSharper", "RedundantAssignment")]
internal static class EntrySplitGuard
{
    private static readonly FieldInfo EntryIsTimeUpField = AccessTools.Field(typeof(EntryProcess), "isTimeUp");
    private static readonly FieldInfo EntryMonitorsField = AccessTools.Field(typeof(EntryProcess), "_monitors");
    private static readonly PropertyInfo TryAimeModeProp = AccessTools.Property(typeof(TryAime), "Mode");
    private static readonly FieldInfo TryAimeTimeSuspendField = AccessTools.Field(typeof(TryAime), "_onTimeSuspend");
    private static readonly MethodInfo TryAimeDispErrorMethod = AccessTools.Method(typeof(TryAime), "DispAimeError", [typeof(int)]);
    private static readonly object TryAimeModeGetResult = TryAimeModeProp != null ? Enum.Parse(TryAimeModeProp.PropertyType, "GetResult") : null;
    private static readonly object TryAimeModeNextError = TryAimeModeProp != null ? Enum.Parse(TryAimeModeProp.PropertyType, "NextError") : null;

    internal static void Install(HarmonyLib.Harmony h)
    {
        var decide = AccessTools.Method(typeof(EntryMonitor), nameof(EntryMonitor.DecideEntry), Type.EmptyTypes);
        if (decide != null)
            h.Patch(decide, postfix: new HarmonyMethod(typeof(EntrySplitGuard), nameof(OnEntryDecide)));

        var respProp = AccessTools.PropertyGetter(typeof(EntryMonitor), nameof(EntryMonitor.InputResponse));
        if (respProp != null)
            h.Patch(respProp, prefix: new HarmonyMethod(typeof(EntrySplitGuard), nameof(FilterEntryMonitorResponse)));

        var gotoEntry = AccessTools.Method(typeof(AdvertiseProcess), nameof(AdvertiseProcess.IsGotoEntry), Type.EmptyTypes);
        if (gotoEntry != null)
            h.Patch(gotoEntry, prefix: new HarmonyMethod(typeof(EntrySplitGuard), nameof(FilterAdvertiseGotoEntry)));

        var tryAimeExec = AccessTools.Method(typeof(TryAime), nameof(TryAime.Execute), Type.EmptyTypes);
        if (tryAimeExec != null)
            h.Patch(tryAimeExec, prefix: new HarmonyMethod(typeof(EntrySplitGuard), nameof(BlockDuplicatePeerAime)));
    }

    internal static ulong GetLocalActiveUserId(ProcessDataContainer box, int seat)
    {
        var ud = Singleton<UserDataManager>.Instance?.GetUserData(seat);
        if (ud is { IsEntry: true, Detail: not null })
        {
            var uid = ud.Detail.UserID;
            if (uid != 0 && !UserID.IsGuest(uid)) return uid;
        }
        if (box?.processManager == null || EntryMonitorsField == null) return 0UL;
        foreach (var ctrl in GameHandles.ProcessList(box.processManager))
        {
            if (ctrl.State == ProcessManager.ProcessState.Released || ctrl.Process is not EntryProcess ep) continue;
            if (EntryMonitorsField.GetValue(ep) is not List<EntryMonitor> mons || seat >= mons.Count) continue;
            var mon = mons[seat];
            if (mon is { IsDecide: true } && mon.UserId != 0 && !UserID.IsGuest(mon.UserId))
                return mon.UserId;
        }
        return 0UL;
    }

    internal static bool IsDuplicatePeerUser(int localSeat, SideSnapshot.HeartbeatPayload peer)
    {
        if (peer == null || peer.ActiveUserId == 0 || UserID.IsGuest(peer.ActiveUserId)) return false;
        var box = SidecarRole.IsSidecar ? SidecarBootstrap.Container : DualProcessHost.HostBox;
        var localId = GetLocalActiveUserId(box, localSeat);
        return localId != 0 && localId == peer.ActiveUserId;
    }

    private static bool IsActive() =>
        SidecarRole.IsSidecar ? SidecarSession.IsSessionActive : DualProcessHost.IsSplit;

    // Prevent the other side's buttons from triggering Advertise -> Entry while split.
    private static bool FilterAdvertiseGotoEntry(ref bool __result)
    {
        if (!IsActive()) return true;
        var seat = SidecarRole.IsSidecar ? 1 : 0;
        var op = Singleton<OperationManager>.Instance;
        if (op == null || op.IsLoginDisable())
        {
            __result = false;
            return false;
        }
        var selectBtn = op.IsCoinAcceptable() && (InputManager.GetButtonDown(seat, InputManager.ButtonSetting.Select)
            || InputManager.GetButtonLongPush(seat, InputManager.ButtonSetting.Select, 500L));
        var am = SingletonStateMachine<AmManager, AmManager.EState>.Instance;
        var credit = am?.Credit;
        var reader = am?.AimeReader;
        var aimeTrigger = reader != null && reader.AnyRead() && (SidecarRole.IsSidecar || !SidecarServiceProxy.HostOwnsProxyAime);
        __result = credit != null && credit.IsGameCostEnough() && InputManager.IsButtonDown(seat)
            || credit != null && credit.IsAddCoinNow()
            || aimeTrigger
            || selectBtn;
        return false;
    }

    private static bool FilterEntryMonitorResponse(EntryMonitor __instance, ref EntryMonitor.Response __result)
    {
        if (!IsActive() || __instance == null) return true;
        if (DualSideApi.OwnsSeat(__instance.MonitorIndex)) return true;
        __result = EntryMonitor.Response.None;
        return false;
    }

    private static void OnEntryDecide(EntryMonitor __instance)
    {
        if (!IsActive() || __instance == null) return;
        if (!DualSideApi.OwnsSeat(__instance.MonitorIndex)) return;

        var box = SidecarRole.IsSidecar ? SidecarBootstrap.Container : DualProcessHost.HostBox;
        if (box?.processManager == null || EntryIsTimeUpField == null) return;
        foreach (var ctrl in GameHandles.ProcessList(box.processManager))
        {
            if (ctrl.State != ProcessManager.ProcessState.Released && ctrl.Process is EntryProcess ep)
            {
                EntryIsTimeUpField.SetValue(ep, true);
                break;
            }
        }
        if (SidecarRole.IsSidecar) SidecarSession.SendHeartbeatNow();
        else DualProcessHost.SendHeartbeatNow();
    }

    // Reuses native ErrorAimeOverlap (512) even when a server disables multi-login lock.
    private static bool BlockDuplicatePeerAime(TryAime __instance)
    {
        if (!IsActive() || __instance == null || __instance.IsFinish) return true;
        if (TryAimeModeProp == null || TryAimeModeGetResult == null || TryAimeModeNextError == null) return true;
        if (!Equals(TryAimeModeProp.GetValue(__instance, null), TryAimeModeGetResult)) return true;

        var reader = SingletonStateMachine<AmManager, AmManager.EState>.Instance?.AimeReader;
        if (reader == null || reader.GetResult() != AimeReaderManager.Result.Done) return true;

        var peerId = SidecarRole.IsSidecar ? SidecarSession.PeerState?.ActiveUserId ?? 0UL : DualProcessHost.PeerState?.ActiveUserId ?? 0UL;
        if (peerId == 0 || UserID.IsGuest(peerId)) return true;

        var scanned = UserID.ToUserID(reader.GetAimeId().Value);
        if (scanned == 0 || UserID.IsGuest(scanned) || scanned != peerId) return true;

        (TryAimeTimeSuspendField?.GetValue(__instance) as Action<bool>)?.Invoke(false);
        TryAimeDispErrorMethod?.Invoke(__instance, [512]);
        TryAimeModeProp.SetValue(__instance, TryAimeModeNextError, null);

        var msg = $"[DualSide] Blocked duplicate Aime login (userId={scanned} already active on peer side)";
        if (SidecarRole.IsSidecar) SidecarRole.Warn(msg);
        else MelonLogger.Warning(msg);
        return false;
    }
}