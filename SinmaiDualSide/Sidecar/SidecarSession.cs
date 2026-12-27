using System.Collections;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using DB;
using HarmonyLib;
using IO;
using MAI2.Util;
using Manager;
using Monitor;
using Process;
using Process.AdvertiseCommercial;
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
    private const int SpeakerLeft = 4, HeadphoneLeft = 2;

    private static readonly AccessTools.FieldRef<ProcessManager, LinkedList<ProcessManager.ProcessControle>> ProcessList =
        AccessTools.FieldRefAccess<ProcessManager, LinkedList<ProcessManager.ProcessControle>>("_processList");
    private static readonly FieldInfo MainSeqField = AccessTools.Field(typeof(MusicSelectProcess), "_mainSequence");
    private static readonly FieldInfo SubSeqField = AccessTools.Field(typeof(MusicSelectProcess), "_currentPlayerSubSequence");
    private static readonly FieldInfo GameSeqField = AccessTools.Field(typeof(GameProcess), "_sequence");

    private static SidecarIpcLink _link;
    private static ProcessDataContainer _box;
    private static bool _isReady;
    private static bool _waitingFirstFrame;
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
    internal static bool IsSessionActive { get; private set; }

    internal static void Install(HarmonyLib.Harmony h)
    {
        SidePhaseTracker.Install(h);
        GameDiagnostics.Install(h);
        FreedomForTwo.Install(h);
        SideChoice.Install(h);

        // Fix SDEZ 1.70+ sub-monitor ScreenClipSetter: in a right-half Sidecar window, 2P passes minX=0.5..maxX=1.0
        // which would clip the left half of the sub-monitor to a black block; expand it to full [0..1].
        var clipMethod = AccessTools.Method(AccessTools.TypeByName("ScreenClipSetter"), "SetClipX", [typeof(float), typeof(float)]);
        if (clipMethod != null)
            h.Patch(clipMethod, prefix: new HarmonyMethod(typeof(SidecarSession), nameof(FixSubMonitorClipX)));

        // Keep center hanabi particle size unclipped in half-screen window (mirrors SinglePlayer fix).
        var tapSetup = AccessTools.Method(typeof(TapCEffect), nameof(TapCEffect.SetUpParticle), [typeof(int)]);
        if (tapSetup != null)
            h.Patch(tapSetup, postfix: new HarmonyMethod(typeof(SidecarSession), nameof(FixHanabiParticles)));

        // Mute Left speaker/headphone channels in Sidecar so 2P audio never bleeds into 1P side.
        h.Patch(AccessTools.Method(typeof(SoundCtrl), "Play", [typeof(SoundCtrl.PlaySetting)]),
            prefix: new HarmonyMethod(typeof(SidecarSession), nameof(OnSoundPlay)));
        h.Patch(AccessTools.Method(typeof(SoundCtrl), "SetHeadPhoneVolume"),
            prefix: new HarmonyMethod(typeof(SidecarSession), nameof(OnlyRightHeadphone)));
        h.Patch(AccessTools.Method(typeof(SoundManager), nameof(SoundManager.Play)),
            prefix: new HarmonyMethod(typeof(SidecarSession), nameof(OnSoundManagerPlay)));
        foreach (var name in new[] { nameof(SoundManager.PlayBGM), nameof(SoundManager.StopBGM), nameof(SoundManager.SetVoiceCue), nameof(SoundManager.SetPartnerVoiceCue) })
            h.Patch(AccessTools.Method(typeof(SoundManager), name),
                prefix: new HarmonyMethod(typeof(SidecarSession), nameof(OnSoundTarget)));

        // Block 1P LED writes and webcam inside Sidecar (prevent 3102 camera stall/error).
        foreach (var name in new[]
        {
            "SetColor", "SetColorFet", "SetColorMultiFet", "SetColorFetAutoFade", "SetColorMulti", "SetColorMultiFade",
            "SetColorMultiAutoFade", "SetColorSwitch", "ButtonLedReset", "SetColorButton", "SetColorButtonPressed", "SetColorUpdate", "SetLedAllOff"
        })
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
        _link = new SidecarIpcLink(isServer: false, SidecarRole.Port);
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

        var selfInSong = SidePhaseTracker.PhaseOf(1) == DualSidePhase.Game
            && UnityEngine.Scripting.GarbageCollector.GCMode == UnityEngine.Scripting.GarbageCollector.Mode.Disabled;
        SidecarWindow.UpdateSchedulingPriority(selfInSong, PeerState?.InSong ?? false);
        GameDiagnostics.RecordFrame(Time.unscaledDeltaTime * 1000f);
        SideChoice.FrameSidecar(_box, PeerState);

        if (_waitingFirstFrame && IsMusicSelectVisible())
        {
            _waitingFirstFrame = false;
            ShowOverlay();
            _link.Send(IpcMsgType.PartReady);
            SidecarRole.Log("2P MusicSelect ready -> overlay shown & PartReady sent");
        }

        // Detect 2P finishing credit and returning to Advertise/title.
        if (!_waitingFirstFrame && IsAtTitle())
        {
            SidecarRole.Log("2P credit reached title -> ending Sidecar session");
            EndSessionToStandby(notifyEnded: true, DualSideSplitExitReason.SideEnded);
            return;
        }

        var now = Time.unscaledTime;
        if (now >= _nextHeartbeatAt)
        {
            _nextHeartbeatAt = now + 0.1f;
            SendHeartbeat();
        }
    }

    internal static void RequestRejoin()
    {
        if (!IsSessionActive || _link == null) return;
        _link.Send(IpcMsgType.RejoinRequest);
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
                {
                    if (pkt.Payload.Length >= 16)
                    {
                        UpdateHostRect(
                            BitConverter.ToInt32(pkt.Payload, 0),
                            BitConverter.ToInt32(pkt.Payload, 4),
                            BitConverter.ToInt32(pkt.Payload, 8),
                            BitConverter.ToInt32(pkt.Payload, 12));
                    }
                    break;
                }
                case IpcMsgType.PartBegin:
                    BeginSession(pkt.Payload);
                    break;

                case IpcMsgType.RejoinRequest:
                    CompleteRejoinToHost();
                    break;

                case IpcMsgType.Heartbeat:
                    PeerState = ObjectGraphCodec.Deserialize(pkt.Payload) as SideSnapshot.HeartbeatPayload;
                    PublicPeerState = PeerState != null ? new DualSidePeerState(PeerState) : null;
                    if (PeerState != null)
                    {
                        var a = SidecarAmDaemonStub.AuthState;
                        a.IsOnline = PeerState.IsOnline;
                        a.CreditNow = PeerState.CreditNow;
                        a.CreditRemain = PeerState.CreditRemain;
                        a.CoinToCredit = PeerState.CoinToCredit;
                        a.CreditFreePlay = PeerState.CreditFreePlay;
                    }
                    break;

                case IpcMsgType.RemoteInput:
                    ApplyRemoteInput(ObjectGraphCodec.Deserialize(pkt.Payload) as SideSnapshot.RemoteInputPayload);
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
        EmptySeat(0);

        Singleton<NotesListManager>.Instance.CreateScore();
        ConfigureRightOnlyAudio();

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

        IsSessionActive = true;
        _waitingFirstFrame = true;
        _wantTrackSkip = false;
        _nextHeartbeatAt = 0f;
        SidecarRole.Log($"BeginSession initialized in {sw.ElapsedMilliseconds}ms (track={GameManager.MusicTrackNumber}, user={Singleton<UserDataManager>.Instance.GetUserData(1)?.Detail?.UserName})");
        DualSideApi.RaiseSplitEntered();
    }

    private static void CompleteRejoinToHost()
    {
        if (!IsSessionActive) return;
        var sw = Stopwatch.StartNew();
        var bytes = SideSnapshot.CaptureSeat(1, _hostX, _hostY, _hostW, _hostH);
        _link?.Send(IpcMsgType.RejoinPayload, bytes);
        SidecarRole.Log($"RejoinPayload captured & sent ({bytes.Length} B in {sw.ElapsedMilliseconds}ms)");
        EndSessionToStandby(notifyEnded: false, DualSideSplitExitReason.Rejoined);
    }

    private static void EndSessionToStandby(bool notifyEnded, DualSideSplitExitReason reason)
    {
        var wasActive = IsSessionActive;
        IsSessionActive = false;
        _waitingFirstFrame = false;
        _wantTrackSkip = false;
        PeerState = null;
        PublicPeerState = null;
        SoundManager.StopAll();
        ClearActiveProcesses();
        EmptySeat(0);
        EmptySeat(1);
        SidePhaseTracker.ResetSide(1);
        HideOverlay();
        Application.targetFrameRate = 10;
        if (wasActive) DualSideApi.RaiseSplitExited(reason);
        if (notifyEnded) _link?.Send(IpcMsgType.SideEnded);
        GC.Collect();
    }

    private static void ClearActiveProcesses()
    {
        if (_box?.processManager == null) return;
        var list = ProcessList(_box.processManager);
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

    private static void EmptySeat(int seat)
    {
        var user = Singleton<UserDataManager>.Instance.GetUserData(seat);
        if (user == null) return;
        user.SetEntry(false);
        user.Initialize();
        Singleton<UserDataManager>.Instance.SetDefault(seat);
        Singleton<NetDataManager>.Instance.GetNetUserData(seat)?.Clear();
    }

    private static void ConfigureRightOnlyAudio()
    {
        try
        {
            var ctrl = Singleton<SoundCtrl>.Instance;
            var players = (IDictionary)AccessTools.Field(typeof(SoundCtrl), "_players")?.GetValue(ctrl);
            if (players == null) return;
            const int music = (int)SoundManager.PlayerID.Music;
            if (players.Contains(music))
            {
                var musicObj = players[music];
                var targetEnum = AccessTools.Field(musicObj.GetType(), "TargetID").FieldType;
                AccessTools.Method(musicObj.GetType(), "SetTarget")?.Invoke(musicObj, [Enum.Parse(targetEnum, "Right")]);
            }
            foreach (DictionaryEntry de in players)
            {
                var id = (int)de.Key;
                ctrl.SetAisac(id, SpeakerLeft, 0f);
                ctrl.SetAisac(id, HeadphoneLeft, 0f);
            }
        }
        catch (Exception ex) { SidecarRole.Warn($"ConfigureRightOnlyAudio failed: {ex.Message}"); }
    }

    private static bool OnSoundManagerPlay(SoundManager.PlayerID playerID, ref int target)
    {
        if (target == 2) target = 1;
        if (target == 0) return false;
        return playerID < SoundManager.PlayerID.Sound_Sepalate_Left || playerID >= SoundManager.PlayerID.Sound_Sepalate_Right;
    }

    private static bool OnSoundTarget(ref int target)
    {
        if (target == 2) target = 1;
        return target == 1;
    }

    private static bool OnlyRightHeadphone(int targerID) => targerID == 1;

    private static bool OnSoundPlay(SoundCtrl __instance, SoundCtrl.PlaySetting setting)
    {
        if (setting.SpekerTarget == 0) return false;
        if (setting.SpekerTarget == 2) setting.SpekerTarget = 1;
        __instance.SetAisac(setting.PlayerID, SpeakerLeft, 0f);
        __instance.SetAisac(setting.PlayerID, HeadphoneLeft, 0f);
        return true;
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
        var list = ProcessList(_box.processManager);
        foreach (var ctrl in list)
            if (ctrl.State == ProcessManager.ProcessState.Update && ctrl.Process is MusicSelectProcess msp)
                return MainSeqField?.GetValue(msp)?.ToString() == "Update";
        return false;
    }

    private static bool IsAtTitle()
    {
        var list = ProcessList(_box.processManager);
        foreach (var ctrl in list)
        {
            if (ctrl.State == ProcessManager.ProcessState.Released) continue;
            if (ctrl.Process is AdvertiseProcess or AdvDemoProcess or AdvertiseCommercialProcess) return true;
        }
        return false;
    }

    private static void SendHeartbeat()
    {
        var list = ProcessList(_box.processManager);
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
        if (msp != null && MainSeqField?.GetValue(msp)?.ToString() == "Update")
        {
            var pages = (MusicSelectProcess.SubSequence[])SubSeqField.GetValue(msp);
            choosing = pages[1] is MusicSelectProcess.SubSequence.Music or MusicSelectProcess.SubSequence.Genre && !msp.IsInputLocking(1);
        }

        var inSong = gp != null && GameSeqField?.GetValue(gp)?.ToString() == "Play";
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
            IsEntry = Singleton<UserDataManager>.Instance.GetUserData(1)?.IsEntry ?? false
        };
        _link?.Send(IpcMsgType.Heartbeat, ObjectGraphCodec.Serialize(hb));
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