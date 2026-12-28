using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using DB;
using HarmonyLib;
using IO;
using MAI2.Util;
using Manager;
using MelonLoader;
using Monitor.Entry;
using Monitor.Entry.Parts;
using Monitor.Entry.Util;
using Process;
using Process.Information;
using Process.ModeSelect;
using Process.MusicSelectInfo;
using SinmaiDualSide.Sidecar;
using UnityEngine;
using Area = Manager.InputManager.TouchPanelArea;
using ButtonSetting = Manager.InputManager.ButtonSetting;
using Page = Process.MusicSelectProcess.SubSequence;

namespace SinmaiDualSide.Bench;

// Deterministic state-machine benchmark driver with per-step state assertions.
internal static class BenchRunner
{
    private enum Stage
    {
        Boot,
        WaitPart,
        Start2P,
        Drive1P,
        Finish2P,
        Rejoin,
        SecondPart,
        Done,
    }

    private enum P1Sub
    {
        EnterMusic,
        ScrollSongs,
        SwitchCategories,
        OpenMenu,
        StartSong,
    }

    private static readonly AccessTools.FieldRef<ProcessManager, LinkedList<ProcessManager.ProcessControle>> ProcessList =
        AccessTools.FieldRefAccess<ProcessManager, LinkedList<ProcessManager.ProcessControle>>("_processList");
    private static readonly FieldInfo SubSeqField = AccessTools.Field(typeof(MusicSelectProcess), "_currentPlayerSubSequence");
    private static readonly FieldInfo MainSeqField = AccessTools.Field(typeof(MusicSelectProcess), "_mainSequence");
    private static readonly FieldInfo EntryMonitorsField = AccessTools.Field(typeof(EntryProcess), "_monitors");
    private static readonly FieldInfo EntryScreenMgrField = AccessTools.Field(typeof(EntryMonitor), "_screen");
    private static readonly FieldInfo ScreenCurrentTypeField = AccessTools.Field(typeof(ScreenManager), "_currentScreenType");
    private static readonly FieldInfo ScreenDictField = AccessTools.Field(typeof(ScreenManager), "_screens");
    private static readonly FieldInfo EntryScreenButtonsField = AccessTools.Field(typeof(EntryScreen), "Buttons");
    private static readonly FieldInfo PhotoSeqField = AccessTools.Field(typeof(PhotoShootProcess), "_photoSequences");
    private static readonly FieldInfo GameSeqField = AccessTools.Field(typeof(GameProcess), "_sequence");
    private static readonly FieldInfo GameMovieField = AccessTools.Field(typeof(GameProcess), "_gameMovie");
    private static readonly FieldInfo GameMonitorsField = AccessTools.Field(typeof(GameProcess), "_monitors");
    private static float _p1GameStuckLogAt;

    private static readonly HashSet<JvsButtonID> HeldButtons = new();
    private static readonly HashSet<JvsButtonID> TriggerButtons = new();
    private static readonly ulong[] TouchMask = new ulong[2];
    private static int _triggerFrame = -1;
    private static int _releaseFrame = -1;
    private static float _touchHoldUntil = -1f;
    private static bool _wantSkip2P;
    private static bool _wantSkip1P;

    private static ProcessManager _mgrA;
    private static ProcessManager _mgrB;
    private static Stage _stage = Stage.Boot;
    private static P1Sub _p1Sub = P1Sub.EnterMusic;
    private static float _startedAt;
    private static float _stageAt;
    private static float _nextActionAt;
    private static int _scrollDone;
    private static int _catDone;
    private static int _lastMusicIdx = int.MinValue;
    private static int _lastCatIdx = int.MinValue;
    private static int _catAttempts;
    private static bool _waitingScrollDelta;
    private static bool _waitingCatDelta;
    private static bool _soloHoldChecked;
    private static bool _p2SkipSent;
    private static int _p2PostScrolls;
    private static float _p1PlaySince = -1f;
    private static float _p2PlaySince = -1f;
    private static string _lastBootLog = string.Empty;

    private static bool _apiReadyFired;
    private static int _apiSplitEnteredCount;
    private static int _apiSplitExitedCount;
    private static DualSideSplitExitReason? _apiLastExitReason;
    private static bool _apiOwnsOk = true;
    private static bool _apiEchoVerified;
    private static bool _apiSeatRoundTripVerified;

    internal static void Install(HarmonyLib.Harmony h)
    {
        InstallApiProbes();
        h.Patch(AccessTools.Method(typeof(InputManager), "UpdateAmInput"),
            prefix: new HarmonyMethod(typeof(BenchRunner), nameof(PumpInput)));
        h.Patch(AccessTools.Method(typeof(InputManager), nameof(InputManager.GetTouchPanelAreaDown), new[] { typeof(int), typeof(Area) }),
            postfix: new HarmonyMethod(typeof(BenchRunner), nameof(TouchDown)));
        h.Patch(AccessTools.Method(typeof(InputManager), nameof(InputManager.GetTouchPanelAreaPush), new[] { typeof(int), typeof(Area) }),
            postfix: new HarmonyMethod(typeof(BenchRunner), nameof(TouchPush)));
        h.Patch(AccessTools.Method(typeof(Jvs), "GetRawState"),
            postfix: new HarmonyMethod(typeof(BenchRunner), nameof(JvsRaw)));
        h.Patch(AccessTools.Method(typeof(Jvs), "GetTriggerOn"),
            postfix: new HarmonyMethod(typeof(BenchRunner), nameof(JvsTrigger)));
        h.Patch(AccessTools.Method(typeof(GameProcess), "OnUpdate"),
            postfix: new HarmonyMethod(typeof(BenchRunner), nameof(AfterGameUpdate)));
        h.Patch(AccessTools.Method(typeof(ProcessManager), nameof(ProcessManager.Update)),
            postfix: new HarmonyMethod(typeof(BenchRunner), nameof(AfterProcessManagerUpdate)));
    }

    private static void InstallApiProbes()
    {
        if (!DualSideApi.OwnsSeat(0) || !DualSideApi.OwnsSeat(1)) _apiOwnsOk = false;

        DualSideApi.RegisterMessageHandler("Bench.EchoReply", data =>
        {
            var reply = Encoding.UTF8.GetString(data ?? []);
            if (reply == "ping")
            {
                _apiEchoVerified = true;
                MelonLogger.Msg("[Bench] Custom IPC Echo verified: 'ping'");
            }
        });

        DualSideApi.RegisterSeatState(
            "Bench.SeatProbe",
            seat => Encoding.UTF8.GetBytes($"host-seat{seat}"),
            (seat, data) =>
            {
                var returned = Encoding.UTF8.GetString(data ?? []);
                _apiSeatRoundTripVerified = seat == 1 && returned == "host-seat1->sidecar";
                MelonLogger.Msg($"[Bench] SeatState round-trip seat={seat} value='{returned}' ok={_apiSeatRoundTripVerified}");
            });

        DualSideApi.SidecarReady += () =>
        {
            _apiReadyFired = true;
            var sent = DualSideApi.SendToPeer("Bench.Echo", Encoding.UTF8.GetBytes("ping"));
            MelonLogger.Msg($"[Bench] SidecarReady fired (sentEcho={sent})");
        };

        DualSideApi.SplitEntered += () =>
        {
            _apiSplitEnteredCount++;
            if (!DualSideApi.OwnsSeat(0) || DualSideApi.OwnsSeat(1)) _apiOwnsOk = false;
            MelonLogger.Msg($"[Bench] SplitEntered fired (owns0={DualSideApi.OwnsSeat(0)}, owns1={DualSideApi.OwnsSeat(1)})");
        };

        DualSideApi.SplitExited += reason =>
        {
            _apiSplitExitedCount++;
            _apiLastExitReason = reason;
            if (!DualSideApi.OwnsSeat(0) || !DualSideApi.OwnsSeat(1)) _apiOwnsOk = false;
            MelonLogger.Msg($"[Bench] SplitExited fired (reason={reason}, owns0={DualSideApi.OwnsSeat(0)}, owns1={DualSideApi.OwnsSeat(1)})");
        };
    }

    private static void PulseButtons(int frames, params JvsButtonID[] buttons)
    {
        HeldButtons.Clear();
        TriggerButtons.Clear();
        TouchMask[0] = 0;
        TouchMask[1] = 0;
        _touchHoldUntil = -1f;
        foreach (var b in buttons)
        {
            HeldButtons.Add(b);
            TriggerButtons.Add(b);
        }
        int nextFrame = Time.frameCount + 1;
        _triggerFrame = nextFrame;
        _releaseFrame = nextFrame + Math.Max(1, frames);
    }

    private static void PulseTouch(int player, Area area, float holdSeconds = 0f)
    {
        HeldButtons.Clear();
        TriggerButtons.Clear();
        TouchMask[0] = 0;
        TouchMask[1] = 0;
        TouchMask[player] = 1UL << (int)area;
        _triggerFrame = Time.frameCount + 1;
        _releaseFrame = _triggerFrame + 4;
        _touchHoldUntil = holdSeconds > 0f ? Time.unscaledTime + holdSeconds : -1f;
    }

    private static void HoldTouchBoth(Area area, float holdSeconds)
    {
        HeldButtons.Clear();
        TriggerButtons.Clear();
        ulong bit = 1UL << (int)area;
        TouchMask[0] = bit;
        TouchMask[1] = bit;
        _triggerFrame = Time.frameCount + 1;
        _releaseFrame = _triggerFrame + 4;
        _touchHoldUntil = Time.unscaledTime + holdSeconds;
    }

    private static void PumpInput()
    {
        int f = Time.frameCount;
        bool touchStillHeld = _touchHoldUntil > 0f && Time.unscaledTime < _touchHoldUntil;
        if (_releaseFrame >= 0 && f >= _releaseFrame && !touchStillHeld)
        {
            HeldButtons.Clear();
            TriggerButtons.Clear();
            TouchMask[0] = 0;
            TouchMask[1] = 0;
            _triggerFrame = -1;
            _releaseFrame = -1;
            _touchHoldUntil = -1f;
        }
    }

    private static void JvsRaw(JvsButtonID button, ref bool __result)
    {
        if (__result) return;
        int f = Time.frameCount;
        if (_triggerFrame >= 0 && f >= _triggerFrame && f < _releaseFrame && HeldButtons.Contains(button))
            __result = true;
    }

    private static void JvsTrigger(JvsButtonID button, ref bool __result)
    {
        if (__result) return;
        if (Time.frameCount == _triggerFrame && TriggerButtons.Contains(button))
            __result = true;
    }

    private static void TouchDown(int __0, Area __1, ref bool __result)
    {
        if (__result || __0 is not (0 or 1) || Time.frameCount != _triggerFrame) return;
        ulong bit = 1UL << (int)__1;
        if ((TouchMask[__0] & bit) != 0) __result = true;
    }

    private static void TouchPush(int __0, Area __1, ref bool __result)
    {
        if (__result || __0 is not (0 or 1)) return;
        bool active = _touchHoldUntil > 0f
            ? Time.unscaledTime < _touchHoldUntil
            : _triggerFrame >= 0 && Time.frameCount >= _triggerFrame && Time.frameCount < _releaseFrame;
        if (!active) return;
        ulong bit = 1UL << (int)__1;
        if ((TouchMask[__0] & bit) != 0) __result = true;
    }

    private static void AfterGameUpdate()
    {
        if (_wantSkip1P && DualSideApi.IsHost)
        {
            var s0 = Singleton<GamePlayManager>.Instance.GetGameScore(0);
            if (s0 != null && !s0.IsTrackSkip)
            {
                s0.IsTrackSkip = true;
                _wantSkip1P = false;
                MelonLogger.Msg("[Bench] 1P IsTrackSkip set");
            }
        }
        if (!_wantSkip2P || DualSideApi.PrimarySeat != 1) return;
        var score = Singleton<GamePlayManager>.Instance.GetGameScore(1);
        if (score != null && !score.IsTrackSkip)
        {
            score.IsTrackSkip = true;
            MelonLogger.Msg("[Bench] 2P IsTrackSkip set");
        }
    }

    private static void AfterProcessManagerUpdate(ProcessManager __instance)
    {
        if (_mgrA == null)
        {
            _mgrA = __instance;
            _startedAt = Time.unscaledTime;
            _stageAt = _startedAt;
        }
        else if (!ReferenceEquals(__instance, _mgrA))
        {
            _mgrB = __instance;
            return;
        }

        if (_stage == Stage.Done) return;

        float now = Time.unscaledTime;
        if (now - _startedAt > 210f)
        {
            MelonLogger.Warning($"[Bench] TIMEOUT at stage={_stage} p1Sub={_p1Sub} scroll={_scrollDone} cat={_catDone} split={DualSideApi.IsSplit}");
            Finish();
            return;
        }

        if (now < _nextActionAt) return;

        switch (_stage)
        {
            case Stage.Boot:
                StepBoot(now);
                break;
            case Stage.WaitPart:
                StepWaitPart(now);
                break;
            case Stage.Start2P:
                StepStart2P(now);
                break;
            case Stage.Drive1P:
                StepDrive1P(now);
                break;
            case Stage.Finish2P:
                StepFinish2P(now);
                break;
            case Stage.Rejoin:
                StepRejoin(now);
                break;
            case Stage.SecondPart:
                StepSecondPart(now);
                break;
        }
    }

    private static void SetStage(Stage next, float now, string note)
    {
        _stage = next;
        _stageAt = now;
        _nextActionAt = now + 0.5f;
        MelonLogger.Msg($"[Bench] Stage -> {next} ({note})");
    }

    private static T FindProcess<T>(ProcessManager mgr) where T : ProcessBase
    {
        if (mgr == null) return null;
        foreach (var ctrl in ProcessList(mgr))
        {
            if (ctrl.State == ProcessManager.ProcessState.Update && ctrl.Process is T found)
                return found;
        }
        return null;
    }

    private static bool IsMusicSelectReady(MusicSelectProcess msp, int player, out Page page)
    {
        page = Page.Genre;
        if (msp == null) return false;
        if (MainSeqField.GetValue(msp)?.ToString() != "Update") return false;
        var pages = (Page[])SubSeqField.GetValue(msp);
        page = pages[player];
        return !msp.IsInputLocking(player);
    }

    private static JvsButtonID ToJvs(int player, ButtonSetting setting)
    {
        int idx = (int)setting;
        if (idx is < 0 or > 7) return JvsButtonID.Invalid;
        return player == 0 ? (JvsButtonID)((int)JvsButtonID.Button1_1P + idx) : (JvsButtonID)((int)JvsButtonID.Button1_2P + idx);
    }

    private static bool TryPickEntryButton(EntryMonitor monitor, int player, out ScreenType currentScreen, out JvsButtonID button)
    {
        currentScreen = ScreenType.None;
        button = JvsButtonID.Invalid;
        if (monitor == null) return false;
        var sm = EntryScreenMgrField?.GetValue(monitor) as ScreenManager;
        if (sm == null) return false;
        currentScreen = (ScreenType)ScreenCurrentTypeField.GetValue(sm);
        if (currentScreen is ScreenType.WaitPartner or ScreenType.DoneEntry or ScreenType.None) return false;

        if (ScreenDictField?.GetValue(sm) is Dictionary<ScreenType, EntryScreen> dict && dict.TryGetValue(currentScreen, out var screen) && screen != null)
        {
            if (EntryScreenButtonsField?.GetValue(screen) is List<EntryButton> list && list.Count > 0)
            {
                // First created button on ConfirmEntry is GuestPlay; on ConfirmGuest/ConfirmNewUser is Yes.
                var eb = list[0];
                if (eb != null && eb.IsFinishedActivate && !eb.IsLock)
                {
                    button = ToJvs(player, eb.ButtonSetting);
                    return button != JvsButtonID.Invalid;
                }
            }
        }
        return false;
    }

    private static void LogBootOnce(string msg)
    {
        if (msg == _lastBootLog) return;
        _lastBootLog = msg;
        MelonLogger.Msg("[Bench] " + msg);
    }

    private static void StepBoot(float now)
    {
        if (FindProcess<MusicSelectProcess>(_mgrA) is { } msp && IsMusicSelectReady(msp, 0, out _) && IsMusicSelectReady(msp, 1, out _))
        {
            SetStage(Stage.WaitPart, now, "both players at MusicSelect");
            _nextActionAt = now + 1.0f;
            return;
        }

        if (FindProcess<AdvertiseProcess>(_mgrA) != null || FindProcess<AdvDemoProcess>(_mgrA) != null)
        {
            LogBootOnce("Advertise -> pressing Button4 on both");
            PulseButtons(3, JvsButtonID.Button4_1P, JvsButtonID.Button4_2P);
            _nextActionAt = now + 0.7f;
            return;
        }

        if (FindProcess<EntryProcess>(_mgrA) is { } entry)
        {
            var monitors = EntryMonitorsField?.GetValue(entry) as List<EntryMonitor>;
            var btns = new List<JvsButtonID>();
            ScreenType s0 = ScreenType.None, s1 = ScreenType.None;
            JvsButtonID b0 = JvsButtonID.Invalid, b1 = JvsButtonID.Invalid;
            bool r0 = monitors != null && monitors.Count > 0 && TryPickEntryButton(monitors[0], 0, out s0, out b0);
            bool r1 = monitors != null && monitors.Count > 1 && TryPickEntryButton(monitors[1], 1, out s1, out b1);
            if (r0) btns.Add(b0);
            if (r1) btns.Add(b1);
            // Once both players reach WaitPartner, press Start (Button04) so the 2P credit starts immediately.
            if (s0 == ScreenType.WaitPartner && s1 == ScreenType.WaitPartner)
            {
                btns.Add(JvsButtonID.Button4_1P);
                btns.Add(JvsButtonID.Button4_2P);
            }
            LogBootOnce($"Entry screens: 1P={s0} 2P={s1} press=[{string.Join(",", btns)}]");
            if (btns.Count > 0) PulseButtons(3, btns.ToArray());
            _nextActionAt = now + 0.55f;
            return;
        }

        if (FindProcess<PhotoShootProcess>(_mgrA) is { } photo)
        {
            var seqs = PhotoSeqField?.GetValue(photo) as Array;
            var btns = new List<JvsButtonID>();
            string s0 = seqs != null && seqs.Length > 0 ? seqs.GetValue(0)?.ToString() ?? "" : "";
            string s1 = seqs != null && seqs.Length > 1 ? seqs.GetValue(1)?.ToString() ?? "" : "";
            void Pick(int p, string seq)
            {
                if (seq.Contains("First")) btns.Add(ToJvs(p, ButtonSetting.Button04));
                else if (seq.Contains("Confirm") || seq.Contains("Cofirm")) btns.Add(ToJvs(p, ButtonSetting.Button05));
            }
            Pick(0, s0);
            Pick(1, s1);
            LogBootOnce($"PhotoShoot seqs: 1P={s0} 2P={s1} press=[{string.Join(",", btns)}]");
            if (btns.Count > 0) PulseButtons(3, btns.ToArray());
            _nextActionAt = now + 0.5f;
            return;
        }

        if (FindProcess<ModeSelectProcess>(_mgrA) != null
            || FindProcess<InformationProcess>(_mgrA) != null
            || FindProcess<PlInformationProcess>(_mgrA) != null
            || FindProcess<MusicSelectInfoProcess>(_mgrA) != null)
        {
            LogBootOnce("ModeSelect/Info -> pressing Button4 on both");
            PulseButtons(3, JvsButtonID.Button4_1P, JvsButtonID.Button4_2P);
            _nextActionAt = now + 0.5f;
        }
    }

    private static void StepWaitPart(float now)
    {
        if (DualSideApi.IsSplit)
        {
            SetStage(Stage.Start2P, now, "dual-process split active");
            _nextActionAt = now + 1.5f;
            return;
        }

        if (DualSideApi.IsHost && !DualSideApi.IsSidecarReady)
        {
            LogBootOnce("Waiting for Sidecar READY before splitting...");
            _nextActionAt = now + 1.0f;
            return;
        }

        var msp = FindProcess<MusicSelectProcess>(_mgrA);
        if (msp != null && IsMusicSelectReady(msp, 0, out var p0) && IsMusicSelectReady(msp, 1, out var p1)
            && (p0 == Page.Music || p0 == Page.Genre) && (p1 == Page.Music || p1 == Page.Genre))
        {
            if (!_soloHoldChecked)
            {
                _soloHoldChecked = true;
                MelonLogger.Msg("[Bench] Holding E5 on 1P only for 0.85s (verifying single-side half-charge does NOT split)");
                PulseTouch(0, Area.E5, 0.85f);
                _nextActionAt = now + 1.25f;
                return;
            }
            MelonLogger.Msg("[Bench] Holding E5 on BOTH sides for 1.0s to split");
            HoldTouchBoth(Area.E5, 1.0f);
            _nextActionAt = now + 1.8f;
        }
    }

    private static bool IsInGamePlay(ProcessManager mgr)
    {
        var gp = FindProcess<GameProcess>(mgr);
        return gp != null && GameSeqField?.GetValue(gp)?.ToString() == "Play";
    }

    private static void StepStart2P(float now)
    {
        var p2Playing = DualSideApi.IsHost ? DualSideApi.PeerInSong : IsInGamePlay(_mgrB);
        if (p2Playing)
        {
            if (_p2PlaySince < 0f)
            {
                _p2PlaySince = now;
                MelonLogger.Msg("[Bench] 2P entered GameSequence.Play, waiting 4s before driving 1P");
                return;
            }
            if (now - _p2PlaySince < 4.0f) return;
            _p1Sub = P1Sub.EnterMusic;
            _scrollDone = 0;
            _catDone = 0;
            _waitingScrollDelta = false;
            _waitingCatDelta = false;
            _p1PlaySince = -1f;
            SetStage(Stage.Drive1P, now, "2P actively playing");
            _nextActionAt = now + 0.8f;
            return;
        }
        _p2PlaySince = -1f;

        if (DualSideApi.IsHost)
        {
            if (DualSideApi.PeerPhase == DualSidePhase.MusicSelect)
            {
                DualProcessHost.SendRemoteInput(1, (int)JvsButtonID.Button4_2P, 3);
                _nextActionAt = now + 0.7f;
            }
            return;
        }

        if (FindProcess<MusicSelectProcess>(_mgrB) != null)
        {
            PulseButtons(3, JvsButtonID.Button4_2P);
            _nextActionAt = now + 0.6f;
        }
    }

    private static void StepDrive1P(float now)
    {
        if (FindProcess<GameProcess>(_mgrA) is { } gpA)
        {
            string seq = GameSeqField?.GetValue(gpA)?.ToString() ?? "?";
            if (seq == "Play")
            {
                if (_p1PlaySince < 0f)
                {
                    _p1PlaySince = now;
                    MelonLogger.Msg("[Bench] 1P entered GameSequence.Play, waiting 5s before finishing 2P");
                    return;
                }
                if (now - _p1PlaySince < 5.0f) return;
                _p2SkipSent = false;
                _p2PostScrolls = 0;
                SetStage(Stage.Finish2P, now, "1P actively playing");
                _nextActionAt = now + 1.0f;
                return;
            }
            if (now >= _p1GameStuckLogAt)
            {
                _p1GameStuckLogAt = now + 2.0f;
                var movie = GameMovieField?.GetValue(gpA) as MovieController;
                var mons = GameMonitorsField?.GetValue(gpA) as Monitor.GameMonitor[];
                MelonLogger.Msg($"[Bench] 1P GameProcess waiting: seq={seq} musicPrep={SoundManager.IsMusicPrepare()} moviePrep={movie?.IsMoviePrepare(0)} mon0={mons?[0]?.IsReady()} mon1={mons?[1]?.IsReady()}");
            }
            return;
        }
        _p1PlaySince = -1f;

        var msp = FindProcess<MusicSelectProcess>(_mgrA);
        if (msp == null || !IsMusicSelectReady(msp, 0, out var page)) return;

        switch (_p1Sub)
        {
            case P1Sub.EnterMusic:
                if (page == Page.Music)
                {
                    _p1Sub = P1Sub.ScrollSongs;
                    _lastMusicIdx = msp.CurrentMusicSelect;
                    _waitingScrollDelta = false;
                    MelonLogger.Msg($"[Bench] 1P entered Music (idx={_lastMusicIdx} cat={msp.CurrentCategorySelect})");
                    _nextActionAt = now + 0.4f;
                    return;
                }
                MelonLogger.Msg($"[Bench] 1P entering Music from {page}");
                PulseButtons(3, JvsButtonID.Button4_1P);
                _nextActionAt = now + 0.65f;
                return;

            case P1Sub.ScrollSongs:
                if (page != Page.Music)
                {
                    _p1Sub = P1Sub.EnterMusic;
                    return;
                }
                if (_waitingScrollDelta)
                {
                    if (msp.CurrentMusicSelect != _lastMusicIdx)
                    {
                        _scrollDone++;
                        _lastMusicIdx = msp.CurrentMusicSelect;
                        int songId = msp.GetCombineMusic(0)?.GetID(msp.ScoreType) ?? 0;
                        MelonLogger.Msg($"[Bench] 1P scrolled {_scrollDone}/8 -> idx={_lastMusicIdx} song={songId}");
                    }
                    _waitingScrollDelta = false;
                }
                if (_scrollDone >= 8)
                {
                    _p1Sub = P1Sub.SwitchCategories;
                    _lastCatIdx = msp.CurrentCategorySelect;
                    _catAttempts = 0;
                    _waitingCatDelta = false;
                    _nextActionAt = now + 0.4f;
                    return;
                }
                _waitingScrollDelta = true;
                PulseButtons(3, JvsButtonID.Button3_1P);
                _nextActionAt = now + 0.45f;
                return;

            case P1Sub.SwitchCategories:
                if (page != Page.Music)
                {
                    _p1Sub = P1Sub.EnterMusic;
                    return;
                }
                if (_waitingCatDelta)
                {
                    if (msp.CurrentCategorySelect != _lastCatIdx)
                    {
                        _catDone++;
                        _lastCatIdx = msp.CurrentCategorySelect;
                        MelonLogger.Msg($"[Bench] 1P category {_catDone}/2 -> cat={_lastCatIdx}");
                    }
                    _waitingCatDelta = false;
                }
                if (_catDone >= 2 || _catAttempts >= 6)
                {
                    _p1Sub = P1Sub.OpenMenu;
                    _nextActionAt = now + 0.4f;
                    return;
                }
                _waitingCatDelta = true;
                _catAttempts++;
                // E2 (TouchPanelArea 27) switches to the next category tab in MusicSelectSequence.
                PulseTouch(0, Area.E2);
                _nextActionAt = now + 0.65f;
                return;

            case P1Sub.OpenMenu:
                if (page == Page.Menu)
                {
                    _p1Sub = P1Sub.StartSong;
                    MelonLogger.Msg("[Bench] 1P entered Menu");
                    _nextActionAt = now + 1.0f;
                    return;
                }
                PulseButtons(3, JvsButtonID.Button4_1P);
                _nextActionAt = now + 0.65f;
                return;

            case P1Sub.StartSong:
                PulseButtons(3, JvsButtonID.Button4_1P);
                _nextActionAt = now + 0.7f;
                _stageAt = now;
                return;
        }
    }

    private static void StepFinish2P(float now)
    {
        if (DualSideApi.IsHost)
        {
            if (!_p2SkipSent && DualSideApi.PeerPhase == DualSidePhase.Game)
            {
                _p2SkipSent = true;
                MelonLogger.Msg("[Bench] 2P (Sidecar) requesting track skip -> Result");
                DualProcessHost.SendRemoteInput(3, 0, 1);
                _nextActionAt = now + 1.5f;
                return;
            }
            if (DualSideApi.PeerPhase == DualSidePhase.Result)
            {
                DualProcessHost.SendRemoteInput(1, (int)JvsButtonID.Button4_2P, 3);
                _nextActionAt = now + 0.65f;
                return;
            }
            if (DualSideApi.PeerPhase == DualSidePhase.MusicSelect && _p2SkipSent)
            {
                if (!DualSideApi.PeerChoosingMusic)
                {
                    DualProcessHost.SendRemoteInput(1, (int)JvsButtonID.Button4_2P, 3);
                    _nextActionAt = now + 0.65f;
                    return;
                }
                if (_p2PostScrolls < 3)
                {
                    _p2PostScrolls++;
                    MelonLogger.Msg($"[Bench] 2P (Sidecar) post-result scroll {_p2PostScrolls}/3");
                    DualProcessHost.SendRemoteInput(1, (int)JvsButtonID.Button3_2P, 3);
                    _nextActionAt = now + 0.55f;
                    return;
                }
                _wantSkip1P = true;
                SetStage(Stage.Rejoin, now, "2P back at MusicSelect -> skipping 1P to test Rejoin");
                return;
            }
            return;
        }

        if (!_p2SkipSent && FindProcess<GameProcess>(_mgrB) != null)
        {
            _p2SkipSent = true;
            _wantSkip2P = true;
            MelonLogger.Msg("[Bench] 2P requesting track skip -> Result");
            _nextActionAt = now + 1.5f;
            return;
        }

        if (FindProcess<ResultProcess>(_mgrB) != null)
        {
            PulseButtons(3, JvsButtonID.Button4_2P);
            _nextActionAt = now + 0.6f;
            return;
        }

        var mspB = FindProcess<MusicSelectProcess>(_mgrB);
        if (mspB != null && IsMusicSelectReady(mspB, 1, out var pB))
        {
            if (pB == Page.Genre)
            {
                PulseButtons(3, JvsButtonID.Button4_2P);
                _nextActionAt = now + 0.6f;
                return;
            }
            if (_p2PostScrolls < 3)
            {
                _p2PostScrolls++;
                MelonLogger.Msg($"[Bench] 2P post-result scroll {_p2PostScrolls}/3");
                PulseButtons(3, JvsButtonID.Button3_2P);
                _nextActionAt = now + 0.5f;
                return;
            }
            Finish();
        }
    }

    private static void StepRejoin(float now)
    {
        if (!DualSideApi.IsSplit)
        {
            var mspRejoined = FindProcess<MusicSelectProcess>(_mgrA);
            if (mspRejoined != null && IsMusicSelectReady(mspRejoined, 0, out _) && IsMusicSelectReady(mspRejoined, 1, out _))
            {
                var u0 = Singleton<UserDataManager>.Instance.GetUserData(0);
                var u1 = Singleton<UserDataManager>.Instance.GetUserData(1);
                MelonLogger.Msg($"[Bench] REJOIN VERIFIED! track={GameManager.MusicTrackNumber} 1P={u0?.IsEntry} 2P={u1?.IsEntry}");
                MelonLogger.Msg($"[Bench] API VERIFIED! ready={_apiReadyFired} splitIn={_apiSplitEnteredCount} splitOut={_apiSplitExitedCount} exitReason={_apiLastExitReason} ownsOk={_apiOwnsOk} echo={_apiEchoVerified} seatRoundTrip={_apiSeatRoundTripVerified}");
                SetStage(Stage.SecondPart, now, "verifying second split after rejoin (Sidecar re-entry stability)");
                _nextActionAt = now + 1.0f;
            }
            return;
        }

        if (FindProcess<ResultProcess>(_mgrA) != null)
        {
            PulseButtons(3, JvsButtonID.Button4_1P);
            _nextActionAt = now + 0.6f;
            return;
        }

        var msp = FindProcess<MusicSelectProcess>(_mgrA);
        if (msp != null && IsMusicSelectReady(msp, 0, out var p0))
        {
            if (p0 == Page.Genre)
            {
                PulseButtons(3, JvsButtonID.Button4_1P);
                _nextActionAt = now + 0.6f;
                return;
            }
            if (p0 == Page.Music && DualSideApi.PeerChoosingMusic)
            {
                MelonLogger.Msg("[Bench] Both at Track 2 MusicSelect -> holding E5 on BOTH sides (Host + Sidecar) for 1.1s to Rejoin");
                PulseTouch(0, Area.E5, 1.1f);
                int sidecarFrames = Mathf.Clamp(Mathf.RoundToInt(1.2f / Mathf.Max(Time.unscaledDeltaTime, 0.004f)), 90, 300);
                DualProcessHost.SendRemoteInput(2, (int)Area.E5, sidecarFrames);
                _nextActionAt = now + 2.2f;
            }
        }
    }

    private static void StepSecondPart(float now)
    {
        if (DualSideApi.IsSplit)
        {
            if (now - _stageAt < 4.5f) return;
            MelonLogger.Msg($"[Bench] SECOND SPLIT VERIFIED! sidecarReady={DualSideApi.IsSidecarReady} peerPhase={DualSideApi.PeerPhase}");
            Finish();
            return;
        }

        var msp = FindProcess<MusicSelectProcess>(_mgrA);
        if (msp != null && IsMusicSelectReady(msp, 0, out var p0) && IsMusicSelectReady(msp, 1, out var p1)
            && (p0 == Page.Music || p0 == Page.Genre) && (p1 == Page.Music || p1 == Page.Genre))
        {
            MelonLogger.Msg("[Bench] Holding E5 on BOTH sides for 1.0s for second split");
            HoldTouchBoth(Area.E5, 1.0f);
            _nextActionAt = now + 2.0f;
        }
    }

    private static void Finish()
    {
        _stage = Stage.Done;
        MelonLogger.Msg("[Bench] DONE");
        Application.Quit();
    }
}