using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using DB;
using HarmonyLib;
using MAI2.Util;
using Manager;
using Monitor;
using Monitor.MusicSelect.ChainList;
using Process;
using Process.AdvertiseCommercial;
using SinmaiDualSide.Sidecar;
using UnityEngine;
using UnityEngine.UI;
using Area = Manager.InputManager.TouchPanelArea;
using Cue = Mai2.Mai2Cue.Cue;
using Page = Process.MusicSelectProcess.SubSequence;

namespace SinmaiDualSide.Core;

// Bottom split/rejoin plate (E5/D5) on genre and song select pages plus FREEDOM remaining-time pill for both Host and Sidecar.
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class SideChoice
{
    private enum Offer { None, Apart, Together }

    private const float HoldFillSeconds = 0.50f;
    private const float HoldDrainSeconds = 0.25f;
    private const float CueRearmThreshold = 0.9f;
    private const float PeerSmoothSpeed = 8f;
    private const float PlateAtY = -352f, ClockY = -480f;

    private static readonly Color32 P1Pink = new(255, 94, 156, 255);
    private static readonly Color32 P2Blue = new(46, 168, 255, 255);
    private static readonly Color32 FlashWhite = new(255, 255, 255, 255);
    private static readonly Color32 FaceNormalColor = new(255, 255, 255, 255);
    private static readonly Color32 FacePressedColor = new(226, 230, 240, 255);
    private static readonly Color32 RingTrackColor = new(18, 32, 60, 175);
    private static readonly Color32 ClockFillColor = new(20, 48, 96, 225);
    private static readonly Color32 CapsuleEdgeColor = new(255, 255, 255, 238);

    private static readonly Area[] Touch = [Area.E5];

    private static readonly FieldInfo Extra = Need("_extraSlotFlag"),
        SongSort = Need("_musicSortSetting"), PlayStatus = Need("_playStatusSetting"), Curtains = AccessTools.Field(typeof(FadeProcess), "fadeObject");
    private static readonly FieldInfo MusicChainListField = AccessTools.Field(typeof(MusicSelectMonitor), "_musicChainList");
    private static readonly FieldInfo CardCopyrightImageField = AccessTools.Field(typeof(MusicChainCardObejct), "_copyRightImage");
    private static readonly FieldInfo PleaseWaitMonitorsField = AccessTools.Field(typeof(PleaseWaitProcess), "_monitors");
    private static readonly FieldInfo MonitorMainField = AccessTools.Field(typeof(MonitorBase), "Main");
    private static readonly MethodInfo Category = AccessTools.Method(typeof(MusicSelectProcess), "GetSelectCategoryID") ?? throw new MissingMethodException("GetSelectCategoryID");

    private static readonly Plate[] Plates = new Plate[2];
    private static readonly IdlePlate[] IdlePlates = new IdlePlate[2];
    private static readonly float[] _hold = new float[2];
    private static readonly bool[] _cuePlayed = new bool[2];
    private static readonly bool[] _wasHolding = new bool[2];
    private static float _peerHoldSmooth;
    private static float _idleHold;
    private static bool _idleWasHolding;
    private static int _idleHoldSide = -1;
    private static bool _rejoinSent;
    private static bool _rejoinRequested;
    private static byte _localHoldByte;
    private static FadeProcess _curtain;
    private static Action _behind;
    private static bool _sidecarCurtainClosed;

    internal static byte LocalHoldByte => _localHoldByte;
    internal static bool IsHoldingActive => _localHoldByte > 0;

    private static FieldInfo Need(string name) => AccessTools.Field(typeof(MusicSelectProcess), name) ?? throw new MissingFieldException(nameof(MusicSelectProcess), name);

    internal static void Install(HarmonyLib.Harmony h)
    {
        h.Patch(AccessTools.DeclaredMethod(typeof(FadeProcess), nameof(FadeProcess.ProcessingProcess)),
            prefix: new HarmonyMethod(typeof(SideChoice), nameof(CurtainClosed)));
        var setCopyright = AccessTools.Method(typeof(MusicChainCardObejct), nameof(MusicChainCardObejct.SetCopyright), [typeof(Texture2D)]);
        if (setCopyright != null)
            h.Patch(setCopyright, postfix: new HarmonyMethod(typeof(SideChoice), nameof(HideCopyrightUnderPlate)));
        var setTimer = AccessTools.Method(typeof(CommonTimer), nameof(CommonTimer.SetTimerCount), [typeof(uint), typeof(bool)]);
        if (setTimer != null)
            h.Patch(setTimer, postfix: new HarmonyMethod(typeof(SideChoice), nameof(HideInfinityUnderPlate)));
    }

    internal static void Forget()
    {
        _curtain = null;
        _behind = null;
        _sidecarCurtainClosed = false;
        ResetPairHolds(keepRejoinFlag: false);
        Plates[0]?.Hide();
        Plates[1]?.Hide();
        Plates[0] = Plates[1] = null;
        HideIdlePlates();
        IdlePlates[0] = IdlePlates[1] = null;
    }

    private static void HideCopyrightUnderPlate(MusicChainCardObejct __instance, Texture2D copyrightTexture, RawImage ____copyRightImage)
    {
        if (__instance == null || ____copyRightImage == null) return;
        // MusicChainCardObejct.SetCopyright(null) hides the holder without clearing the recycled RawImage.texture.
        if (copyrightTexture == null)
        {
            ____copyRightImage.texture = null;
            return;
        }
        var cardTransform = __instance.transform;
        for (var i = 0; i < Plates.Length; i++)
        {
            var plate = Plates[i];
            if (plate is not { SuppressBottomUi: true } || plate.MusicChainRoot == null) continue;
            if (!cardTransform.IsChildOf(plate.MusicChainRoot)) continue;
            var holder = ____copyRightImage.transform.parent;
            if (holder != null && holder.gameObject.activeSelf) holder.gameObject.SetActive(false);
            return;
        }
    }

    private static void HideInfinityUnderPlate(CommonTimer __instance, bool isInfinity, Image ____infinityImage)
    {
        if (!isInfinity || __instance == null || ____infinityImage == null) return;
        var side = __instance.MonitorIndex;
        if (side is 0 or 1 && Plates[side] is { SuppressBottomUi: true } && ____infinityImage.gameObject.activeSelf)
            ____infinityImage.gameObject.SetActive(false);
    }

    private static void CurtainClosed(FadeProcess __instance)
    {
        if (_curtain == null || !ReferenceEquals(__instance, _curtain)) return;
        var behind = _behind;
        _curtain = null;
        _behind = null;
        behind();
    }

    internal static void FrameHost(ProcessDataContainer boxA)
    {
        if (!DualProcessHost.IsSplit)
        {
            Together(boxA);
            return;
        }
        HideIdlePlates();
        if (SplitGuards.IsPartFading || DualProcessHost.IsPartPending)
        {
            ResetPairHolds(keepRejoinFlag: false);
            Plates[0]?.Hide();
            Plates[1]?.Hide();
            return;
        }

        var peer = DualProcessHost.PeerState;
        var titleA = AtTitle(boxA, out var busyA);
        if (titleA && !busyA && peer is { AtTitle: true, BusyTitle: false })
        {
            ResetPairHolds(keepRejoinFlag: false);
            DualProcessHost.AbortToSingle();
            return;
        }

        var select = Select(boxA);
        var eligible = select != null && select.IsEntry(0) && peer is { IsEntry: true }
            && !GameManager.IsCourseMode && !GameManager.IsEventMode && !GameManager.IsTutorial && !select.IsConnectionFolder();
        var canRejoin = eligible && CanRejoinPeer(0, peer);
        var suppress = canRejoin && IsSelectPage(select, 0);
        var offer = canRejoin && Choosing(select, 0) ? Offer.Together : Offer.None;
        if (offer == Offer.None)
        {
            ResetPairHolds(keepRejoinFlag: _curtain != null || _rejoinRequested);
            Show(0, select, Offer.None, suppressBottomUi: suppress, allowClock: true, 0f, 0f, 0f, localHolding: false);
            return;
        }

        if (_curtain != null || _rejoinRequested)
        {
            _localHoldByte = 0;
            Show(0, select, offer, suppressBottomUi: true, allowClock: true, 0f, 0f, 0f, localHolding: false);
            return;
        }

        var dt = Mathf.Min(Time.unscaledDeltaTime, 0.1f);
        var holding0 = Holding(0);
        PlayPressCue(holding0, ref _wasHolding[0], 0);
        _hold[0] = StepHold(_hold[0], holding0, dt);
        SetLocalHoldByte(_hold[0]);
        var peerTarget = Mathf.Clamp01(peer.HoldProgress * 0.01f);
        _peerHoldSmooth = Mathf.MoveTowards(_peerHoldSmooth, peerTarget, PeerSmoothSpeed * dt);

        if (_hold[0] >= 1f && peer.HoldProgress >= 100)
        {
            ResetPairHolds(keepRejoinFlag: true);
            Show(0, select, offer, suppressBottomUi: true, allowClock: true, 0f, 0f, 0f, localHolding: false);
            SoundManager.PlaySE(Cue.SE_SYS_FIX, 0);
            TriggerHostRejoin(boxA, select);
            return;
        }

        CheckHalfCue(_hold[0], ref _cuePlayed[0], 0);
        Show(0, select, offer, suppressBottomUi: true, allowClock: true, _hold[0], _peerHoldSmooth, _hold[0], holding0);
    }

    internal static void TriggerHostRejoinFromRemote(ProcessDataContainer boxA)
    {
        if (!DualProcessHost.IsSplit || _curtain != null || _rejoinRequested) return;
        var select = Select(boxA);
        var peer = DualProcessHost.PeerState;
        if (select == null || !select.IsEntry(0) || !Choosing(select, 0) || select.IsConnectionFolder()
            || GameManager.IsCourseMode || GameManager.IsEventMode || GameManager.IsTutorial) return;
        if (peer is not { IsEntry: true, ChoosingMusic: true } || peer.IsFreedomMode != GameManager.IsFreedomMode) return;
        if (EntrySplitGuard.IsDuplicatePeerUser(0, peer) || !TracksMatch(peer)) return;
        ResetPairHolds(keepRejoinFlag: true);
        SoundManager.PlaySE(Cue.SE_SYS_FIX, 0);
        TriggerHostRejoin(boxA, select);
    }

    private static void TriggerHostRejoin(ProcessDataContainer boxA, MusicSelectProcess select)
    {
        _rejoinRequested = true;
        var curtain = Leave(select, boxA, next: null);
        Behind(curtain, _ => DualProcessHost.OnRejoinCurtainClosed());
        DualProcessHost.RequestRejoin(curtain, () => boxA.processManager.AddProcess(new MusicSelectProcess(boxA), 20));
    }

    internal static Transform GetCurtainMonitor(FadeProcess curtain, int side)
    {
        if (curtain == null || Curtains == null) return null;
        return Curtains.GetValue(curtain) is GameObject[] gos && side >= 0 && side < gos.Length && gos[side] != null
            ? gos[side].transform
            : null;
    }

    // Closes Sidecar's native FadeProcess curtain before handing back 2P state so the right screen stays fully covered.
    internal static void EnsureSidecarRejoinCurtain(ProcessDataContainer boxB, Action onClosed)
    {
        if (_sidecarCurtainClosed)
        {
            onClosed?.Invoke();
            return;
        }
        if (_curtain != null)
        {
            if (onClosed != null) _behind += onClosed;
            return;
        }
        var select = Select(boxB);
        if (select == null)
        {
            _sidecarCurtainClosed = true;
            onClosed?.Invoke();
            return;
        }
        var curtain = Leave(select, boxB, next: null);
        Behind(curtain, _ =>
        {
            _sidecarCurtainClosed = true;
            onClosed?.Invoke();
        });
    }

    internal static void FrameSidecar(ProcessDataContainer boxB, SideSnapshot.HeartbeatPayload peer)
    {
        var select = Select(boxB);
        var eligible = select != null && select.IsEntry(1) && peer is { IsEntry: true }
            && !GameManager.IsCourseMode && !GameManager.IsEventMode && !GameManager.IsTutorial && !select.IsConnectionFolder();
        var canRejoin = eligible && CanRejoinPeer(1, peer);
        var suppress = canRejoin && IsSelectPage(select, 1);
        var offer = canRejoin && Choosing(select, 1) ? Offer.Together : Offer.None;
        if (offer == Offer.None)
        {
            ResetPairHolds(keepRejoinFlag: false);
            Show(1, select, Offer.None, suppressBottomUi: suppress, allowClock: true, 0f, 0f, 0f, localHolding: false);
            return;
        }

        if (_curtain != null)
        {
            _localHoldByte = 0;
            Show(1, select, offer, suppressBottomUi: true, allowClock: true, 0f, 0f, 0f, localHolding: false);
            return;
        }

        var dt = Mathf.Min(Time.unscaledDeltaTime, 0.1f);
        var pressed = Holding(1);
        PlayPressCue(pressed, ref _wasHolding[1], 1);
        _hold[1] = StepHold(_hold[1], pressed, dt);
        SetLocalHoldByte(_hold[1]);
        if (!pressed && _hold[1] <= 0f) _rejoinSent = false;
        var peerTarget = Mathf.Clamp01(peer.HoldProgress * 0.01f);
        _peerHoldSmooth = Mathf.MoveTowards(_peerHoldSmooth, peerTarget, PeerSmoothSpeed * dt);

        if (_hold[1] >= 1f && peer.HoldProgress >= 100)
        {
            if (!_rejoinSent)
            {
                _rejoinSent = true;
                _hold[1] = 0f;
                _cuePlayed[1] = false;
                _peerHoldSmooth = 0f;
                _localHoldByte = 0;
                SoundManager.PlaySE(Cue.SE_SYS_FIX, 1);
                KeepPlace(select);
                SidecarSession.RequestRejoin();
            }
            Show(1, select, offer, suppressBottomUi: true, allowClock: true, 0f, 0f, 0f, localHolding: false);
            return;
        }

        CheckHalfCue(_hold[1], ref _cuePlayed[1], 1);
        Show(1, select, offer, suppressBottomUi: true, allowClock: true, _peerHoldSmooth, _hold[1], _hold[1], pressed);
    }

    private static bool CanRejoinPeer(int localSeat, SideSnapshot.HeartbeatPayload peer) =>
        peer is { IsEntry: true, ChoosingMusic: true }
        && peer.IsFreedomMode == GameManager.IsFreedomMode
        && !EntrySplitGuard.IsDuplicatePeerUser(localSeat, peer)
        && TracksMatch(peer);

    private static bool TracksMatch(SideSnapshot.HeartbeatPayload peer) =>
        peer != null
        && GameManager.MusicTrackNumber == peer.TrackNumber
        && Singleton<GamePlayManager>.Instance.GetScoreListCount() == peer.ScoreListCount
        && GameManager.GetMaxTrackCount() == peer.MaxTrackCount;

    private static void Together(ProcessDataContainer box)
    {
        _peerHoldSmooth = 0f;
        _rejoinSent = false;
        _rejoinRequested = false;
        _localHoldByte = 0;

        var select = Select(box);
        var bothEntered = select != null && select.IsEntry(0) && select.IsEntry(1);
        var eligible = DualProcessHost.IsSidecarReady && bothEntered
            && !GameManager.IsCourseMode && !GameManager.IsEventMode && !GameManager.IsTutorial && !select.IsConnectionFolder();
        var offer = eligible && Choosing(select, 0) && Choosing(select, 1);

        if (!offer || _curtain != null)
        {
            if (!offer)
            {
                _hold[0] = _hold[1] = 0f;
                _cuePlayed[0] = _cuePlayed[1] = false;
                _wasHolding[0] = _wasHolding[1] = false;
            }
            for (var player = 0; player < 2; player++)
                Show(player, select, offer ? Offer.Apart : Offer.None, suppressBottomUi: eligible && IsSelectPage(select, player), allowClock: bothEntered, 0f, 0f, 0f, localHolding: false);
            if (!offer) UpdateSoloIdleSplit(box, select);
            return;
        }

        HideIdlePlates();
        var dt = Mathf.Min(Time.unscaledDeltaTime, 0.1f);
        var holding0 = Holding(0);
        var holding1 = Holding(1);
        PlayPressCue(holding0, ref _wasHolding[0], 0);
        PlayPressCue(holding1, ref _wasHolding[1], 1);
        _hold[0] = StepHold(_hold[0], holding0, dt);
        _hold[1] = StepHold(_hold[1], holding1, dt);

        if (_hold[0] >= 1f && _hold[1] >= 1f)
        {
            ResetPairHolds(keepRejoinFlag: false);
            for (var player = 0; player < 2; player++)
            {
                Show(player, select, Offer.Apart, suppressBottomUi: true, allowClock: bothEntered, 0f, 0f, 0f, localHolding: false);
                SoundManager.PlaySE(Cue.SE_SYS_FIX, player);
            }
            Behind(Leave(select, box, new MusicSelectProcess(box)), curtain =>
                DualSideRuntime.Part(curtain, ((GameObject[])Curtains.GetValue(curtain))[1].transform));
            return;
        }

        CheckHalfCue(_hold[0], ref _cuePlayed[0], 0);
        CheckHalfCue(_hold[1], ref _cuePlayed[1], 1);
        for (var player = 0; player < 2; player++)
            Show(player, select, Offer.Apart, suppressBottomUi: true, allowClock: bothEntered, _hold[0], _hold[1], _hold[player], player == 0 ? holding0 : holding1);
    }

    private static void UpdateSoloIdleSplit(ProcessDataContainer box, MusicSelectProcess select)
    {
        var udm = Singleton<UserDataManager>.Instance;
        var entry0 = udm?.GetUserData(0)?.IsEntry ?? false;
        var entry1 = udm?.GetUserData(1)?.IsEntry ?? false;
        if (entry0 == entry1 || !DualProcessHost.IsSidecarReady || _curtain != null
            || GameManager.IsCourseMode || GameManager.IsEventMode || GameManager.IsTutorial)
        {
            HideIdlePlates();
            return;
        }

        var monitors = FindPleaseWaitMonitors(box);
        if (monitors is not { Length: >= 2 })
        {
            HideIdlePlates();
            return;
        }

        var dt = Mathf.Min(Time.unscaledDeltaTime, 0.1f);
        if (entry0)
        {
            // 1P solo -> idle right screen (2P) can open standalone 2P Advertise at any time without interrupting 1P.
            IdlePlates[0]?.Hide();
            var m = monitors[1];
            if (!IsIdleMonitorUsable(m))
            {
                ResetIdleHold();
                IdlePlates[1]?.Hide();
                return;
            }
            if (_idleHoldSide != 1) { ResetIdleHold(); _idleHoldSide = 1; }
            var holding1 = Holding(1);
            PlayPressCue(holding1, ref _idleWasHolding, 1);
            _idleHold = StepHold(_idleHold, holding1, dt);
            ShowIdlePlate(1, m, _idleHold, holding1);
            if (_idleHold < 1f) return;
            SoundManager.PlaySE(Cue.SE_SYS_FIX, 1);
            HideIdlePlates();
            DualProcessHost.OpenSidecarStandalone();
            return;
        }

        // 2P solo -> idle left screen (1P) only offers split while 2P is on genre/music select so 2P can be handed off cleanly.
        IdlePlates[1]?.Hide();
        var leftMon = monitors[0];
        if (select == null || !Choosing(select, 1) || select.IsConnectionFolder() || !IsIdleMonitorUsable(leftMon))
        {
            ResetIdleHold();
            IdlePlates[0]?.Hide();
            return;
        }
        if (_idleHoldSide != 0) { ResetIdleHold(); _idleHoldSide = 0; }
        var holding0 = Holding(0);
        PlayPressCue(holding0, ref _idleWasHolding, 0);
        _idleHold = StepHold(_idleHold, holding0, dt);
        ShowIdlePlate(0, leftMon, _idleHold, holding0);
        if (_idleHold < 1f) return;
        SoundManager.PlaySE(Cue.SE_SYS_FIX, 0);
        HideIdlePlates();
        Behind(Leave(select, box, new AdvertiseProcess(box)), curtain =>
            DualProcessHost.PartToHostAdvertise(curtain, ((GameObject[])Curtains.GetValue(curtain))[1].transform));
    }

    private static PleaseWaitMonitor[] FindPleaseWaitMonitors(ProcessDataContainer box)
    {
        if (box?.processManager == null || PleaseWaitMonitorsField == null) return null;
        foreach (var step in GameHandles.ProcessList(box.processManager))
        {
            if (step.State == ProcessManager.ProcessState.Released) continue;
            if (step.Process is PleaseWaitProcess pw)
                return PleaseWaitMonitorsField.GetValue(pw) as PleaseWaitMonitor[];
        }
        return null;
    }

    private static Transform GetPleaseWaitMain(PleaseWaitMonitor monitor) =>
        monitor == null ? null
        : (MonitorMainField?.GetValue(monitor) as Component)?.transform ?? monitor.transform.Find("Canvas/Main");

    private static bool IsIdleMonitorUsable(PleaseWaitMonitor monitor)
    {
        if (monitor == null || !monitor.gameObject.activeInHierarchy || monitor._isDispButton) return false;
        var main = GetPleaseWaitMain(monitor);
        return main != null && main.gameObject.activeSelf;
    }

    private static void ShowIdlePlate(int side, PleaseWaitMonitor monitor, float progress, bool localHolding)
    {
        var plate = IdlePlates[side];
        if (plate == null || !plate.IsAlive || plate.Monitor != monitor)
            plate = IdlePlates[side] = new IdlePlate(monitor, side);
        plate.Show(progress, localHolding);
    }

    private static void HideIdlePlates()
    {
        ResetIdleHold();
        IdlePlates[0]?.Hide();
        IdlePlates[1]?.Hide();
    }

    private static void ResetIdleHold()
    {
        _idleHold = 0f;
        _idleWasHolding = false;
        _idleHoldSide = -1;
    }

    private static void ResetPairHolds(bool keepRejoinFlag)
    {
        _hold[0] = _hold[1] = 0f;
        _cuePlayed[0] = _cuePlayed[1] = false;
        _wasHolding[0] = _wasHolding[1] = false;
        _peerHoldSmooth = 0f;
        _localHoldByte = 0;
        if (!keepRejoinFlag)
        {
            _rejoinSent = false;
            _rejoinRequested = false;
        }
    }

    private static void SetLocalHoldByte(float value) =>
        _localHoldByte = (byte)Mathf.Clamp(Mathf.RoundToInt(value * 100f), 0, 100);

    private static void PlayPressCue(bool pressed, ref bool wasHolding, int side)
    {
        if (pressed && !wasHolding) SoundManager.PlaySE(Cue.SE_SYS_CURSOR, side);
        wasHolding = pressed;
    }

    private static float StepHold(float current, bool pressed, float dt) =>
        Mathf.MoveTowards(current, pressed ? 1f : 0f, dt / (pressed ? HoldFillSeconds : HoldDrainSeconds));

    private static void CheckHalfCue(float progress, ref bool played, int side)
    {
        if (progress >= 1f && !played)
        {
            played = true;
            SoundManager.PlaySE(Cue.SE_SYS_TAB, side);
        }
        else if (progress < CueRearmThreshold)
        {
            played = false;
        }
    }

    private static bool Holding(int player)
    {
        foreach (var area in Touch) if (InputManager.GetTouchPanelAreaPush(player, area)) return true;
        return false;
    }

    private static MusicSelectProcess Select(ProcessDataContainer box)
    {
        if (box?.processManager == null) return null;
        foreach (var step in GameHandles.ProcessList(box.processManager))
            if (step.State == ProcessManager.ProcessState.Update && step.Process is MusicSelectProcess select)
                return GameHandles.MusicMainSeq.GetValue(select).ToString() == "Update" ? select : null;
        return null;
    }

    private static bool Choosing(MusicSelectProcess select, int player) =>
        IsSelectPage(select, player) && !select.IsInputLocking(player);

    private static bool IsSelectPage(MusicSelectProcess select, int player) =>
        select != null && ((Page[])GameHandles.MusicSubSeq.GetValue(select))[player] is Page.Music or Page.Genre;

    private static bool AtTitle(ProcessDataContainer box, out bool busy)
    {
        var title = GameHandles.ProcessList(box.processManager).Count == 0;
        busy = false;
        foreach (var step in GameHandles.ProcessList(box.processManager))
        {
            if (step.State == ProcessManager.ProcessState.Released) continue;
            switch (step.Process)
            {
                case FadeProcess:
                    busy = true;
                    break;
                case AdvertiseProcess or AdvDemoProcess or AdvertiseCommercialProcess:
                    title = true;
                    break;
            }
        }
        return title;
    }

    private static void Behind(FadeProcess curtain, Action<FadeProcess> what)
    {
        _curtain = curtain;
        _behind = () => what(curtain);
    }

    private static FadeProcess Leave(MusicSelectProcess select, ProcessDataContainer box, ProcessBase next)
    {
        KeepPlace(select);
        if (GameManager.IsFreedomMode) GameManager.PauseFreedomModeTimer(true);
        box.processManager.ClearTimeoutAction();
        box.processManager.IsTimeCounting(false);
        box.processManager.SetVisibleTimers(false);
        SoundManager.PreviewEnd();
        SoundManager.StopBGM(2);
        GameHandles.MusicMainSeq.SetValue(select, Enum.Parse(GameHandles.MusicMainSeq.FieldType, "Release"));
        var curtain = next != null ? new FadeProcess(box, select, next) : new FadeProcess(box, select);
        box.processManager.AddProcess(curtain);
        return curtain;
    }

    internal static void KeepPlace(MusicSelectProcess select)
    {
        if (select == null) return;
        GameManager.SortMusicSetting = (SortMusicID)SongSort.GetValue(select);
        GameManager.SortCategorySetting = select.CategorySortSetting;
        GameManager.PlayStatusSetting = (PlaystatusTabID)PlayStatus.GetValue(select);
        GameManager.CategoryIndex = (int)Category.Invoke(select, null);
        GameManager.MusicIndex = select.CurrentMusicSelect;
        GameManager.ExtraFlag = (int)Extra.GetValue(select);
        GameManager.SelectScoreType = (int)select.ScoreType;
        var song = select.GetCombineMusic(0);
        var id = song?.musicSelectData == null ? 0 : song.GetID(select.ScoreType);
        for (var player = 0; player < 2; player++)
        {
            var user = Singleton<UserDataManager>.Instance.GetUserData(player);
            if (!user.IsEntry) continue;
            user.Extend.SortMusicSetting = GameManager.SortMusicSetting;
            user.Extend.SortCategorySetting = GameManager.SortCategorySetting;
            user.Extend.PlayStatusSetting = GameManager.PlayStatusSetting;
            user.Extend.CategoryIndex = GameManager.CategoryIndex;
            user.Extend.MusicIndex = GameManager.MusicIndex;
            user.Extend.ExtraFlag = GameManager.ExtraFlag;
            user.Extend.SelectScoreType = GameManager.SelectScoreType;
            user.Extend.SelectDifficultyID = GameManager.SelectDifficultyID[player] = (int)select.CurrentDifficulty[player];
            if (id > 3) user.Extend.SelectMusicID = GameManager.SelectMusicID[player] = id;
        }
    }

    private static readonly Dictionary<Offer, Sprite> Faces = new();
    private static readonly Dictionary<string, Sprite> Capsules = new();

    private static void Show(int player, MusicSelectProcess select, Offer offer, bool suppressBottomUi, bool allowClock,
        float leftProgress, float rightProgress, float localProgress, bool localHolding)
    {
        var monitor = select?.MonitorArray[player];
        var plate = Plates[player];
        if (monitor == null)
        {
            if (plate is { IsAlive: true }) plate.Hide();
            else Plates[player] = null;
            return;
        }
        var freedom = allowClock && GameManager.IsFreedomMode && GameManager.IsFreedomCountDown && GameManager.GetFreedomModeMSec() > 0;
        if (plate == null || !plate.IsAlive || plate.Monitor != monitor)
        {
            if (offer == Offer.None && !freedom && !suppressBottomUi) return;
            plate = Plates[player] = new Plate(monitor);
        }
        plate.SetSuppressBottomUi(suppressBottomUi);
        plate.Show(offer, allowClock, leftProgress, rightProgress, localProgress, localHolding);
    }

    private static Sprite Face(Offer offer)
    {
        if (Faces.TryGetValue(offer, out var face)) return face;
        using var from = typeof(SideChoice).Assembly.GetManifestResourceStream("side-" + offer.ToString().ToLowerInvariant() + ".png")
            ?? throw new FileNotFoundException(offer.ToString());
        var bytes = new byte[from.Length];
        for (var offset = 0; offset < bytes.Length;)
        {
            var read = from.Read(bytes, offset, bytes.Length - offset);
            if (read <= 0) break;
            offset += read;
        }
        var image = new Texture2D(2, 2, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
        image.LoadImage(bytes);
        image.filterMode = FilterMode.Bilinear;
        face = Sprite.Create(image, new Rect(0, 0, image.width, image.height), new Vector2(0.5f, 0.5f));
        face.hideFlags = HideFlags.HideAndDontSave;
        return Faces[offer] = face;
    }

    private static Sprite Capsule(int w, int h, float stroke, Color32 fill, Color32 edge)
    {
        var key = $"{w}x{h}:{stroke}:{fill.r},{fill.g},{fill.b},{fill.a}:{edge.r},{edge.g},{edge.b},{edge.a}";
        if (Capsules.TryGetValue(key, out var cached)) return cached;
        var tex = new Texture2D(w, h, TextureFormat.RGBA32, false)
        {
            hideFlags = HideFlags.HideAndDontSave,
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp
        };
        var pixels = new Color32[w * h];
        var cx = w * 0.5f;
        var cy = h * 0.5f;
        var r = h * 0.5f - 1f;
        var halfStraight = Mathf.Max(0f, cx - h * 0.5f);
        for (var y = 0; y < h; y++)
        {
            var dy = y + 0.5f - cy;
            for (var x = 0; x < w; x++)
            {
                var dx = Mathf.Max(0f, Mathf.Abs(x + 0.5f - cx) - halfStraight);
                var dist = Mathf.Sqrt(dx * dx + dy * dy) - r;
                var alpha = Mathf.Clamp01(0.5f - dist);
                if (alpha <= 0f) { pixels[y * w + x] = default; continue; }
                var t = stroke > 0f ? Mathf.Clamp01(0.5f + dist + stroke) : 0f;
                var c = Color32.Lerp(fill, edge, t);
                c.a = (byte)Mathf.RoundToInt(c.a * alpha);
                pixels[y * w + x] = c;
            }
        }
        tex.SetPixels32(pixels);
        tex.Apply(false, true);
        var sprite = Sprite.Create(tex, new Rect(0, 0, w, h), new Vector2(0.5f, 0.5f));
        sprite.hideFlags = HideFlags.HideAndDontSave;
        return Capsules[key] = sprite;
    }

    // Hollow capsule halo that hugs the outer white border of the 300x96 button (body ~258x88) for Radial360 TouchHold fill.
    private static Sprite RingCapsule(int w, int h, float innerW, float innerH, float thickness, float glow)
    {
        var key = $"ring:{w}x{h}:{innerW}x{innerH}:{thickness}:{glow}";
        if (Capsules.TryGetValue(key, out var cached)) return cached;
        var tex = new Texture2D(w, h, TextureFormat.RGBA32, false)
        {
            hideFlags = HideFlags.HideAndDontSave,
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp
        };
        var pixels = new Color32[w * h];
        var cx = w * 0.5f;
        var cy = h * 0.5f;
        var rIn = innerH * 0.5f;
        var halfStraight = Mathf.Max(0f, (innerW - innerH) * 0.5f);
        for (var y = 0; y < h; y++)
        {
            var dy = y + 0.5f - cy;
            for (var x = 0; x < w; x++)
            {
                var dx = Mathf.Max(0f, Mathf.Abs(x + 0.5f - cx) - halfStraight);
                var dist = Mathf.Sqrt(dx * dx + dy * dy) - rIn;
                // Keep 3px inner overlap so the button's white sticker border sits flush on top with zero seam.
                var innerA = Mathf.Clamp01((dist + 3f) * 0.5f + 0.5f);
                float outerA;
                if (dist <= thickness) outerA = 1f;
                else if (glow > 0f) outerA = Mathf.Clamp01(1f - (dist - thickness) / glow);
                else outerA = Mathf.Clamp01(0.5f - (dist - thickness));
                var alpha = innerA * outerA * outerA;
                if (alpha <= 0.004f) { pixels[y * w + x] = default; continue; }
                pixels[y * w + x] = new Color32(255, 255, 255, (byte)Mathf.RoundToInt(255f * alpha));
            }
        }
        tex.SetPixels32(pixels);
        tex.Apply(false, true);
        var sprite = Sprite.Create(tex, new Rect(0, 0, w, h), new Vector2(0.5f, 0.5f));
        sprite.hideFlags = HideFlags.HideAndDontSave;
        return Capsules[key] = sprite;
    }

    private static GameObject Child(Transform parent, string name, Vector2 at)
    {
        var child = new GameObject(name, typeof(RectTransform)) { layer = parent.gameObject.layer };
        var place = (RectTransform)child.transform;
        place.SetParent(parent, false);
        place.anchorMin = place.anchorMax = place.pivot = new Vector2(0.5f, 0.5f);
        place.anchoredPosition = at;
        return child;
    }

    private static float PlateScale(float since)
    {
        var grown = Mathf.Clamp01((Time.unscaledTime - since) / 0.18f);
        return 0.7f + 0.3f * Mathf.Sin(grown * Mathf.PI * 0.62f) / Mathf.Sin(Mathf.PI * 0.62f);
    }

    private static float StepPressScale(float since, float localProgress, bool localHolding, float dt,
        ref float press, ref float lockPulse, ref bool lockArmed)
    {
        press = Mathf.MoveTowards(press, localHolding ? 1f : 0f, dt * (localHolding ? 18f : 12f));
        if (localProgress >= 1f && !lockArmed)
        {
            lockArmed = true;
            lockPulse = 1f;
        }
        else if (localProgress < CueRearmThreshold)
        {
            lockArmed = false;
        }
        lockPulse = Mathf.MoveTowards(lockPulse, 0f, dt / 0.22f);
        return PlateScale(since) * (1f - 0.08f * press + 0.09f * Mathf.Sin(lockPulse * Mathf.PI));
    }

    private static Font _clockFont;

    private static Font ClockFont()
    {
        if (_clockFont != null) return _clockFont;
        _clockFont = Font.CreateDynamicFontFromOSFont(["Arial", "Segoe UI", "Bahnschrift"], 42);
        _clockFont.hideFlags = HideFlags.HideAndDontSave;
        return _clockFont;
    }

    // TouchHold-style capsule halo around the button: dual mode fills left half clockwise (1P pink) and right half
    // counter-clockwise (2P blue) from 6 o'clock meeting at 12 o'clock; solo mode fills a full 360° clockwise halo.
    private sealed class HoldRing
    {
        private readonly GameObject _root;
        private readonly Image _left, _right;
        private readonly Color32 _baseLeftColor, _baseRightColor;
        private readonly bool _dual;
        private float _flashL, _flashR;
        private bool _lockedL, _lockedR;

        internal HoldRing(Transform parent, Vector2 at, bool dual, int singleSide)
        {
            _dual = dual;
            _root = Child(parent, "HoldRing", at);
            var size = new Vector2(316f, 128f);
            // 2x supersampled hollow capsule ring matching the 258x88 button silhouette (516x176 in 2x pixels).
            var trackSprite = RingCapsule(632, 256, 514f, 174f, 16f, 4f);
            var fillSprite = RingCapsule(632, 256, 514f, 174f, 16f, 10f);

            var track = _root.AddComponent<Image>();
            track.sprite = trackSprite;
            track.color = RingTrackColor;
            track.raycastTarget = false;
            ((RectTransform)_root.transform).sizeDelta = size;

            if (dual)
            {
                _baseLeftColor = P1Pink;
                _baseRightColor = P2Blue;
                _left = MakeRadial(_root.transform, "RingL", size, fillSprite, _baseLeftColor, clockwise: true);
                _right = MakeRadial(_root.transform, "RingR", size, fillSprite, _baseRightColor, clockwise: false);
            }
            else
            {
                _baseLeftColor = singleSide == 0 ? P1Pink : P2Blue;
                _left = MakeRadial(_root.transform, "Ring", size, fillSprite, _baseLeftColor, clockwise: true);
            }
            _root.SetActive(false);
        }

        private static Image MakeRadial(Transform parent, string name, Vector2 size, Sprite sprite, Color32 color, bool clockwise)
        {
            var img = Child(parent, name, Vector2.zero).AddComponent<Image>();
            img.sprite = sprite;
            img.color = color;
            img.type = Image.Type.Filled;
            img.fillMethod = Image.FillMethod.Radial360;
            img.fillOrigin = (int)Image.Origin360.Bottom;
            img.fillClockwise = clockwise;
            img.fillAmount = 0f;
            img.raycastTarget = false;
            ((RectTransform)img.transform).sizeDelta = size;
            return img;
        }

        internal void Update(float left, float right, float scale, float dt)
        {
            if (!_root) return;
            var active = left > 0f || right > 0f;
            if (_root.activeSelf != active) _root.SetActive(active);
            if (!active)
            {
                _flashL = _flashR = 0f;
                _lockedL = _lockedR = false;
                return;
            }

            if (left >= 1f && !_lockedL) { _lockedL = true; _flashL = 1f; }
            else if (left < CueRearmThreshold) _lockedL = false;
            _flashL = Mathf.MoveTowards(_flashL, 0f, dt / 0.25f);

            if (_dual)
            {
                if (right >= 1f && !_lockedR) { _lockedR = true; _flashR = 1f; }
                else if (right < CueRearmThreshold) _lockedR = false;
                _flashR = Mathf.MoveTowards(_flashR, 0f, dt / 0.25f);
            }
            else
            {
                _flashR = 0f;
                _lockedR = false;
            }

            _root.transform.localScale = Vector3.one * (scale * (1f + 0.06f * Mathf.Sin(Mathf.Max(_flashL, _flashR) * Mathf.PI)));
            if (_dual)
            {
                if (_left)
                {
                    _left.fillAmount = Mathf.Clamp01(left) * 0.5f;
                    _left.color = Color32.Lerp(_baseLeftColor, FlashWhite, _flashL * 0.78f);
                }
                if (_right)
                {
                    _right.fillAmount = Mathf.Clamp01(right) * 0.5f;
                    _right.color = Color32.Lerp(_baseRightColor, FlashWhite, _flashR * 0.78f);
                }
            }
            else if (_left)
            {
                _left.fillAmount = Mathf.Clamp01(left);
                _left.color = Color32.Lerp(_baseLeftColor, FlashWhite, _flashL * 0.78f);
            }
        }

        internal void Hide()
        {
            if (!_root) return;
            _flashL = _flashR = 0f;
            _lockedL = _lockedR = false;
            if (_root.activeSelf) _root.SetActive(false);
            if (_left)
            {
                _left.fillAmount = 0f;
                _left.color = _baseLeftColor;
            }
            if (_right)
            {
                _right.fillAmount = 0f;
                _right.color = _baseRightColor;
            }
        }
    }

    private sealed class Plate
    {
        private static readonly Color32 NormalClockColor = new(255, 255, 255, 255);
        private static readonly Color32 OneMinuteClockColor = new(255, 178, 56, 255);
        private static readonly Color32 TenSecondClockColor = new(255, 72, 72, 255);

        internal readonly MusicSelectMonitor Monitor;
        internal readonly Transform MusicChainRoot;
        internal bool SuppressBottomUi { get; private set; }
        internal bool IsAlive => _root && _face;
        private readonly GameObject _root, _clock;
        private readonly Image _face;
        private readonly HoldRing _ring;
        private readonly Text _time;
        private Offer _offer;
        private float _since;
        private float _press;
        private float _lockPulse;
        private bool _lockArmed;
        private int _second = -1;

        internal Plate(MusicSelectMonitor monitor)
        {
            Monitor = monitor;
            MusicChainRoot = (MusicChainListField?.GetValue(monitor) as Component)?.transform;
            var main = monitor.transform.Find("Canvas/Main") ?? throw new MissingMemberException("MusicSelectMonitor Canvas/Main");
            _root = Child(main, "SinmaiDualSide.PlateRoot", Vector2.zero);
            var front = _root.AddComponent<Canvas>();
            front.overrideSorting = true;
            front.sortingLayerID = main.GetComponentInParent<Canvas>().sortingLayerID;
            front.sortingOrder = 32000;
            // Ring sits immediately behind the button sprite so the button's white sticker edge cleanly masks the inner rim.
            _ring = new HoldRing(_root.transform, new Vector2(0, PlateAtY), dual: true, singleSide: 0);
            _face = Child(_root.transform, "Plate", new Vector2(0, PlateAtY)).AddComponent<Image>();
            _face.raycastTarget = false;
            ((RectTransform)_face.transform).sizeDelta = new Vector2(300f, 96f);
            _clock = Child(_root.transform, "Clock", new Vector2(0, ClockY));
            var pill = _clock.AddComponent<Image>();
            pill.sprite = Capsule(352, 116, 5f, ClockFillColor, CapsuleEdgeColor);
            pill.raycastTarget = false;
            ((RectTransform)_clock.transform).sizeDelta = new Vector2(176, 58);
            var timeGo = Child(_clock.transform, "Time", new Vector2(0, 1f));
            _time = timeGo.AddComponent<Text>();
            _time.font = ClockFont();
            _time.fontSize = 42;
            _time.fontStyle = FontStyle.Bold;
            _time.alignment = TextAnchor.MiddleCenter;
            _time.horizontalOverflow = HorizontalWrapMode.Overflow;
            _time.verticalOverflow = VerticalWrapMode.Overflow;
            _time.raycastTarget = false;
            var outline = timeGo.AddComponent<Outline>();
            outline.effectColor = new Color32(12, 24, 52, 220);
            outline.effectDistance = new Vector2(2f, -2f);
            ((RectTransform)_time.transform).sizeDelta = new Vector2(176, 58);
        }

        internal void Hide()
        {
            _press = 0f;
            _lockPulse = 0f;
            _lockArmed = false;
            if (_face) _face.color = FaceNormalColor;
            SetSuppressBottomUi(false);
            _ring.Hide();
            if (_root) _root.SetActive(false);
        }

        internal void Show(Offer offer, bool allowClock, float leftProgress, float rightProgress, float localProgress, bool localHolding)
        {
            if (!_root || !_face) return;
            var runs = allowClock && GameManager.IsFreedomMode && GameManager.IsFreedomCountDown;
            var left = runs ? GameManager.GetFreedomModeMSec() : 0;
            var showClock = left > 0;
            var showPlate = offer != Offer.None;
            if (!showPlate && !showClock)
            {
                _offer = Offer.None;
                _press = 0f;
                _lockPulse = 0f;
                _lockArmed = false;
                _face.color = FaceNormalColor;
                _ring.Hide();
                _root.SetActive(false);
                return;
            }

            _root.SetActive(true);
            _face.gameObject.SetActive(showPlate);
            if (showPlate)
            {
                if (_offer != offer)
                {
                    _offer = offer;
                    _since = Time.unscaledTime;
                    _face.sprite = Face(offer);
                }
                var dt = Mathf.Min(Time.unscaledDeltaTime, 0.1f);
                var scale = StepPressScale(_since, localProgress, localHolding, dt, ref _press, ref _lockPulse, ref _lockArmed);
                _face.transform.localScale = Vector3.one * scale;
                _face.color = Color32.Lerp(FaceNormalColor, FacePressedColor, _press);
                _ring.Update(leftProgress, rightProgress, scale, dt);
            }
            else
            {
                _offer = Offer.None;
                _press = 0f;
                _lockPulse = 0f;
                _lockArmed = false;
                _face.color = FaceNormalColor;
                _ring.Hide();
            }

            if (_clock) _clock.SetActive(showClock);
            if (!showClock || !_time) return;
            var totalSec = left * 0.001;
            var second = (int)totalSec;
            if (second == _second) return;
            _second = second;
            _time.text = $"{second / 60}:{second % 60:00}";
            _time.color = totalSec <= 11.0 ? TenSecondClockColor : totalSec <= 60.0 ? OneMinuteClockColor : NormalClockColor;
        }

        internal void SetSuppressBottomUi(bool suppress)
        {
            if (SuppressBottomUi == suppress) return;
            SuppressBottomUi = suppress;
            if (!MusicChainRoot || CardCopyrightImageField == null) return;
            foreach (var card in MusicChainRoot.GetComponentsInChildren<MusicChainCardObejct>(true))
            {
                if (CardCopyrightImageField.GetValue(card) is not RawImage img) continue;
                var holder = img.transform.parent;
                if (holder == null) continue;
                var want = !suppress && img.texture != null;
                if (holder.gameObject.activeSelf != want) holder.gameObject.SetActive(want);
            }
        }
    }

    private sealed class IdlePlate
    {
        internal readonly PleaseWaitMonitor Monitor;
        internal bool IsAlive => _root && _face;
        private readonly GameObject _root;
        private readonly Image _face;
        private readonly HoldRing _ring;
        private bool _visible;
        private float _since;
        private float _press;
        private float _lockPulse;
        private bool _lockArmed;

        internal IdlePlate(PleaseWaitMonitor monitor, int side)
        {
            Monitor = monitor;
            var main = GetPleaseWaitMain(monitor) ?? throw new MissingMemberException("PleaseWaitMonitor Main");
            _root = Child(main, "SinmaiDualSide.IdlePlateRoot", Vector2.zero);
            var front = _root.AddComponent<Canvas>();
            front.overrideSorting = true;
            var parentCanvas = main.GetComponentInParent<Canvas>();
            if (parentCanvas != null) front.sortingLayerID = parentCanvas.sortingLayerID;
            front.sortingOrder = 32000;

            _ring = new HoldRing(_root.transform, new Vector2(0, PlateAtY), dual: false, singleSide: side);
            _face = Child(_root.transform, "Plate", new Vector2(0, PlateAtY)).AddComponent<Image>();
            _face.raycastTarget = false;
            _face.sprite = Face(Offer.Apart);
            ((RectTransform)_face.transform).sizeDelta = new Vector2(300f, 96f);
            _root.SetActive(false);
        }

        internal void Hide()
        {
            _visible = false;
            _press = 0f;
            _lockPulse = 0f;
            _lockArmed = false;
            if (_face) _face.color = FaceNormalColor;
            _ring.Hide();
            if (_root) _root.SetActive(false);
        }

        internal void Show(float progress, bool localHolding)
        {
            if (!_root || !_face) return;
            if (!_visible)
            {
                _visible = true;
                _since = Time.unscaledTime;
                _root.SetActive(true);
            }
            var dt = Mathf.Min(Time.unscaledDeltaTime, 0.1f);
            var scale = StepPressScale(_since, progress, localHolding, dt, ref _press, ref _lockPulse, ref _lockArmed);
            _face.transform.localScale = Vector3.one * scale;
            _face.color = Color32.Lerp(FaceNormalColor, FacePressedColor, _press);
            _ring.Update(progress, 0f, scale, dt);
        }
    }
}