using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using MAI2.Util;
using Manager;
using MelonLoader;
using Monitor;
using Monitor.Game;
using Process;
using UI.DaisyChainList;
using UnityEngine;
using Object = UnityEngine.Object;
using Type = System.Type;

namespace SinmaiDualSide;

// Spreads heavy Process.OnStart work across multiple frames behind the FadeProcess curtain while the other side is playing.
internal static class StagedStart
{
    private sealed class Job
    {
        internal ProcessManager.ProcessControle Control;
        internal IEnumerator<bool> Steps;
    }

    private static readonly AccessTools.FieldRef<ProcessManager, LinkedList<ProcessManager.ProcessControle>> ProcessListRef =
        AccessTools.FieldRefAccess<ProcessManager, LinkedList<ProcessManager.ProcessControle>>("_processList");
    private static readonly FieldInfo ContainerField = AccessTools.Field(typeof(ProcessBase), "container");
    private static readonly MethodInfo CreateMonitorMethod = AccessTools.Method(typeof(ProcessBase), "CreateInstanceAndSetParent", new[] { typeof(GameObject), typeof(Transform) });

    private static readonly FieldInfo GameCtrlPrefabField = AccessTools.Field(typeof(GameMonitor), "GameContrullerPrefub");
    private static readonly FieldInfo GameCtrlMonIdxField = AccessTools.Field(typeof(GameCtrl), "monitorIndex");
    private static readonly FieldInfo GameCtrlModeField = AccessTools.Field(typeof(GameCtrl), "GameMode");
    private static readonly FieldInfo GameMonIdxField = AccessTools.Field(typeof(MonitorBase), "monitorIndex");
    private static readonly FieldInfo GameMonNoteMngField = AccessTools.Field(typeof(GameMonitor), "NoteMng");
    private static readonly FieldInfo GameMonCtrlField = AccessTools.Field(typeof(GameMonitor), "GameController");

    private static readonly FieldInfo MsMusicListField = AccessTools.Field(typeof(MusicSelectMonitor), "_musicChainList");
    private static readonly FieldInfo MsNormalListField = AccessTools.Field(typeof(MusicSelectMonitor), "_normalChainList");
    private static readonly FieldInfo MsMenuListField = AccessTools.Field(typeof(MusicSelectMonitor), "_menuChainList");
    private static readonly FieldInfo MsGenreListField = AccessTools.Field(typeof(MusicSelectMonitor), "_genreChainList");
    private static readonly MethodInfo GameIsPartyPlayMethod = AccessTools.Method(typeof(GameProcess), "IsPartyPlay", Type.EmptyTypes);

    private static readonly Dictionary<ProcessManager, Job> ActiveJobs = new();
    private static readonly HashSet<ProcessBase> ReadyToStart = new();

    private static readonly Dictionary<ProcessBase, Queue<GameObject>> PreMonitors = new();
    private static readonly Dictionary<Transform, GameObject> PreGameCtrls = new();
    private static readonly HashSet<GameCtrl> DoneLuncher = new();
    private static readonly HashSet<GameCtrl> DonePool = new();
    private static readonly HashSet<GameMonitor> DoneGameDisp = new();
    private static readonly HashSet<TrackStartMonitor> DoneTrackStartInit = new();
    private static readonly HashSet<ResultMonitor> DoneResultInit = new();
    private static readonly HashSet<int> PreGamePlayReadySides = new();

    private static readonly Dictionary<ResultProcess, (int Frame, List<ResultMonitor> List)> DeferredResultTimelines = new();
    private static readonly Dictionary<MusicSelectProcess, (int Frame, List<Action> List)> DeferredMusicStartSeqs = new();
    private static ProcessBase _activeOnStartProcess;
    private static int _stagedCount, _preMonHits;

    internal static void Install(HarmonyLib.Harmony h)
    {
        // Priority.Low so DualSide.TurnBegins switches DualSide.Current first.
        h.Patch(AccessTools.Method(typeof(ProcessManager), nameof(ProcessManager.Update)),
            prefix: new HarmonyMethod(typeof(StagedStart), nameof(BeforeProcessManagerUpdate)) { priority = Priority.Low });

        h.Patch(AccessTools.Method(typeof(GameCtrl), nameof(GameCtrl.CreateNoteLuncher)),
            prefix: new HarmonyMethod(typeof(StagedStart), nameof(SkipDoneLuncher)));
        h.Patch(AccessTools.Method(typeof(GameCtrl), nameof(GameCtrl.CreateNotePool)),
            prefix: new HarmonyMethod(typeof(StagedStart), nameof(SkipDonePool)));
        h.Patch(AccessTools.Method(typeof(GameMonitor), nameof(GameMonitor.AllHideGameDispCtrl)),
            prefix: new HarmonyMethod(typeof(StagedStart), nameof(SkipDoneGameDispHide)));
        h.Patch(AccessTools.Method(typeof(GameMonitor), nameof(GameMonitor.InitGameDispCtrl)),
            prefix: new HarmonyMethod(typeof(StagedStart), nameof(SkipDoneGameDisp)));
        h.Patch(AccessTools.Method(typeof(GamePlayManager), nameof(GamePlayManager.AddPlayLog)),
            prefix: new HarmonyMethod(typeof(StagedStart), nameof(SkipPreAddPlayLog)));
        h.Patch(AccessTools.Method(typeof(GamePlayManager), nameof(GamePlayManager.Initialize), new[] { typeof(bool) }),
            prefix: new HarmonyMethod(typeof(StagedStart), nameof(SkipPreGamePlayInit)));
        h.Patch(AccessTools.Method(typeof(TrackStartMonitor), nameof(TrackStartMonitor.Initialize), new[] { typeof(int), typeof(bool) }),
            prefix: new HarmonyMethod(typeof(StagedStart), nameof(SkipDoneTrackStartInit)));
        h.Patch(AccessTools.Method(typeof(ResultMonitor), nameof(ResultMonitor.Initialize), new[] { typeof(int), typeof(bool) }),
            prefix: new HarmonyMethod(typeof(StagedStart), nameof(SkipDoneResultInit)));

        // Defer ResultMonitor.TimelineInterpretation to the first frame of ResultProcess.OnUpdate (still behind FadeProcess).
        h.Patch(AccessTools.Method(typeof(ResultProcess), "OnStart", Type.EmptyTypes),
            prefix: new HarmonyMethod(typeof(StagedStart), nameof(EnterTrackedOnStart)),
            finalizer: new HarmonyMethod(typeof(StagedStart), nameof(ExitTrackedOnStart)));
        h.Patch(AccessTools.Method(typeof(ResultMonitor), nameof(ResultMonitor.TimelineInterpretation)),
            prefix: new HarmonyMethod(typeof(StagedStart), nameof(DeferResultTimeline)));
        h.Patch(AccessTools.Method(typeof(ResultProcess), "OnUpdate", Type.EmptyTypes),
            prefix: new HarmonyMethod(typeof(StagedStart), nameof(FlushResultTimeline)));

        // Defer MusicSelect sub-sequence OnStartSequence to the first frame of MusicSelectProcess.OnUpdate (MainSequence.Init has 4 black frames).
        h.Patch(AccessTools.Method(typeof(MusicSelectProcess), "OnStart", Type.EmptyTypes),
            prefix: new HarmonyMethod(typeof(StagedStart), nameof(EnterTrackedOnStart)),
            finalizer: new HarmonyMethod(typeof(StagedStart), nameof(ExitTrackedOnStart)));
        var seqBase = AccessTools.TypeByName("Process.SubSequence.SequenceBase");
        if (seqBase != null)
        {
            foreach (var sub in new[] { "GenreSelectSequence", "MusicSelectSequence", "MenuSelectSequence" })
            {
                var st = AccessTools.TypeByName("Process.SubSequence." + sub);
                var m = st == null ? null : AccessTools.DeclaredMethod(st, "OnStartSequence");
                if (m != null) h.Patch(m, prefix: new HarmonyMethod(typeof(StagedStart), nameof(DeferMusicStartSeq)));
            }
        }
        h.Patch(AccessTools.Method(typeof(MusicSelectProcess), "OnUpdate", Type.EmptyTypes),
            prefix: new HarmonyMethod(typeof(StagedStart), nameof(FlushMusicStartSeq)));
    }

    internal static bool TryTakePrebuiltGameCtrl(Transform parent, out GameObject ctrl)
    {
        if (parent != null && PreGameCtrls.TryGetValue(parent, out ctrl))
        {
            PreGameCtrls.Remove(parent);
            if (ctrl != null) return true;
        }
        ctrl = null;
        return false;
    }

    internal static bool TryTakePreMonitor(ProcessBase proc, out GameObject monitor)
    {
        if (proc != null && PreMonitors.TryGetValue(proc, out var q) && q.Count > 0)
        {
            monitor = q.Dequeue();
            if (q.Count == 0) PreMonitors.Remove(proc);
            if (monitor != null)
            {
                _preMonHits++;
                return true;
            }
        }
        monitor = null;
        return false;
    }

    private static bool SkipDoneLuncher(GameCtrl __instance) => !DoneLuncher.Remove(__instance);
    private static bool SkipDonePool(GameCtrl __instance) => !DonePool.Remove(__instance);
    private static bool SkipDoneGameDispHide(GameMonitor __instance) => !DoneGameDisp.Contains(__instance);
    private static bool SkipDoneGameDisp(GameMonitor __instance) => !DoneGameDisp.Remove(__instance);
    private static bool SkipDoneTrackStartInit(TrackStartMonitor __instance) => !DoneTrackStartInit.Remove(__instance);
    private static bool SkipDoneResultInit(ResultMonitor __instance) => !DoneResultInit.Remove(__instance);

    private static bool SkipPreAddPlayLog()
    {
        int side = DualSide.Current;
        return side < 0 || !PreGamePlayReadySides.Contains(side);
    }

    private static bool SkipPreGamePlayInit()
    {
        int side = DualSide.Current;
        return side < 0 || !PreGamePlayReadySides.Remove(side);
    }

    private static void EnterTrackedOnStart(ProcessBase __instance)
    {
        if (DualSide.Seeded && DualSide.Current is 0 or 1 && DualSide.InSong(1 - DualSide.Current))
            _activeOnStartProcess = __instance;
    }

    private static void ExitTrackedOnStart() => _activeOnStartProcess = null;

    private static bool DeferResultTimeline(ResultMonitor __instance)
    {
        if (_activeOnStartProcess is not ResultProcess rp || __instance == null || !__instance.IsActive()) return true;
        if (!DeferredResultTimelines.TryGetValue(rp, out var entry))
            DeferredResultTimelines[rp] = entry = (Time.frameCount, new List<ResultMonitor>(2));
        entry.List.Add(__instance);
        return false;
    }

    private static bool FlushResultTimeline(ResultProcess __instance)
    {
        if (!DeferredResultTimelines.TryGetValue(__instance, out var entry) || entry.List.Count == 0) return true;
        if (Time.frameCount <= entry.Frame) return false;
        var mon = entry.List[0];
        entry.List.RemoveAt(0);
        if (entry.List.Count == 0) DeferredResultTimelines.Remove(__instance);
        mon?.TimelineInterpretation();
        return false;
    }

    private static bool DeferMusicStartSeq(object __instance, MethodBase __originalMethod)
    {
        if (_activeOnStartProcess is not MusicSelectProcess msp) return true;
        if (!DeferredMusicStartSeqs.TryGetValue(msp, out var entry))
            DeferredMusicStartSeqs[msp] = entry = (Time.frameCount, new List<Action>(2));
        entry.List.Add(() => __originalMethod.Invoke(__instance, null));
        return false;
    }

    private static bool FlushMusicStartSeq(MusicSelectProcess __instance)
    {
        if (!DeferredMusicStartSeqs.TryGetValue(__instance, out var entry) || entry.List.Count == 0) return true;
        if (Time.frameCount <= entry.Frame) return false;
        var act = entry.List[0];
        entry.List.RemoveAt(0);
        if (entry.List.Count == 0) DeferredMusicStartSeqs.Remove(__instance);
        act();
        return false;
    }

    private static void BeforeProcessManagerUpdate(ProcessManager __instance)
    {
        if (!DualSide.Seeded || DualSide.Current is not (0 or 1)) return;
        var list = ProcessListRef(__instance);
        if (list == null) return;

        // Advance active staged job by 1 micro-step this frame.
        if (ActiveJobs.TryGetValue(__instance, out var job))
        {
            if (job.Control == null || job.Control.State == ProcessManager.ProcessState.Released)
            {
                CleanupJob(job);
                ActiveJobs.Remove(__instance);
            }
            else
            {
                bool hasMore = false;
                try { hasMore = job.Steps.MoveNext(); }
                catch (Exception ex)
                {
                    MelonLogger.Warning($"[DualSide] StagedStart step failed for {job.Control.Process?.GetType().Name}: {ex}");
                    CleanupJob(job);
                    hasMore = false;
                }
                if (!hasMore)
                {
                    ReadyToStart.Add(job.Control.Process);
                    job.Control.State = ProcessManager.ProcessState.Start;
                    ActiveJobs.Remove(__instance);
                }
                return;
            }
        }

        // Only intercept new Start processes when the OTHER side is actively playing a song.
        int side = DualSide.Current;
        if (!DualSide.InSong(1 - side)) return;

        for (var node = list.First; node != null; node = node.Next)
        {
            var ctrl = node.Value;
            if (ctrl.State != ProcessManager.ProcessState.Start) continue;
            if (ReadyToStart.Remove(ctrl.Process)) continue;

            var steps = CreateSteps(ctrl.Process, side);
            if (steps == null) continue;

            ctrl.State = ProcessManager.ProcessState.Expried;
            var newJob = new Job { Control = ctrl, Steps = steps };
            ActiveJobs[__instance] = newJob;
            _stagedCount++;

            // Run micro-step 1 immediately on this frame.
            bool hasMore = false;
            try { hasMore = newJob.Steps.MoveNext(); }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[DualSide] StagedStart init failed for {ctrl.Process.GetType().Name}: {ex}");
                CleanupJob(newJob);
                hasMore = false;
            }
            if (!hasMore)
            {
                ReadyToStart.Add(ctrl.Process);
                ctrl.State = ProcessManager.ProcessState.Start;
                ActiveJobs.Remove(__instance);
            }
            return;
        }
    }

    private static void CleanupJob(Job job)
    {
        if (job?.Control?.Process == null) return;
        PreMonitors.Remove(job.Control.Process);
        ReadyToStart.Remove(job.Control.Process);
    }

    private static GameObject InvokeCreateMonitor(ProcessBase proc, GameObject prefab, Transform parent) =>
        (GameObject)CreateMonitorMethod.Invoke(proc, new object[] { prefab, parent });

    private static void EnqueuePreMonitors(ProcessBase proc, GameObject left, GameObject right)
    {
        var q = new Queue<GameObject>(2);
        q.Enqueue(left);
        q.Enqueue(right);
        PreMonitors[proc] = q;
    }

    private static IEnumerator<bool> CreateSteps(ProcessBase proc, int side)
    {
        var container = ContainerField?.GetValue(proc) as ProcessDataContainer;
        if (container == null) return null;

        if (proc is GameProcess gp) return StageGame(gp, container, side);
        if (proc is TrackStartProcess tsp) return StageTrackStart(tsp, container);
        if (proc is ResultProcess rp) return StageResult(rp, container, side);
        if (proc is MusicSelectProcess msp) return StageMusicSelect(msp, container, side);
        return null;
    }

    private static IEnumerator<bool> StageTrackStart(TrackStartProcess proc, ProcessDataContainer box)
    {
        // Step 1: wake both TrackStartMonitors (~6ms).
        var prefs = ResourceCache.Load<GameObject>("Process/TrackStart/TrackStartProcess");
        var left = InvokeCreateMonitor(proc, prefs, box.LeftMonitor);
        var right = InvokeCreateMonitor(proc, prefs, box.RightMonitor);
        EnqueuePreMonitors(proc, left, right);
        yield return true;

        // Step 2: initialize both monitors (~6ms).
        var m0 = left.GetComponent<TrackStartMonitor>();
        var m1 = right.GetComponent<TrackStartMonitor>();
        m0.Initialize(0, Singleton<UserDataManager>.Instance.GetUserData(0).IsEntry);
        m1.Initialize(1, Singleton<UserDataManager>.Instance.GetUserData(1).IsEntry);
        DoneTrackStartInit.Add(m0);
        DoneTrackStartInit.Add(m1);
        yield return true;
        // Step 3 (next frame): stock TrackStartProcess.OnStart runs remaining lightweight messages (~5ms).
    }

    private static IEnumerator<bool> StageGame(GameProcess proc, ProcessDataContainer box, int side)
    {
        // Step 1: wake both GameMonitors (~4.5ms).
        var prefs = ResourceCache.Load<GameObject>("Process/Game/GameProcess");
        var left = InvokeCreateMonitor(proc, prefs, box.LeftMonitor);
        var right = InvokeCreateMonitor(proc, prefs, box.RightMonitor);
        EnqueuePreMonitors(proc, left, right);
        yield return true;

        var activeGo = side == 0 ? left : right;
        var activeMon = activeGo.GetComponent<GameMonitor>();
        bool isEntry = Singleton<UserDataManager>.Instance.GetUserData(side).IsEntry;
        if (!isEntry || activeMon == null) yield break;

        // Step 2: prepare GamePlayManager session info and mount GameCtrl prefab (~5ms).
        if (!Singleton<GamePlayManager>.Instance.IsQuickRetry())
        {
            Singleton<GamePlayManager>.Instance.AddPlayLog();
            for (int i = 0; i < 2; i++)
            {
                var gs = Singleton<GamePlayManager>.Instance.GetGameScore(i, (int)(GameManager.MusicTrackNumber - 1));
                gs.RandomSelect = GameManager.RandomSelect;
                gs.IsLongMusic = GameManager.IsLongMusic;
            }
        }
        bool isParty = GameIsPartyPlayMethod != null && (bool)GameIsPartyPlayMethod.Invoke(proc, null);
        Singleton<GamePlayManager>.Instance.Initialize(isParty);
        PreGamePlayReadySides.Add(side);

        var ctrlPrefab = GameCtrlPrefabField?.GetValue(activeMon) as GameObject;
        GameCtrl activeCtrl = null;
        if (ctrlPrefab != null)
        {
            var ctrlGo = PreparedGamePool.TakeActive(ctrlPrefab, activeMon.transform);
            PreGameCtrls[activeMon.transform] = ctrlGo;
            activeCtrl = ctrlGo.GetComponent<GameCtrl>();
            if (activeCtrl != null)
            {
                GameCtrlMonIdxField?.SetValue(activeCtrl, side);
                GameCtrlModeField?.SetValue(activeCtrl, GameMonitor.GameModeEnum.Game);
            }
        }
        yield return true;

        if (activeCtrl != null)
        {
            // Step 3: mount note launchers + inactive particle pool (~6ms).
            activeCtrl.CreateNoteLuncher();
            DoneLuncher.Add(activeCtrl);
            yield return true;

            // Step 4: mount 1988 pooled notes (~8ms).
            activeCtrl.CreateNotePool();
            DonePool.Add(activeCtrl);
            yield return true;
        }

        // Step 5: initialize center HUD display controller (~8ms).
        GameMonIdxField?.SetValue(activeMon, side);
        GameMonNoteMngField?.SetValue(activeMon, NotesManager.Instance(side));
        activeMon.AllHideGameDispCtrl();
        activeMon.InitGameDispCtrl();
        DoneGameDisp.Add(activeMon);
        yield return true;
        // Step 6 (next frame): stock GameProcess.OnStart finishes music/movie prep & hooks (~8ms).
    }

    private static IEnumerator<bool> StageResult(ResultProcess proc, ProcessDataContainer box, int side)
    {
        var prefs = ResourceCache.Load<GameObject>("Process/Result/ResultProcess");
        // Step 1 (same frame as GameProcess.OnRelease ~6ms): only wake the lightweight hidden seat (~2ms).
        GameObject left = null, right = null;
        if (side == 0) right = InvokeCreateMonitor(proc, prefs, box.RightMonitor);
        else left = InvokeCreateMonitor(proc, prefs, box.LeftMonitor);
        yield return true;

        // Step 2: wake the active ResultMonitor (~12ms).
        if (side == 0) left = InvokeCreateMonitor(proc, prefs, box.LeftMonitor);
        else right = InvokeCreateMonitor(proc, prefs, box.RightMonitor);
        EnqueuePreMonitors(proc, left, right);
        yield return true;

        // Step 3: run ResultMonitor.Initialize on both monitors (~6.5ms).
        var m0 = left.GetComponent<ResultMonitor>();
        var m1 = right.GetComponent<ResultMonitor>();
        m0.Initialize(0, Singleton<UserDataManager>.Instance.GetUserData(0).IsEntry);
        m1.Initialize(1, Singleton<UserDataManager>.Instance.GetUserData(1).IsEntry);
        DoneResultInit.Add(m0);
        DoneResultInit.Add(m1);
        yield return true;
        // Step 4 (next frame): stock ResultProcess.OnStart runs scoring & defers TimelineInterpretation to Step 5.
    }

    private static IEnumerator<bool> StageMusicSelect(MusicSelectProcess proc, ProcessDataContainer box, int side)
    {
        // Step 1: wake both empty MusicSelectMonitor shells (~2.5ms).
        var prefs = ResourceCache.Load<GameObject>("Process/MusicSelect/MusicSelectProcess");
        var left = InvokeCreateMonitor(proc, prefs, box.LeftMonitor);
        var right = InvokeCreateMonitor(proc, prefs, box.RightMonitor);
        EnqueuePreMonitors(proc, left, right);
        yield return true;

        // Steps 2..5: initialize 1 DaisyChainList per frame on the active MusicSelectMonitor (~8-11ms each).
        var activeMon = (side == 0 ? left : right).GetComponent<MusicSelectMonitor>();
        if (activeMon != null && Singleton<UserDataManager>.Instance.GetUserData(side).IsEntry)
        {
            var lists = new[]
            {
                MsMusicListField?.GetValue(activeMon) as DaisyChainList,
                MsNormalListField?.GetValue(activeMon) as DaisyChainList,
                MsMenuListField?.GetValue(activeMon) as DaisyChainList,
                MsGenreListField?.GetValue(activeMon) as DaisyChainList,
            };
            foreach (var list in lists)
            {
                if (list == null) continue;
                list.Initialize();
                yield return true;
            }
        }
        // Step 6 (next frame): stock MusicSelectProcess.OnStart runs with all 4 chains pre-built & defers OnStartSequence to Step 7.
    }

    internal static void ReportStats()
    {
        if (_stagedCount > 0 || _preMonHits > 0)
            MelonLogger.Msg($"[DualSide] StagedStart stats: stagedProcesses={_stagedCount} preMonHits={_preMonHits}");
    }
}