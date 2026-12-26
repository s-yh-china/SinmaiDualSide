using System;
using System.Collections.Generic;
using System.Reflection;
using DB;
using HarmonyLib;
using IO;
using MAI2.Util;
using Manager;
using MelonLoader;
using Process;
using Process.Information;
using Process.ModeSelect;
using Process.MusicSelectInfo;
using UnityEngine;
using Area = Manager.InputManager.TouchPanelArea;
using Page = Process.MusicSelectProcess.SubSequence;

namespace SinmaiDualSide.Bench;

// Deterministic state-machine driver that exercises split 1P/2P gameplay transitions and quits with a log marker.
internal static class BenchRunner
{
    private enum Stage
    {
        Boot,
        WaitPart,
        Start2P,
        Drive1P,
        Finish2P,
        Done,
    }

    private static readonly AccessTools.FieldRef<ProcessManager, LinkedList<ProcessManager.ProcessControle>> ProcessList =
        AccessTools.FieldRefAccess<ProcessManager, LinkedList<ProcessManager.ProcessControle>>("_processList");
    private static readonly FieldInfo SubSeqField = AccessTools.Field(typeof(MusicSelectProcess), "_currentPlayerSubSequence");
    private static readonly FieldInfo MainSeqField = AccessTools.Field(typeof(MusicSelectProcess), "_mainSequence");
    private static readonly FieldInfo EntryMonitorsField = AccessTools.Field(typeof(EntryProcess), "_monitors");

    private static readonly HashSet<JvsButtonID> HeldButtons = new();
    private static readonly HashSet<JvsButtonID> TriggerButtons = new();
    private static readonly ulong[] TouchMask = new ulong[2];
    private static int _holdFrames;
    private static bool _wantSkip2P;

    private static ProcessManager _mgrA;
    private static ProcessManager _mgrB;
    private static Stage _stage = Stage.Boot;
    private static float _startedAt;
    private static float _stageAt;
    private static float _nextActionAt;
    private static int _p1Step;
    private static bool _p2SkipSent;
    private static int _p2PostScrolls;

    internal static void Install(HarmonyLib.Harmony h)
    {
        h.Patch(AccessTools.Method(typeof(InputManager), "UpdateTouchPanel"),
            prefix: new HarmonyMethod(typeof(BenchRunner), nameof(PumpInput)));
        h.Patch(AccessTools.Method(typeof(InputManager), nameof(InputManager.GetTouchPanelAreaDown), new[] { typeof(int), typeof(Area) }),
            postfix: new HarmonyMethod(typeof(BenchRunner), nameof(TouchDown)));
        h.Patch(AccessTools.Method(typeof(Jvs), "GetRawState"),
            postfix: new HarmonyMethod(typeof(BenchRunner), nameof(JvsRaw)));
        h.Patch(AccessTools.Method(typeof(Jvs), "GetTriggerOn"),
            postfix: new HarmonyMethod(typeof(BenchRunner), nameof(JvsTrigger)));
        h.Patch(AccessTools.Method(typeof(GameProcess), "OnUpdate"),
            postfix: new HarmonyMethod(typeof(BenchRunner), nameof(AfterGameUpdate)));
        h.Patch(AccessTools.Method(typeof(ProcessManager), nameof(ProcessManager.Update)),
            postfix: new HarmonyMethod(typeof(BenchRunner), nameof(AfterProcessManagerUpdate)));
    }

    private static void PulseButtons(int frames, params JvsButtonID[] buttons)
    {
        HeldButtons.Clear();
        TriggerButtons.Clear();
        TouchMask[0] = 0;
        TouchMask[1] = 0;
        foreach (var b in buttons)
        {
            HeldButtons.Add(b);
            TriggerButtons.Add(b);
        }
        _holdFrames = frames;
    }

    private static void PulseTouch(int player, Area area, int frames = 4)
    {
        HeldButtons.Clear();
        TriggerButtons.Clear();
        TouchMask[0] = 0;
        TouchMask[1] = 0;
        TouchMask[player] = 1UL << (int)area;
        _holdFrames = frames;
    }

    private static void PumpInput()
    {
        if (_holdFrames <= 0)
        {
            HeldButtons.Clear();
            TriggerButtons.Clear();
            TouchMask[0] = 0;
            TouchMask[1] = 0;
            return;
        }
        _holdFrames--;
    }

    private static void TouchDown(int __0, Area __1, ref bool __result)
    {
        if (__result || __0 is not (0 or 1)) return;
        ulong bit = 1UL << (int)__1;
        if ((TouchMask[__0] & bit) == 0) return;
        TouchMask[__0] &= ~bit;
        __result = true;
    }

    private static void AfterGameUpdate()
    {
        if (!_wantSkip2P || DualSideApi.CurrentSide != 1) return;
        var score = Singleton<GamePlayManager>.Instance.GetGameScore(1);
        if (score != null && !score.IsTrackSkip)
        {
            score.IsTrackSkip = true;
            MelonLogger.Msg("[Bench] 2P IsTrackSkip set");
        }
    }

    private static void JvsRaw(JvsButtonID button, ref bool __result)
    {
        if (!__result && HeldButtons.Contains(button)) __result = true;
    }

    private static void JvsTrigger(JvsButtonID button, ref bool __result)
    {
        if (!__result && TriggerButtons.Remove(button)) __result = true;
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
            MelonLogger.Warning($"[Bench] TIMEOUT at stage={_stage} p1Step={_p1Step} split={DualSideApi.IsSplit}");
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

    private static void StepBoot(float now)
    {
        if (FindProcess<MusicSelectProcess>(_mgrA) is { } msp && IsMusicSelectReady(msp, 0, out _) && IsMusicSelectReady(msp, 1, out _))
        {
            SetStage(Stage.WaitPart, now, "both players at MusicSelect");
            _nextActionAt = now + 1.2f;
            return;
        }

        if (FindProcess<AdvertiseProcess>(_mgrA) != null || FindProcess<AdvDemoProcess>(_mgrA) != null)
        {
            PulseButtons(4, JvsButtonID.Button4_1P, JvsButtonID.Button4_2P);
            _nextActionAt = now + 0.8f;
            return;
        }

        if (FindProcess<EntryProcess>(_mgrA) is { } entry)
        {
            var users = Singleton<UserDataManager>.Instance;
            var monitors = EntryMonitorsField?.GetValue(entry) as List<Monitor.Entry.EntryMonitor>;
            bool p1Done = users.GetUserData(0).IsEntry || (monitors != null && monitors.Count > 0 && monitors[0].IsDecide);
            bool p2Done = users.GetUserData(1).IsEntry || (monitors != null && monitors.Count > 1 && monitors[1].IsDecide);
            var btns = new List<JvsButtonID>();
            if (!p1Done) btns.Add(JvsButtonID.Button4_1P);
            if (!p2Done) btns.Add(JvsButtonID.Button4_2P);
            if (btns.Count > 0) PulseButtons(4, btns.ToArray());
            _nextActionAt = now + 0.65f;
            return;
        }

        if (FindProcess<ModeSelectProcess>(_mgrA) != null
            || FindProcess<InformationProcess>(_mgrA) != null
            || FindProcess<PlInformationProcess>(_mgrA) != null
            || FindProcess<MusicSelectInfoProcess>(_mgrA) != null)
        {
            PulseButtons(4, JvsButtonID.Button4_1P, JvsButtonID.Button4_2P);
            _nextActionAt = now + 0.55f;
        }
    }

    private static void StepWaitPart(float now)
    {
        if (DualSideApi.IsSplit)
        {
            SetStage(Stage.Start2P, now, "split active");
            _nextActionAt = now + 1.2f;
            return;
        }

        var msp = FindProcess<MusicSelectProcess>(_mgrA);
        if (msp != null && IsMusicSelectReady(msp, 0, out var p0) && IsMusicSelectReady(msp, 1, out var p1)
            && (p0 == Page.Music || p0 == Page.Genre) && (p1 == Page.Music || p1 == Page.Genre))
        {
            MelonLogger.Msg("[Bench] Touching E5 to split");
            PulseTouch(0, Area.E5, 4);
            _nextActionAt = now + 1.5f;
        }
    }

    private static void StepStart2P(float now)
    {
        if (FindProcess<GameProcess>(_mgrB) != null)
        {
            if (now - _stageAt < 2.0f) return;
            _p1Step = 0;
            SetStage(Stage.Drive1P, now, "2P in GameProcess");
            _nextActionAt = now + 1.0f;
            return;
        }

        // Advance 2P from Genre -> Music -> Menu -> Start Game.
        if (FindProcess<MusicSelectProcess>(_mgrB) != null)
        {
            PulseButtons(4, JvsButtonID.Button4_2P);
            _nextActionAt = now + 0.65f;
        }
    }

    private static void StepDrive1P(float now)
    {
        if (FindProcess<GameProcess>(_mgrA) != null)
        {
            if (now - _stageAt < 2.0f) return;
            _p2SkipSent = false;
            _p2PostScrolls = 0;
            SetStage(Stage.Finish2P, now, "1P in GameProcess");
            _nextActionAt = now + 1.5f;
            return;
        }

        var msp = FindProcess<MusicSelectProcess>(_mgrA);
        if (msp == null || !IsMusicSelectReady(msp, 0, out var page)) return;

        if (_p1Step == 0 && page == Page.Genre)
        {
            MelonLogger.Msg("[Bench] 1P enter Music from Genre");
            PulseButtons(4, JvsButtonID.Button4_1P);
            _nextActionAt = now + 0.8f;
            return;
        }

        if (_p1Step < 8)
        {
            _p1Step++;
            MelonLogger.Msg($"[Bench] 1P scroll song {_p1Step}/8");
            PulseButtons(3, JvsButtonID.Button3_1P);
            _nextActionAt = now + 0.55f;
            return;
        }

        if (_p1Step < 10)
        {
            _p1Step++;
            MelonLogger.Msg($"[Bench] 1P switch category {_p1Step - 8}/2");
            PulseButtons(3, JvsButtonID.Button2_1P);
            _nextActionAt = now + 0.75f;
            return;
        }

        if (_p1Step == 10)
        {
            _p1Step++;
            MelonLogger.Msg("[Bench] 1P open Menu");
            PulseButtons(4, JvsButtonID.Button4_1P);
            _nextActionAt = now + 1.2f;
            return;
        }

        // Confirm start song from Menu / Difficulty.
        MelonLogger.Msg("[Bench] 1P confirm start song");
        PulseButtons(4, JvsButtonID.Button4_1P);
        _nextActionAt = now + 0.8f;
        _stageAt = now;
    }

    private static void StepFinish2P(float now)
    {
        if (!_p2SkipSent && FindProcess<GameProcess>(_mgrB) != null)
        {
            _p2SkipSent = true;
            _wantSkip2P = true;
            MelonLogger.Msg("[Bench] 2P requesting track skip -> Result");
            _nextActionAt = now + 2.0f;
            return;
        }

        if (FindProcess<ResultProcess>(_mgrB) != null)
        {
            PulseButtons(4, JvsButtonID.Button4_2P);
            _nextActionAt = now + 0.7f;
            return;
        }

        var mspB = FindProcess<MusicSelectProcess>(_mgrB);
        if (mspB != null && IsMusicSelectReady(mspB, 1, out _))
        {
            if (_p2PostScrolls < 3)
            {
                _p2PostScrolls++;
                MelonLogger.Msg($"[Bench] 2P post-result scroll {_p2PostScrolls}/3");
                PulseButtons(3, JvsButtonID.Button3_2P);
                _nextActionAt = now + 0.6f;
                return;
            }
            Finish();
        }
    }

    private static void Finish()
    {
        _stage = Stage.Done;
        MelonLogger.Msg("[Bench] DONE");
        Application.Quit();
    }
}