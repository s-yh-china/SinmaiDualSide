using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text;
using AMDaemon;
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

// Proxies AMDaemon Aime card reading and Credit payment from Host to Sidecar so 2P can run full standalone
// Advertise -> Entry -> Login inside Sidecar without touching native AMDaemon, and locks EntryProcess to the owned side while split.
[SuppressMessage("ReSharper", "InconsistentNaming")]
[SuppressMessage("ReSharper", "RedundantAssignment")]
internal static class SidecarServiceProxy
{
    private static readonly FieldInfo AimeIdValueField = AccessTools.Field(typeof(AimeId), "<Value>k__BackingField");
    private static readonly FieldInfo EntryIsTimeUpField = AccessTools.Field(typeof(EntryProcess), "isTimeUp");
    private static readonly FieldInfo EntryMonitorsField = AccessTools.Field(typeof(EntryProcess), "_monitors");
    private static readonly PropertyInfo TryAimeModeProp = AccessTools.Property(typeof(TryAime), "Mode");
    private static readonly FieldInfo TryAimeTimeSuspendField = AccessTools.Field(typeof(TryAime), "_onTimeSuspend");
    private static readonly MethodInfo TryAimeDispErrorMethod = AccessTools.Method(typeof(TryAime), "DispAimeError", [typeof(int)]);
    private static readonly object TryAimeModeGetResult = TryAimeModeProp != null ? Enum.Parse(TryAimeModeProp.PropertyType, "GetResult") : null;
    private static readonly object TryAimeModeNextError = TryAimeModeProp != null ? Enum.Parse(TryAimeModeProp.PropertyType, "NextError") : null;
    private static readonly FieldInfo CreditAddCoinNowField = AccessTools.Field(typeof(Manager.Credit), "_addCoinNow");
    private static readonly FieldInfo CreditPrevCreditField = AccessTools.Field(typeof(Manager.Credit), "_prevCredit");

    // ---- Host-side Aime proxy state ----
    private static bool _hostWantSidecarAime;
    private static bool _hostWantDispQr;
    private static bool _hostOwnsProxyAime;
    private static int _lastSentResult = -1;
    private static int _lastSentError = -1;
    private static uint _lastSentAimeId;
    private static string _lastSentAccessCode = string.Empty;
    private static string _lastSentOfflineId = string.Empty;
    private static string _lastSentAuthKey = string.Empty;
    private static bool _lastSentAdvCheck;
    private static bool _lastSentAnyRead;
    private static bool _lastSentPolling;

    // ---- Sidecar-side Aime proxy state ----
    private static readonly object SidecarAimeLock = new();
    private static bool _scEnableFlag;
    private static AimeReaderManager.Result _scResult = AimeReaderManager.Result.None;
    private static AimeErrorCategory _scErrorCategory = AimeErrorCategory.None;
    private static uint _scAimeId;
    private static string _scAccessCode = string.Empty;
    private static string _scOfflineId = string.Empty;
    private static string _scAuthKey = string.Empty;
    private static bool _scAdvCheck;
    private static bool _scAnyRead;
    private static bool _scPolling;

    // ---- Sidecar-side synchronous Credit RPC ----
    private static readonly object CreditRpcLock = new();
    private static int _creditSeq;
    private static int _pendingCreditReqId;
    private static bool _pendingCreditResult;
    private static readonly ManualResetEventSlim CreditWaitEvent = new(false);

    internal static void InstallHost(HarmonyLib.Harmony h)
    {
        InstallEntrySingleSideGuard(h);
    }

    internal static void InstallSidecar(HarmonyLib.Harmony h)
    {
        InstallEntrySingleSideGuard(h);

        // Proxy AimeReaderManager queries & commands to Host.
        PatchGetter(h, typeof(AimeReaderManager), nameof(AimeReaderManager.EnableFlag), nameof(ScAimeEnableFlag));
        PatchPre(h, typeof(AimeReaderManager), nameof(AimeReaderManager.EnableRead), [typeof(bool), typeof(bool)], nameof(ScAimeEnableRead));
        PatchPre(h, typeof(AimeReaderManager), nameof(AimeReaderManager.Confirm), [typeof(bool), typeof(bool)], nameof(ScAimeConfirm));
        PatchPre(h, typeof(AimeReaderManager), nameof(AimeReaderManager.GetResult), Type.EmptyTypes, nameof(ScAimeGetResult));
        PatchPre(h, typeof(AimeReaderManager), nameof(AimeReaderManager.GetErrorCategory), Type.EmptyTypes, nameof(ScAimeGetErrorCategory));
        PatchPre(h, typeof(AimeReaderManager), nameof(AimeReaderManager.GetAccessCode), Type.EmptyTypes, nameof(ScAimeGetAccessCode));
        PatchPre(h, typeof(AimeReaderManager), nameof(AimeReaderManager.GetOfflineIdString), Type.EmptyTypes, nameof(ScAimeGetOfflineId));
        PatchPre(h, typeof(AimeReaderManager), nameof(AimeReaderManager.GetAimeId), Type.EmptyTypes, nameof(ScAimeGetAimeId));
        PatchPre(h, typeof(AimeReaderManager), nameof(AimeReaderManager.GetSegaIdAuthKey), Type.EmptyTypes, nameof(ScAimeGetAuthKey));
        PatchPre(h, typeof(AimeReaderManager), nameof(AimeReaderManager.AdvCheck), Type.EmptyTypes, nameof(ScAimeAdvCheck));
        PatchPre(h, typeof(AimeReaderManager), nameof(AimeReaderManager.AnyRead), Type.EmptyTypes, nameof(ScAimeAnyRead));
        PatchPre(h, typeof(AimeReaderManager), nameof(AimeReaderManager.IsPollingState), Type.EmptyTypes, nameof(ScAimeIsPolling));

        // Proxy Credit payment methods to Host.
        PatchPre(h, typeof(Manager.Credit), nameof(Manager.Credit.PayItemCost), [typeof(int), typeof(bool)], nameof(ScPayItemCost));
        PatchPre(h, typeof(Manager.Credit), nameof(Manager.Credit.PayGameCostFreedom), [typeof(int), typeof(bool)], nameof(ScPayFreedomCost));
        PatchPre(h, typeof(Manager.Credit), nameof(Manager.Credit.PayTicketCost), [typeof(int), typeof(int)], nameof(ScPayTicketCost));
        PatchPre(h, typeof(Manager.Credit), nameof(Manager.Credit.PayMagicalPassCost), [typeof(int), typeof(int)], nameof(ScPayMagicalPassCost));

        // Keep Sidecar login/coin checks permissive and camera cleanly disabled (Sidecar skips CameraManager.Initialize).
        PatchPre(h, typeof(OperationManager), nameof(OperationManager.IsLoginDisable), Type.EmptyTypes, nameof(RetFalse));
        PatchPre(h, typeof(OperationManager), nameof(OperationManager.IsCoinAcceptable), Type.EmptyTypes, nameof(RetTrue));
        PatchGetter(h, typeof(CameraManager), nameof(CameraManager.IsAvailableCamera), nameof(RetFalse));
        PatchGetter(h, typeof(CameraManager), nameof(CameraManager.IsAvailableLeftQrCamera), nameof(RetFalse));
        PatchGetter(h, typeof(CameraManager), nameof(CameraManager.IsAvailableRightQrCamera), nameof(RetFalse));
        PatchPre(h, typeof(CameraManager), nameof(CameraManager.Exists), [typeof(int)], nameof(RetFalse));
        PatchPre(h, typeof(CameraManager), "GetTexture", [typeof(CameraManager.CameraTypeEnum)], nameof(RetNull));
        PatchPre(h, typeof(CameraManager), nameof(CameraManager.GetColor32), [typeof(CameraManager.CameraTypeEnum)], nameof(RetNull));
        PatchPre(h, typeof(WebCamManager), nameof(WebCamManager.GetColor32), Type.EmptyTypes, nameof(RetNull));
    }

    private static void InstallEntrySingleSideGuard(HarmonyLib.Harmony h)
    {
        var decide = AccessTools.Method(typeof(EntryMonitor), nameof(EntryMonitor.DecideEntry), Type.EmptyTypes);
        if (decide != null)
            h.Patch(decide, postfix: new HarmonyMethod(typeof(SidecarServiceProxy), nameof(OnEntryDecide)));

        var respProp = AccessTools.PropertyGetter(typeof(EntryMonitor), nameof(EntryMonitor.InputResponse));
        if (respProp != null)
            h.Patch(respProp, prefix: new HarmonyMethod(typeof(SidecarServiceProxy), nameof(FilterEntryMonitorResponse)));

        var gotoEntry = AccessTools.Method(typeof(AdvertiseProcess), nameof(AdvertiseProcess.IsGotoEntry), Type.EmptyTypes);
        if (gotoEntry != null)
            h.Patch(gotoEntry, prefix: new HarmonyMethod(typeof(SidecarServiceProxy), nameof(FilterAdvertiseGotoEntry)));

        var tryAimeExec = AccessTools.Method(typeof(TryAime), nameof(TryAime.Execute), Type.EmptyTypes);
        if (tryAimeExec != null)
            h.Patch(tryAimeExec, prefix: new HarmonyMethod(typeof(SidecarServiceProxy), nameof(BlockDuplicatePeerAime)));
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

    // Blocks logging in the same non-guest Aime account on both Host and Sidecar simultaneously,
    // reusing the native ErrorAimeOverlap (512) prompt even when a server disables multi-login lock.
    private static bool BlockDuplicatePeerAime(TryAime __instance)
    {
        if (!IsSingleSideEntryActive() || __instance == null || __instance.IsFinish) return true;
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

    private static bool IsSingleSideEntryActive() =>
        SidecarRole.IsSidecar ? SidecarSession.IsSessionActive : DualProcessHost.IsSplit;

    // Prevent the other side's buttons from triggering Advertise -> Entry while split.
    private static bool FilterAdvertiseGotoEntry(ref bool __result)
    {
        if (!IsSingleSideEntryActive()) return true;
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
        var trigger = credit != null && credit.IsGameCostEnough() && InputManager.IsButtonDown(seat)
            || credit != null && credit.IsAddCoinNow()
            || reader != null && reader.AnyRead()
            || selectBtn;
        __result = trigger;
        return false;
    }

    private static bool FilterEntryMonitorResponse(EntryMonitor __instance, ref EntryMonitor.Response __result)
    {
        if (!IsSingleSideEntryActive() || __instance == null) return true;
        if (DualSideApi.OwnsSeat(__instance.MonitorIndex)) return true;
        __result = EntryMonitor.Response.None;
        return false;
    }

    private static void OnEntryDecide(EntryMonitor __instance)
    {
        if (!IsSingleSideEntryActive() || __instance == null) return;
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

    // ==================== Host Side ====================

    internal static void HostReset()
    {
        if (_hostOwnsProxyAime)
        {
            try { SingletonStateMachine<AmManager, AmManager.EState>.Instance?.AimeReader?.EnableRead(false); }
            catch { /* ignore */ }
        }
        _hostWantSidecarAime = false;
        _hostWantDispQr = false;
        _hostOwnsProxyAime = false;
        ResetLastSentAime();
    }

    internal static void HostHandleAimeControl(byte[] payload, ProcessDataContainer boxA, SidecarIpcLink link)
    {
        if (payload == null || payload.Length < 3) return;
        var enable = payload[0] != 0;
        var isDispQr = payload[1] != 0;
        var action = payload[2]; // 0 = EnableRead, 1 = Confirm(true, false), 2 = Confirm(true, true), 3 = Confirm(false, false)

        if (action == 0)
        {
            _hostWantSidecarAime = enable;
            _hostWantDispQr = isDispQr;
            ResetLastSentAime();
            if (!enable)
            {
                if (_hostOwnsProxyAime)
                {
                    _hostOwnsProxyAime = false;
                    try { SingletonStateMachine<AmManager, AmManager.EState>.Instance?.AimeReader?.EnableRead(false); }
                    catch { /* ignore */ }
                }
            }
            else if (!IsHostUsingAime(boxA))
            {
                _hostOwnsProxyAime = true;
                try { SingletonStateMachine<AmManager, AmManager.EState>.Instance?.AimeReader?.EnableRead(true, isDispQr); }
                catch { /* ignore */ }
            }
            if (_hostOwnsProxyAime) HostPushAimeStateIfChanged(link, force: true);
            return;
        }

        if (!_hostOwnsProxyAime || IsHostUsingAime(boxA)) return;
        var reader = SingletonStateMachine<AmManager, AmManager.EState>.Instance?.AimeReader;
        if (reader == null) return;
        switch (action)
        {
            case 1: reader.Confirm(true); break;
            case 2: reader.Confirm(true, true); break;
            case 3: reader.Confirm(false); break;
        }
    }

    internal static void HostTick(ProcessDataContainer boxA, SidecarIpcLink link)
    {
        if (!DualProcessHost.IsSplit || link == null)
        {
            if (_hostOwnsProxyAime) HostReset();
            return;
        }

        var hostBusy = IsHostUsingAime(boxA);
        if (hostBusy)
        {
            // Host owns the physical reader while Host is in Advertise/Entry; pause proxying without touching Host's reader.
            if (_hostOwnsProxyAime)
            {
                _hostOwnsProxyAime = false;
                ResetLastSentAime();
            }
            return;
        }

        if (_hostWantSidecarAime && !_hostOwnsProxyAime)
        {
            _hostOwnsProxyAime = true;
            ResetLastSentAime();
            try { SingletonStateMachine<AmManager, AmManager.EState>.Instance?.AimeReader?.EnableRead(true, _hostWantDispQr); }
            catch { /* ignore */ }
        }

        if (_hostOwnsProxyAime)
            HostPushAimeStateIfChanged(link, force: false);
    }

    internal static void HostHandleCreditPay(byte[] payload, SidecarIpcLink link)
    {
        if (payload == null || payload.Length < 14 || link == null) return;
        var reqId = BitConverter.ToInt32(payload, 0);
        var kind = payload[4];
        var index = BitConverter.ToInt32(payload, 5);
        var cost = BitConverter.ToInt32(payload, 9);
        var bookkeep = payload[13] != 0;

        var ok = false;
        var credit = SingletonStateMachine<AmManager, AmManager.EState>.Instance?.Credit;
        if (credit != null)
        {
            try
            {
                ok = kind switch
                {
                    0 => credit.PayItemCost(index, bookkeep),
                    1 => credit.PayGameCostFreedom(index, bookkeep),
                    2 => credit.PayTicketCost(index, cost),
                    3 => credit.PayMagicalPassCost(index, cost),
                    _ => false
                };
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[DualSide] Host Credit proxy failed (kind={kind}): {ex.Message}");
            }
        }

        var resp = new byte[14];
        Buffer.BlockCopy(BitConverter.GetBytes(reqId), 0, resp, 0, 4);
        resp[4] = ok ? (byte)1 : (byte)0;
        Buffer.BlockCopy(BitConverter.GetBytes(credit?.NowCredit ?? 0), 0, resp, 5, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(credit?.Remain ?? 0), 0, resp, 9, 4);
        resp[13] = credit?.IsFreePlay() == true ? (byte)1 : (byte)0;
        link.Send(IpcMsgType.CreditPayResponse, resp);
    }

    private static bool IsHostUsingAime(ProcessDataContainer boxA)
    {
        if (boxA?.processManager == null) return false;
        foreach (var ctrl in GameHandles.ProcessList(boxA.processManager))
        {
            if (ctrl.State == ProcessManager.ProcessState.Released) continue;
            if (ctrl.Process is AdvertiseProcess or EntryProcess) return true;
        }
        return false;
    }

    private static void ResetLastSentAime()
    {
        _lastSentResult = -1;
        _lastSentError = -1;
        _lastSentAimeId = 0;
        _lastSentAccessCode = string.Empty;
        _lastSentOfflineId = string.Empty;
        _lastSentAuthKey = string.Empty;
        _lastSentAdvCheck = false;
        _lastSentAnyRead = false;
        _lastSentPolling = false;
    }

    private static void HostPushAimeStateIfChanged(SidecarIpcLink link, bool force)
    {
        var reader = SingletonStateMachine<AmManager, AmManager.EState>.Instance?.AimeReader;
        if (reader == null) return;

        var res = (int)reader.GetResult();
        var err = (int)reader.GetErrorCategory();
        uint aimeId = 0;
        string accessCode = string.Empty, offlineId = string.Empty, authKey = string.Empty;
        try { aimeId = reader.GetAimeId().Value; } catch { /* ignore */ }
        try { accessCode = reader.GetAccessCode() ?? string.Empty; } catch { /* ignore */ }
        try { offlineId = reader.GetOfflineIdString() ?? string.Empty; } catch { /* ignore */ }
        try { authKey = reader.GetSegaIdAuthKey() ?? string.Empty; } catch { /* ignore */ }
        var adv = reader.AdvCheck();
        var any = reader.AnyRead();
        var poll = reader.IsPollingState();

        if (!force && res == _lastSentResult && err == _lastSentError && aimeId == _lastSentAimeId
            && adv == _lastSentAdvCheck && any == _lastSentAnyRead && poll == _lastSentPolling
            && accessCode == _lastSentAccessCode && offlineId == _lastSentOfflineId && authKey == _lastSentAuthKey)
            return;

        _lastSentResult = res;
        _lastSentError = err;
        _lastSentAimeId = aimeId;
        _lastSentAccessCode = accessCode;
        _lastSentOfflineId = offlineId;
        _lastSentAuthKey = authKey;
        _lastSentAdvCheck = adv;
        _lastSentAnyRead = any;
        _lastSentPolling = poll;

        using var ms = new MemoryStream(128);
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, true))
        {
            bw.Write(res);
            bw.Write(err);
            bw.Write(aimeId);
            bw.Write(accessCode);
            bw.Write(offlineId);
            bw.Write(authKey);
            bw.Write(adv);
            bw.Write(any);
            bw.Write(poll);
        }
        link.Send(IpcMsgType.AimeState, ms.ToArray());
    }

    // ==================== Sidecar Side ====================

    internal static void SidecarResetAimeState()
    {
        lock (SidecarAimeLock)
        {
            _scEnableFlag = false;
            _scResult = AimeReaderManager.Result.None;
            _scErrorCategory = AimeErrorCategory.None;
            _scAimeId = 0;
            _scAccessCode = string.Empty;
            _scOfflineId = string.Empty;
            _scAuthKey = string.Empty;
            _scAdvCheck = false;
            _scAnyRead = false;
            _scPolling = false;
        }
    }

    internal static void SidecarHandleAimeState(byte[] payload)
    {
        if (payload == null || payload.Length == 0) return;
        try
        {
            using var ms = new MemoryStream(payload, false);
            using var br = new BinaryReader(ms, Encoding.UTF8);
            var res = (AimeReaderManager.Result)br.ReadInt32();
            var err = (AimeErrorCategory)br.ReadInt32();
            var aimeId = br.ReadUInt32();
            var accessCode = br.ReadString();
            var offlineId = br.ReadString();
            var authKey = br.ReadString();
            var adv = br.ReadBoolean();
            var any = br.ReadBoolean();
            var poll = br.ReadBoolean();

            lock (SidecarAimeLock)
            {
                if (!_scEnableFlag) return;
                _scResult = res;
                _scErrorCategory = err;
                _scAimeId = aimeId;
                _scAccessCode = accessCode;
                _scOfflineId = offlineId;
                _scAuthKey = authKey;
                _scAdvCheck = adv;
                _scAnyRead = any;
                _scPolling = poll;
            }
        }
        catch (Exception ex)
        {
            SidecarRole.Warn($"SidecarHandleAimeState decode failed: {ex.Message}");
        }
    }

    // Runs on the IPC background read thread so synchronous Credit RPC on the Sidecar main thread never deadlocks.
    internal static bool SidecarFastPacketHandler(IpcPacket pkt)
    {
        if (pkt.Type != IpcMsgType.CreditPayResponse || pkt.Payload == null || pkt.Payload.Length < 14) return false;
        var reqId = BitConverter.ToInt32(pkt.Payload, 0);
        var ok = pkt.Payload[4] != 0;
        var nowCredit = BitConverter.ToInt32(pkt.Payload, 5);
        var remain = BitConverter.ToInt32(pkt.Payload, 9);
        var freePlay = pkt.Payload[13] != 0;

        SidecarAmDaemonStub.AuthState.CreditNow = nowCredit;
        SidecarAmDaemonStub.AuthState.CreditRemain = remain;
        SidecarAmDaemonStub.AuthState.CreditFreePlay = freePlay;

        lock (CreditRpcLock)
        {
            if (reqId == _pendingCreditReqId)
            {
                _pendingCreditResult = ok;
                CreditWaitEvent.Set();
            }
        }
        return true;
    }

    internal static void SidecarSyncCoinHeartbeat(int newCredit, int newRemain, bool newFreePlay)
    {
        var a = SidecarAmDaemonStub.AuthState;
        var oldCredit = a.CreditNow;
        var oldRemain = a.CreditRemain;
        a.CreditNow = newCredit;
        a.CreditRemain = newRemain;
        a.CreditFreePlay = newFreePlay;

        var credit = SingletonStateMachine<AmManager, AmManager.EState>.Instance?.Credit;
        if (credit == null) return;

        var added = newCredit > oldCredit || newCredit == oldCredit && newRemain > oldRemain;
        CreditAddCoinNowField?.SetValue(credit, added);
        if (newCredit != oldCredit)
        {
            CreditPrevCreditField?.SetValue(credit, newCredit);
            try { credit.OnUpdateCredit?.Invoke(oldCredit, newCredit); }
            catch { /* ignore */ }
        }
        if (added)
        {
            try { credit.OnCoinIn?.Invoke(); }
            catch { /* ignore */ }
        }
    }

    private static bool ScAimeEnableFlag(ref bool __result)
    {
        lock (SidecarAimeLock) __result = _scEnableFlag;
        return false;
    }

    private static bool ScAimeEnableRead(bool flag, bool isDispQR)
    {
        lock (SidecarAimeLock)
        {
            _scEnableFlag = flag;
            _scResult = AimeReaderManager.Result.None;
            _scErrorCategory = AimeErrorCategory.None;
            _scAimeId = 0;
            _scAccessCode = string.Empty;
            _scOfflineId = string.Empty;
            _scAuthKey = string.Empty;
            _scAdvCheck = false;
            _scAnyRead = false;
            _scPolling = false;
        }
        SidecarSession.SendAimeControl(flag, isDispQR, action: 0);
        return false;
    }

    private static bool ScAimeConfirm(bool flag, bool isFeliCa)
    {
        var action = flag ? isFeliCa ? (byte)2 : (byte)1 : (byte)3;
        SidecarSession.SendAimeControl(true, false, action);
        return false;
    }

    private static bool ScAimeGetResult(ref AimeReaderManager.Result __result) { lock (SidecarAimeLock) __result = _scResult; return false; }
    private static bool ScAimeGetErrorCategory(ref AimeErrorCategory __result) { lock (SidecarAimeLock) __result = _scErrorCategory; return false; }
    private static bool ScAimeGetAccessCode(ref string __result) { lock (SidecarAimeLock) __result = _scAccessCode; return false; }
    private static bool ScAimeGetOfflineId(ref string __result) { lock (SidecarAimeLock) __result = _scOfflineId; return false; }
    private static bool ScAimeGetAuthKey(ref string __result) { lock (SidecarAimeLock) __result = _scAuthKey; return false; }
    private static bool ScAimeAdvCheck(ref bool __result) { lock (SidecarAimeLock) __result = _scAdvCheck; return false; }
    private static bool ScAimeAnyRead(ref bool __result) { lock (SidecarAimeLock) __result = _scAnyRead; return false; }
    private static bool ScAimeIsPolling(ref bool __result) { lock (SidecarAimeLock) __result = _scPolling; return false; }

    private static bool ScAimeGetAimeId(ref AimeId __result)
    {
        uint id;
        lock (SidecarAimeLock) id = _scAimeId;
        __result = MakeAimeId(id);
        return false;
    }

    private static AimeId MakeAimeId(uint value)
    {
        var boxed = FormatterServices.GetUninitializedObject(typeof(AimeId));
        AimeIdValueField?.SetValue(boxed, value);
        return (AimeId)boxed;
    }

    private static bool ScPayItemCost(int index, bool bookkeep, ref bool __result)
    {
        __result = RequestCreditPay(0, index, 0, bookkeep);
        return false;
    }

    private static bool ScPayFreedomCost(int index, bool bookkeep, ref bool __result)
    {
        __result = RequestCreditPay(1, index, 0, bookkeep);
        return false;
    }

    private static bool ScPayTicketCost(int index, int cost, ref bool __result)
    {
        __result = RequestCreditPay(2, index, cost, true);
        return false;
    }

    private static bool ScPayMagicalPassCost(int index, int cost, ref bool __result)
    {
        __result = RequestCreditPay(3, index, cost, true);
        return false;
    }

    private static bool RequestCreditPay(byte kind, int index, int cost, bool bookkeep)
    {
        if (SidecarAmDaemonStub.AuthState.CreditFreePlay) return true;

        int reqId;
        lock (CreditRpcLock)
        {
            reqId = ++_creditSeq;
            _pendingCreditReqId = reqId;
            _pendingCreditResult = false;
            CreditWaitEvent.Reset();
        }

        var req = new byte[14];
        Buffer.BlockCopy(BitConverter.GetBytes(reqId), 0, req, 0, 4);
        req[4] = kind;
        Buffer.BlockCopy(BitConverter.GetBytes(index), 0, req, 5, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(cost), 0, req, 9, 4);
        req[13] = bookkeep ? (byte)1 : (byte)0;

        if (!SidecarSession.SendCreditPayRequest(req)) return false;
        if (!CreditWaitEvent.Wait(2000))
        {
            SidecarRole.Warn($"CreditPay RPC timed out (kind={kind})");
            return false;
        }
        lock (CreditRpcLock) return _pendingCreditResult;
    }

    private static bool RetTrue(ref bool __result) { __result = true; return false; }
    private static bool RetFalse(ref bool __result) { __result = false; return false; }
    private static bool RetNull(ref object __result) { __result = null; return false; }

    private static void PatchGetter(HarmonyLib.Harmony h, Type type, string propName, string hookName)
    {
        var m = AccessTools.PropertyGetter(type, propName);
        if (m != null) h.Patch(m, prefix: new HarmonyMethod(typeof(SidecarServiceProxy), hookName));
    }

    private static void PatchPre(HarmonyLib.Harmony h, Type type, string methodName, Type[] args, string hookName)
    {
        var m = AccessTools.Method(type, methodName, args);
        if (m != null) h.Patch(m, prefix: new HarmonyMethod(typeof(SidecarServiceProxy), hookName));
    }
}