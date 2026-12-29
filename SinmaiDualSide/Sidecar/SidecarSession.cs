using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using DB;
using HarmonyLib;
using IO;
using MAI2.Util;
using Manager;
using Mecha;
using Monitor;
using Process;
using Process.AdvertiseCommercial;
using SinmaiDualSide.Audio;
using SinmaiDualSide.Core;
using SinmaiDualSide.Diagnostics;
using UnityEngine;
using Area = Manager.InputManager.TouchPanelArea;
using Type = System.Type;

namespace SinmaiDualSide.Sidecar;

// Manages the active 2P credit inside the Sidecar process: receives PartBegin from Host, runs 2P independently,
// streams heartbeats, handles Rejoin back to Host, and keeps audio/input/window strictly scoped to Side B (seat 1).
[SuppressMessage("ReSharper", "InconsistentNaming")]
[SuppressMessage("ReSharper", "RedundantAssignment")]
internal static class SidecarSession
{
    private enum SessionPhase { Inactive, WaitingReady, CommittingOverlay, Running, WaitingRejoinDismiss }

    private static SidecarIpcLink _link;
    private static ProcessDataContainer _box;
    private static bool _isReady;
    private static SessionPhase _phase = SessionPhase.Inactive;
    private static bool _isStandalone;
    private static int _phaseFrames;
    private static float _phaseSince;
    private static bool _wasAtTitle;
    private static bool _windowVisible;
    private static int _hostX, _hostY, _hostW, _hostH;
    private static float _nextHeartbeatAt;

    private static readonly HashSet<JvsButtonID> HeldButtons = [];
    private static readonly HashSet<JvsButtonID> TriggerButtons = [];
    private static ulong _touchMask;
    private static int _inputTriggerFrame = -1;
    private static int _inputReleaseFrame = -1;
    private static bool _wantTrackSkip;

    internal static SideSnapshot.HeartbeatPayload PeerState { get; private set; }
    internal static DualSidePeerState PublicPeerState { get; private set; }
    internal static bool IsReady => _isReady && (_link?.IsConnected ?? false);
    internal static bool IsSessionActive => _phase != SessionPhase.Inactive;

    private static void ResetPhase(SessionPhase next, bool standalone = false)
    {
        _phase = next;
        _isStandalone = standalone;
        _phaseFrames = 0;
        _phaseSince = Time.unscaledTime;
        _wasAtTitle = false;
    }

    internal static void Install(HarmonyLib.Harmony h)
    {
        SidePhaseTracker.Install(h);
        GameDiagnostics.Install(h);
        FreedomForTwo.Install(h);
        SideChoice.Install(h);
        SideSound.Install(h);

        // Fix SDEZ 1.70+ sub-monitor ScreenClipSetter: in a right-half Sidecar window, 2P passes minX=0.5..maxX=1.0
        // which would clip the left half of the sub-monitor to a black block; expand it to full [0..1].
        var clipMethod = AccessTools.Method(AccessTools.TypeByName("ScreenClipSetter"), "SetClipX", [typeof(float), typeof(float)]);
        if (clipMethod != null)
            h.Patch(clipMethod, prefix: new HarmonyMethod(typeof(SidecarSession), nameof(FixSubMonitorClipX)));

        // Keep center hanabi particle size unclipped in half-screen window (mirrors SinglePlayer fix).
        var tapSetup = AccessTools.Method(typeof(TapCEffect), nameof(TapCEffect.SetUpParticle), [typeof(int)]);
        if (tapSetup != null)
            h.Patch(tapSetup, postfix: new HarmonyMethod(typeof(SidecarSession), nameof(FixHanabiParticles)));

        // Block 1P LED writes and webcam inside Sidecar (prevent 3102 camera stall/error).
        foreach (var name in GameHandles.LedBoardMethods)
        {
            var m = AccessTools.Method(typeof(Mecha.Bd15070_4IF), name);
            if (m != null) h.Patch(m, prefix: new HarmonyMethod(typeof(SidecarSession), nameof(OnlySeat1Led)));
        }
        h.Patch(AccessTools.Method(typeof(WebCamManager), nameof(WebCamManager.PlayOnly)),
            prefix: new HarmonyMethod(typeof(SidecarSession), nameof(SkipWebCam)));
        h.Patch(AccessTools.Method(typeof(CameraManager), nameof(CameraManager.ErrorNo), Type.EmptyTypes)
                ?? AccessTools.PropertyGetter(typeof(CameraManager), nameof(CameraManager.ErrorNo)),
            prefix: new HarmonyMethod(typeof(SidecarSession), nameof(ZeroCameraError)));

        // Remote virtual input + shared-memory native IO4/touch fallback bridge (real Maimoller 2P HID works natively alongside).
        h.Patch(AccessTools.Method(typeof(InputManager), "UpdateAmInput"),
            prefix: new HarmonyMethod(typeof(SidecarSession), nameof(PumpRemoteInput)));
        h.Patch(AccessTools.Method(typeof(InputManager), "UpdateTouchPanel"),
            prefix: new HarmonyMethod(typeof(SidecarSession), nameof(PumpBridgedTouch)));
        h.Patch(AccessTools.Method(typeof(Jvs), nameof(Jvs.GetRawState)),
            postfix: new HarmonyMethod(typeof(SidecarSession), nameof(OnJvsRaw)));
        h.Patch(AccessTools.Method(typeof(Jvs), nameof(Jvs.GetTriggerOn)),
            postfix: new HarmonyMethod(typeof(SidecarSession), nameof(OnJvsTrigger)));
        h.Patch(AccessTools.Method(typeof(InputManager), nameof(InputManager.GetTouchPanelAreaDown), [typeof(int), typeof(Area)]),
            postfix: new HarmonyMethod(typeof(SidecarSession), nameof(OnTouchDown)));
        h.Patch(AccessTools.Method(typeof(InputManager), nameof(InputManager.GetTouchPanelAreaPush), [typeof(int), typeof(Area)]),
            postfix: new HarmonyMethod(typeof(SidecarSession), nameof(OnTouchPush)));
        h.Patch(AccessTools.Method(typeof(GameProcess), "OnUpdate"),
            postfix: new HarmonyMethod(typeof(SidecarSession), nameof(AfterGameUpdate)));
    }

    internal static void StartLink(ProcessDataContainer box)
    {
        _box = box;
        SidecarWindow.ApplyOverlayStyle();
        if (!SidecarRole.StartVisible)
        {
            SidecarWindow.Hide();
            Application.targetFrameRate = 10;
        }
        _link = new SidecarIpcLink(isServer: false, SidecarRole.Port, SidecarServiceProxy.SidecarFastPacketHandler);
        _link.Start();
        var pidBytes = BitConverter.GetBytes(System.Diagnostics.Process.GetCurrentProcess().Id);
        _link.Send(IpcMsgType.Hello, pidBytes);
        SidecarRole.Log($"IPC client connecting to 127.0.0.1:{SidecarRole.Port}");
    }

    internal static void Shutdown()
    {
        SidecarInputBridge.Dispose();
        _link?.Dispose();
        _link = null;
    }

    internal static void Tick()
    {
        if (_link == null) return;
        while (_link.TryReceive(out var pkt)) HandlePacket(pkt);

        if (!IsSessionActive)
        {
            SidecarWindow.UpdateSchedulingPriority(false, PeerState?.InSong ?? false);
            return;
        }

        SidecarWindow.UpdateSchedulingPriority(GameHandles.IsInSong(1), PeerState?.InSong ?? false);
        if (_phase == SessionPhase.WaitingRejoinDismiss)
        {
            if (!_link.IsConnected || Time.unscaledTime - _phaseSince > 4.5f)
            {
                SidecarRole.Warn("RejoinDismiss timed out or link dropped -> returning to standby");
                EndSessionToStandby(notifyEnded: false, DualSideSplitExitReason.Rejoined);
            }
            return;
        }

        GameDiagnostics.RecordFrame(Time.unscaledDeltaTime * 1000f);
        try { SideChoice.FrameSidecar(_box, PeerState); }
        catch (Exception ex) { SidecarRole.Error($"SideChoice error: {ex}"); }

        switch (_phase)
        {
            case SessionPhase.WaitingReady:
                var ready = _isStandalone ? IsAtTitle() : IsMusicSelectVisible();
                if (!ready)
                {
                    _phaseFrames = 0;
                    break;
                }
                if (++_phaseFrames >= 3)
                {
                    _phase = SessionPhase.CommittingOverlay;
                    _phaseFrames = 0;
                    ShowOverlay();
                    SendHeartbeat();
                }
                break;

            case SessionPhase.CommittingOverlay:
                if (++_phaseFrames >= 2)
                {
                    var standalone = _isStandalone;
                    _phase = SessionPhase.Running;
                    _phaseFrames = 0;
                    _link.Send(IpcMsgType.PartReady);
                    SidecarRole.Log(standalone
                        ? "2P standalone Advertise ready -> overlay shown & PartReady sent"
                        : "2P MusicSelect ready -> overlay shown & PartReady sent");
                }
                break;

            case SessionPhase.Running:
                // Stay active on 2P Advertise/title after finishing a credit so 2P can independently re-enter while 1P plays;
                // Host coordinates returning both sides to single-process once both are idle at title.
                var atTitle = IsAtTitle();
                if (atTitle && !_wasAtTitle)
                {
                    SidePhaseTracker.ResetSide(1);
                    SidecarRole.Log("2P credit returned to title -> staying on standalone 2P title for re-entry");
                }
                _wasAtTitle = atTitle;
                break;
        }

        var now = Time.unscaledTime;
        var interval = HeartbeatInterval();
        if (now >= _nextHeartbeatAt || _nextHeartbeatAt - now > interval)
        {
            _nextHeartbeatAt = now + interval;
            SendHeartbeat();
        }
    }

    internal static void SendAimeControl(bool enable, bool isDispQr, byte action, int gen)
    {
        if (_link is not { IsConnected: true }) return;
        var buf = new byte[7];
        buf[0] = enable ? (byte)1 : (byte)0;
        buf[1] = isDispQr ? (byte)1 : (byte)0;
        buf[2] = action;
        Buffer.BlockCopy(BitConverter.GetBytes(gen), 0, buf, 3, 4);
        _link.Send(IpcMsgType.AimeControl, buf);
    }

    internal static bool SendCreditPayRequest(byte[] req)
    {
        if (_link is not { IsConnected: true }) return false;
        _link.Send(IpcMsgType.CreditPayRequest, req);
        return true;
    }

    internal static void RequestRejoin()
    {
        if (!IsSessionActive || _link == null) return;
        _link.Send(IpcMsgType.RejoinRequest);
    }

    private static float HeartbeatInterval() =>
        SideChoice.IsHoldingActive || PeerState is { HoldProgress: > 0 } ? 0.033f : 0.1f;

    internal static void SendHeartbeatNow()
    {
        if (!IsSessionActive || _link == null) return;
        _nextHeartbeatAt = Time.unscaledTime + HeartbeatInterval();
        SendHeartbeat();
    }

    internal static bool SendModMessage(byte[] frame)
    {
        if (_link is not { IsConnected: true }) return false;
        _link.Send(IpcMsgType.ModMessage, frame);
        return true;
    }

    private static void HandlePacket(IpcPacket pkt)
    {
        try
        {
            switch (pkt.Type)
            {
                case IpcMsgType.BootSync:
                {
                    var boot = SideSnapshot.ApplyBootSync(pkt.Payload);
                    UpdateHostRect(boot.HostX, boot.HostY, boot.HostW, boot.HostH);
                    var wasReady = _isReady;
                    _isReady = true;
                    SidecarRole.Log($"BootSync applied (authGood={boot.AuthIsGood}, online={boot.IsOnline}, rect={_hostX},{_hostY} {_hostW}x{_hostH})");
                    if (!wasReady) DualSideApi.RaiseSidecarReady();
                    break;
                }
                case IpcMsgType.WindowSync:
                    if (SideSnapshot.TryUnpackRect(pkt.Payload, out var wx, out var wy, out var ww, out var wh))
                        UpdateHostRect(wx, wy, ww, wh);
                    break;
                case IpcMsgType.PartBegin:
                    BeginSession(pkt.Payload);
                    break;

                case IpcMsgType.StandaloneOpen:
                    BeginStandalone(pkt.Payload);
                    break;

                case IpcMsgType.RejoinRequest:
                    if (!IsSessionActive || _phase == SessionPhase.WaitingRejoinDismiss) break;
                    if (!IsAtTitle() && (Singleton<UserDataManager>.Instance.GetUserData(1)?.IsEntry ?? false))
                        SideChoice.EnsureSidecarRejoinCurtain(_box, CompleteRejoinToHost);
                    else
                        EndSessionToStandby(notifyEnded: false, DualSideSplitExitReason.Aborted);
                    break;

                case IpcMsgType.RejoinDismiss:
                    if (IsSessionActive)
                        EndSessionToStandby(notifyEnded: false, _phase == SessionPhase.WaitingRejoinDismiss ? DualSideSplitExitReason.Rejoined : DualSideSplitExitReason.Aborted);
                    break;

                case IpcMsgType.AimeState:
                    SidecarServiceProxy.SidecarHandleAimeState(pkt.Payload);
                    break;

                case IpcMsgType.Heartbeat:
                    PeerState = SideSnapshot.HeartbeatPayload.FromBytes(pkt.Payload);
                    PublicPeerState = PeerState != null ? new DualSidePeerState(PeerState) : null;
                    if (PeerState != null)
                    {
                        var a = SidecarAmDaemonStub.AuthState;
                        a.IsOnline = PeerState.IsOnline;
                        a.CoinToCredit = PeerState.CoinToCredit;
                        SideSnapshot.SyncSidecarOnlineState(PeerState.IsOnline);
                        SidecarServiceProxy.SidecarSyncCoinHeartbeat(PeerState.CreditNow, PeerState.CreditRemain, PeerState.CreditFreePlay);
                    }
                    break;

                case IpcMsgType.RemoteInput:
                    ApplyRemoteInput(SideSnapshot.RemoteInputPayload.FromBytes(pkt.Payload));
                    break;

                case IpcMsgType.ModMessage:
                    DualSideApi.DispatchModMessage(pkt.Payload);
                    break;

                case IpcMsgType.Shutdown:
                    SidecarRole.Log("Received Shutdown from Host");
                    Application.Quit();
                    break;
            }
        }
        catch (Exception ex)
        {
            SidecarRole.Error($"HandlePacket({pkt.Type}) failed: {ex}");
        }
    }

    private static void BeginSession(byte[] seatBytes)
    {
        var sw = Stopwatch.StartNew();
        Application.targetFrameRate = -1;
        ClearActiveProcesses();

        var seat = SideSnapshot.ApplySeat(seatBytes, seat: 1, overwriteScalars: true);
        UpdateHostRect(seat.HostX, seat.HostY, seat.HostW, seat.HostH);
        GameHandles.EmptySeat(0);

        Singleton<NotesListManager>.Instance.CreateScore();
        SideSound.Split(true);
        SidecarServiceProxy.SidecarResetAimeState();

        ResetPhase(SessionPhase.WaitingReady, standalone: false);
        ResetLedFadeState(restoreOutGameLight: true);

        var pm = _box.processManager;
        pm.AddProcess(new CommonProcess(_box), 10);
        pm.AddProcess(new PleaseWaitProcess(_box));
        pm.Update();
        pm.SendMessage(new Message(ProcessType.CommonProcess, 30001));
        pm.SendMessage(new Message(ProcessType.CommonProcess, 60001));
        pm.SendMessage(new Message(ProcessType.CommonProcess, 50000));
        pm.SendMessage(new Message(ProcessType.CommonProcess, 50002, CommonMonitor.SkyDaylight.MorningNow));
        SplitGuards.HideBootOverlays(_box.RightMonitor);
        pm.AddProcess(new MusicSelectProcess(_box), 20);

        _wantTrackSkip = false;
        _nextHeartbeatAt = 0f;
        SideChoice.Forget();
        SidecarRole.Log($"BeginSession initialized in {sw.ElapsedMilliseconds}ms (track={GameManager.MusicTrackNumber}, user={Singleton<UserDataManager>.Instance.GetUserData(1)?.Detail?.UserName})");
        DualSideApi.RaiseSplitEntered();
    }

    private static void BeginStandalone(byte[] rectBytes)
    {
        var sw = Stopwatch.StartNew();
        Application.targetFrameRate = -1;
        ClearActiveProcesses();

        if (SideSnapshot.TryUnpackRect(rectBytes, out var rx, out var ry, out var rw, out var rh))
            UpdateHostRect(rx, ry, rw, rh);

        GameHandles.EmptySeat(0);
        GameHandles.EmptySeat(1);
        SidePhaseTracker.ResetSide(1);
        SideSound.Split(true);
        SidecarServiceProxy.SidecarResetAimeState();

        ResetPhase(SessionPhase.WaitingReady, standalone: true);
        _wasAtTitle = true;
        ResetLedFadeState(restoreOutGameLight: true);

        var pm = _box.processManager;
        pm.AddProcess(new CommonProcess(_box), 10);
        pm.AddProcess(new AdvertiseProcess(_box), 20);
        pm.Update();
        SplitGuards.HideBootOverlays(_box.RightMonitor);

        _wantTrackSkip = false;
        _nextHeartbeatAt = 0f;
        SideChoice.Forget();
        SidecarRole.Log($"BeginStandalone initialized in {sw.ElapsedMilliseconds}ms");
        DualSideApi.RaiseSplitEntered();
    }

    private static void CompleteRejoinToHost()
    {
        if (!IsSessionActive || _phase == SessionPhase.WaitingRejoinDismiss) return;
        var sw = Stopwatch.StartNew();
        var bytes = SideSnapshot.CaptureSeat(1, _hostX, _hostY, _hostW, _hostH);
        _link?.Send(IpcMsgType.RejoinPayload, bytes);
        SidecarRole.Log($"RejoinPayload captured & sent ({bytes.Length} B in {sw.ElapsedMilliseconds}ms); holding closed curtain until RejoinDismiss");
        var gen = SidecarServiceProxy.SidecarResetAimeState();
        SendAimeControl(false, false, 0, gen);
        SoundManager.StopAll();
        ResetPhase(SessionPhase.WaitingRejoinDismiss);
    }

    private static void EndSessionToStandby(bool notifyEnded, DualSideSplitExitReason reason)
    {
        var wasActive = IsSessionActive;
        ResetPhase(SessionPhase.Inactive);
        ResetLedFadeState(restoreOutGameLight: false);
        _wantTrackSkip = false;
        PeerState = null;
        PublicPeerState = null;
        SideChoice.Forget();
        var gen = SidecarServiceProxy.SidecarResetAimeState();
        SendAimeControl(false, false, 0, gen);
        SoundManager.StopAll();
        ClearActiveProcesses();
        GameHandles.EmptySeat(0);
        GameHandles.EmptySeat(1);
        SidePhaseTracker.ResetSide(1);
        HideOverlay();
        Application.targetFrameRate = 10;
        if (wasActive)
        {
            SidecarRole.Log($"Session ended -> standby (reason={reason})");
            DualSideApi.RaiseSplitExited(reason);
        }
        if (notifyEnded) _link?.Send(IpcMsgType.SideEnded);
        GC.Collect();
    }

    // Stops any lingering AdvDemo/Advertise LED auto-fade loops in Sidecar; when entering a session, restores normal out-game cabinet lighting.
    private static void ResetLedFadeState(bool restoreOutGameLight)
    {
        try
        {
            var ledIf = MechaManager.LedIf;
            if (ledIf != null)
            {
                for (var i = 0; i < ledIf.Length; i++)
                    ledIf[i]?.SetLedAllOff();
                if (restoreOutGameLight && ledIf.Length > 1)
                    ledIf[1]?.SetColorMultiFet(Bd15070_4IF.BodyBrightOutGame);
            }
            if (restoreOutGameLight)
                MechaManager.Jvs?.SetPwmOutput(1, CommonScriptable.GetLedSetting().BillboardMainColor);
        }
        catch (Exception ex)
        {
            SidecarRole.Warn($"ResetLedFadeState failed: {ex.Message}");
        }
    }

    private static void ClearActiveProcesses()
    {
        if (_box?.processManager == null) return;
        var list = GameHandles.ProcessList(_box.processManager);
        if (list == null) return;
        var toRelease = new List<ProcessBase>();
        foreach (var ctrl in list)
        {
            if (ctrl.Process is GenericProcess) continue;
            if (ctrl.Process.GetType().Name == "SidecarBootProcess") continue;
            toRelease.Add(ctrl.Process);
        }
        foreach (var proc in toRelease)
        {
            try { _box.processManager.ReleaseProcess(proc); }
            catch (Exception ex) { SidecarRole.Warn($"ReleaseProcess {proc.GetType().Name}: {ex.Message}"); }
        }
    }

    private static void FixSubMonitorClipX(ref float minX, ref float maxX)
    {
        if (minX >= 0.5f)
        {
            minX = 0f;
            maxX = 1f;
        }
    }

    private static readonly Type ParticleRendererType = AccessTools.TypeByName("UnityEngine.ParticleSystemRenderer");
    private static readonly PropertyInfo MaxParticleSizeProp = ParticleRendererType != null ? AccessTools.Property(ParticleRendererType, "maxParticleSize") : null;

    private static void FixHanabiParticles(object ____particleControler)
    {
        if (____particleControler is not Component comp || ParticleRendererType == null || MaxParticleSizeProp == null) return;
        foreach (var r in comp.GetComponentsInChildren(ParticleRendererType, true))
            MaxParticleSizeProp.SetValue(r, 1f, null);
    }

    private static bool OnlySeat1Led(Mecha.Bd15070_4IF.InitParam ____initParam) => IsSessionActive && ____initParam.index == 1;
    private static bool SkipWebCam() => false;
    private static bool ZeroCameraError(ref int __result) { __result = 0; return false; }

    private static void UpdateHostRect(int x, int y, int w, int h)
    {
        if (w <= 0 || h <= 0) return;
        var changed = x != _hostX || y != _hostY || w != _hostW || h != _hostH;
        _hostX = x; _hostY = y; _hostW = w; _hostH = h;
        if (changed && _windowVisible) ShowOverlay();
    }

    private static void ShowOverlay()
    {
        if (_hostW > 0 && _hostH > 0)
        {
            SidecarWindow.ApplyOverlayStyle();
            SidecarWindow.ShowAtExactRect(_hostX, _hostY, _hostW, _hostH);
            SidecarBootstrap.ConfigureRightHalfCamera(_box?.LeftMonitor, _box?.RightMonitor);
            if (SidecarWindow.TryGetClientScreenRect(out var actual))
                SidecarRole.Log($"Overlay actual client rect={actual.Left},{actual.Top} {actual.Width}x{actual.Height} (target={_hostX},{_hostY} {_hostW}x{_hostH})");
        }
        _windowVisible = true;
    }

    private static void HideOverlay()
    {
        if (!SidecarRole.StartVisible) SidecarWindow.Hide();
        _windowVisible = false;
    }

    private static bool IsMusicSelectVisible()
    {
        var list = GameHandles.ProcessList(_box.processManager);
        foreach (var ctrl in list)
            if (ctrl.State == ProcessManager.ProcessState.Update && ctrl.Process is MusicSelectProcess msp)
                return GameHandles.MusicMainSeq.GetValue(msp)?.ToString() == "Update";
        return false;
    }

    private static bool IsAtTitle()
    {
        var list = GameHandles.ProcessList(_box.processManager);
        foreach (var ctrl in list)
        {
            if (ctrl.State == ProcessManager.ProcessState.Released) continue;
            if (ctrl.Process is AdvertiseProcess or AdvDemoProcess or AdvertiseCommercialProcess) return true;
        }
        return false;
    }

    private static void SendHeartbeat()
    {
        var list = GameHandles.ProcessList(_box.processManager);
        MusicSelectProcess msp = null;
        GameProcess gp = null;
        var atTitle = false;
        var busyTitle = false;
        foreach (var ctrl in list)
        {
            if (ctrl.State == ProcessManager.ProcessState.Released) continue;
            if (ctrl.State == ProcessManager.ProcessState.Update && ctrl.Process is MusicSelectProcess m) msp = m;
            if (ctrl.State == ProcessManager.ProcessState.Update && ctrl.Process is GameProcess g) gp = g;
            if (ctrl.Process is FadeProcess) busyTitle = true;
            if (ctrl.Process is AdvertiseProcess or AdvDemoProcess or AdvertiseCommercialProcess) atTitle = true;
        }

        var choosing = false;
        if (msp != null && GameHandles.MusicMainSeq.GetValue(msp)?.ToString() == "Update")
        {
            var pages = (MusicSelectProcess.SubSequence[])GameHandles.MusicSubSeq.GetValue(msp);
            choosing = pages[1] is MusicSelectProcess.SubSequence.Music or MusicSelectProcess.SubSequence.Genre && !msp.IsInputLocking(1);
        }

        var inSong = gp != null && GameHandles.GameSeq?.GetValue(gp)?.ToString() == "Play";
        var hb = new SideSnapshot.HeartbeatPayload
        {
            Phase = (int)SidePhaseTracker.PhaseOf(1),
            TrackNumber = GameManager.MusicTrackNumber,
            ScoreListCount = Singleton<GamePlayManager>.Instance.GetScoreListCount(),
            MaxTrackCount = GameManager.GetMaxTrackCount(),
            FreedomMs = GameManager.IsFreedomMode ? GameManager.GetFreedomModeMSec() : 0L,
            InSong = inSong,
            ChoosingMusic = choosing,
            AtTitle = atTitle,
            BusyTitle = busyTitle,
            IsEntry = Singleton<UserDataManager>.Instance.GetUserData(1)?.IsEntry ?? false,
            IsFreedomMode = GameManager.IsFreedomMode,
            ActiveUserId = EntrySplitGuard.GetLocalActiveUserId(_box, 1),
            HoldProgress = SideChoice.LocalHoldByte
        };
        _link?.Send(IpcMsgType.Heartbeat, hb.ToBytes());
    }

    private static void ApplyRemoteInput(SideSnapshot.RemoteInputPayload inp)
    {
        if (inp == null) return;
        if (inp.Kind == 3)
        {
            _wantTrackSkip = true;
            SidecarRole.Log("RemoteInput: 2P TrackSkip requested");
            return;
        }
        HeldButtons.Clear();
        TriggerButtons.Clear();
        _touchMask = 0;
        switch (inp.Kind)
        {
            case 1:
            {
                var btn = (JvsButtonID)inp.Code;
                HeldButtons.Add(btn);
                TriggerButtons.Add(btn);
                break;
            }
            case 2:
                _touchMask = 1UL << inp.Code;
                break;
        }
        _inputTriggerFrame = Time.frameCount + 1;
        _inputReleaseFrame = _inputTriggerFrame + Math.Max(1, inp.Frames);
    }

    private static void PumpRemoteInput()
    {
        SidecarInputBridge.SidecarPumpButtons();
        if (_inputReleaseFrame >= 0 && Time.frameCount >= _inputReleaseFrame)
        {
            HeldButtons.Clear();
            TriggerButtons.Clear();
            _touchMask = 0;
            _inputTriggerFrame = -1;
            _inputReleaseFrame = -1;
        }
    }

    private static void PumpBridgedTouch() => SidecarInputBridge.SidecarPumpTouch();

    private static void OnJvsRaw(JvsButtonID button, ref bool __result)
    {
        if (__result) return;
        if (SidecarInputBridge.IsButtonRaw(button)) { __result = true; return; }
        if (_inputTriggerFrame < 0) return;
        var f = Time.frameCount;
        if (f >= _inputTriggerFrame && f < _inputReleaseFrame && HeldButtons.Contains(button)) __result = true;
    }

    private static void OnJvsTrigger(JvsButtonID button, ref bool __result)
    {
        if (__result) return;
        if (SidecarInputBridge.IsButtonTrigger(button)) { __result = true; return; }
        if (Time.frameCount != _inputTriggerFrame) return;
        if (TriggerButtons.Contains(button)) __result = true;
    }

    private static void OnTouchDown(int __0, Area __1, ref bool __result)
    {
        if (__result || __0 != 1 || Time.frameCount != _inputTriggerFrame) return;
        if ((_touchMask & 1UL << (int)__1) != 0) __result = true;
    }

    private static void OnTouchPush(int __0, Area __1, ref bool __result)
    {
        if (__result || __0 != 1 || _inputTriggerFrame < 0) return;
        var f = Time.frameCount;
        if (f >= _inputTriggerFrame && f < _inputReleaseFrame && (_touchMask & 1UL << (int)__1) != 0) __result = true;
    }

    private static void AfterGameUpdate()
    {
        if (!_wantTrackSkip) return;
        var score = Singleton<GamePlayManager>.Instance.GetGameScore(1);
        if (score is { IsTrackSkip: false })
        {
            score.IsTrackSkip = true;
            _wantTrackSkip = false;
            SidecarRole.Log("2P IsTrackSkip applied inside Sidecar");
        }
    }
}