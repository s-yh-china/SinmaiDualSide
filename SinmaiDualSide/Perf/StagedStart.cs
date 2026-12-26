using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using IO;
using MAI2.Util;
using Manager;
using MelonLoader;
using Monitor;
using Process;
using SinmaiDualSide.Core;
using UI.DaisyChainList;
using UnityEngine;
using Util;
using Object = UnityEngine.Object;
using Type = System.Type;

namespace SinmaiDualSide.Perf;

// Spreads heavy Process.OnStart work across frames behind the FadeProcess curtain whenever split.
[SuppressMessage("ReSharper", "InconsistentNaming")]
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
    private static readonly MethodInfo CreateMonitorMethod = AccessTools.Method(typeof(ProcessBase), "CreateInstanceAndSetParent", [typeof(GameObject), typeof(Transform)]);

    private static readonly FieldInfo GameCtrlPrefabField = AccessTools.Field(typeof(GameMonitor), "GameContrullerPrefub");
    private static readonly FieldInfo ResultBgCanvasField = AccessTools.Field(typeof(ResultMonitor), "_backgroundCanvasObject");
    private static readonly FieldInfo ResultMainField = AccessTools.Field(typeof(MonitorBase), "Main");

    private static readonly FieldInfo MsMusicListField = AccessTools.Field(typeof(MusicSelectMonitor), "_musicChainList");
    private static readonly FieldInfo MsNormalListField = AccessTools.Field(typeof(MusicSelectMonitor), "_normalChainList");
    private static readonly FieldInfo MsMenuListField = AccessTools.Field(typeof(MusicSelectMonitor), "_menuChainList");
    private static readonly FieldInfo MsGenreListField = AccessTools.Field(typeof(MusicSelectMonitor), "_genreChainList");
    private static readonly FieldInfo MsRivalObjField = AccessTools.Field(typeof(MusicSelectMonitor), "_rivalDataObject");
    private static readonly FieldInfo MsNationalObjField = AccessTools.Field(typeof(MusicSelectMonitor), "_nationalDataObject");
    private static readonly MethodInfo MsInitRivalMethod = AccessTools.Method(typeof(MusicSelectMonitor), "InitRivalScore");
    private static readonly MethodInfo MsInitNationalMethod = AccessTools.Method(typeof(MusicSelectMonitor), "InitNationalDataObject");
    private static readonly FieldInfo MsProcessField = AccessTools.Field(typeof(MusicSelectMonitor), "_musicSelect");
    private static readonly FieldInfo MsAssetMgrField = AccessTools.Field(typeof(MusicSelectMonitor), "_assetManager");
    private static readonly FieldInfo MsBtnCtrlField = AccessTools.Field(typeof(MusicSelectMonitor), "_buttonController");
    private static readonly FieldInfo MsInfoBtnCtrlField = AccessTools.Field(typeof(MusicSelectMonitor), "_infoButtonController");
    private static readonly FieldInfo MsDiffCtrlField = AccessTools.Field(typeof(MusicSelectMonitor), "_difficultyContoroller");
    private static readonly FieldInfo MsMainField = AccessTools.Field(typeof(MonitorBase), "Main");
    private static readonly FieldInfo MsFreedomPrefabField = AccessTools.Field(typeof(MusicSelectMonitor), "_originalFreedomModeTimeUp");
    private static readonly FieldInfo MsFreedomAnimField = AccessTools.Field(typeof(MusicSelectMonitor), "_freedomModeTimeUpAnimator");
    private static readonly FieldInfo MsMissionWinPrefabField = AccessTools.Field(typeof(MusicSelectMonitor), "_missionWindowPrefab");
    private static readonly FieldInfo MsMissionWinParentField = AccessTools.Field(typeof(MusicSelectMonitor), "_missionWindowParent");
    private static readonly FieldInfo MsMissionWinField = AccessTools.Field(typeof(MusicSelectMonitor), "_missionWindow");
    private static readonly FieldInfo MsMissionWinUiField = AccessTools.Field(typeof(MusicSelectMonitor), "_missionWindowUI");
    private static readonly FieldInfo MsMissionWinAnimField = AccessTools.Field(typeof(MusicSelectMonitor), "_missionWindowAnim");
    private static readonly FieldInfo MsMissionBtnPrefabField = AccessTools.Field(typeof(MusicSelectMonitor), "_missionWindowOpenButtonPrefab");
    private static readonly FieldInfo MsMissionBtnParentField = AccessTools.Field(typeof(MusicSelectMonitor), "_missionWindowOpenButtonParent");
    private static readonly FieldInfo MsMissionBtnUiField = AccessTools.Field(typeof(MusicSelectMonitor), "_missionWindowOpenButtonUI");
    private static readonly FieldInfo MsIsActiveMissionField = AccessTools.Field(typeof(MusicSelectMonitor), "_isActiveMission");
    private static readonly MethodInfo MsSetMissionAnimMethod = AccessTools.Method(typeof(MusicSelectMonitor), "SetMissionWindowAnim", [typeof(string)]);

    private static readonly (FieldInfo Prefab, FieldInfo Parent, FieldInfo Target, bool DisableAfter, string InitKind)[] MsSubPrefabs =
    [
        MsSub("_extraInfoObj", "_extraInfoParent", "_extraInfo", false, "InitializeBoolFalse"),
        MsSub("_originalSelectorBackgroundObject", "_selectorBackgroundObjectTargetParent", "_selectorBgController", false, null),
        MsSub("_originalUtageDecoBGObj", "_selectorBackgroundObjectTargetParent", "_utageDecoBGController", true, null),
        MsSub("_categorySelectorBackgroundObject", "_selectorBackgroundObjectTargetParent", "_genreSelectorBgController", true, null),
        MsSub("_originalChallengeDecoBGObj", "_testChallengeDecoBGTargetParent", "_challengeDecoBGController", true, null),
        MsSub("_originalChallengeBGObj", "_testChallengeBGTargetParent", "_challengeBGController", true, null),
        MsSub("_originalUtageBGObj", "_testChallengeBGTargetParent", "_utageBG", true, null),
        MsSub("_originalCourseBGObj", "_courseBGParent", "_courseBg", true, null),
        MsSub("_originalCourseInfoObj", "_courseInfoParent", "_courseInfo", true, null),
        MsSub("_originalCourseTransitionObj", "_courseTransitionParent", "_courseTransition", true, null),
        MsSub("_longMusicCautionPrefab", "_longMusicCautionParent", "_longMusicCautionController", false, "LongCaution"),
        MsSub("festaDecoBgObj", "_festaDecoBGParent", "_festaSelectorController", true, null),
        MsSub("_originalSeasonRankingObj", "_seasonRankingParent", "_seasonPointRankingInfo", true, null),
        MsSub("_originalFestaInfoObj", "_festaInfoParent", "_festaInfoController", false, "FestaInfo"),
        MsSub("_originalTrialInfoObj", "_trialInfoParent", "_trialInfo", false, "Initialize0"),
        MsSub("_passTicketStatusObj", "_passTicketStatusParent", "_passTicketStatus", false, "Initialize0"),
        MsSub("_utageCommentObj", "_utageCommentParent", "_utageCommentController", true, null),
        MsSub("_utageFixedOptionObj", "_utageFixedOptionParent", "_utageFixedOptionController", true, null),
        MsSub("_originalMusicPlayStatusObj", "_musicPlayStatusTargetParent", "_musicPlayStatusController", false, "PlayStatus"),
        MsSub("_originalAchievementRateObj", "_achievementRateTargetParent", "_achievementRateController", false, "AchieveRate")
    ];

    private static readonly Dictionary<ProcessManager, Job> ActiveJobs = new();
    private static readonly HashSet<ProcessBase> ReadyToStart = [];
    private static readonly Dictionary<ProcessBase, Queue<GameObject>> PreMonitors = new();
    private static readonly Dictionary<Transform, GameObject> PreGameCtrls = new();
    private static readonly HashSet<TrackStartMonitor> DoneTrackStartInit = [];
    private static readonly HashSet<ResultMonitor> DoneResultInit = [];
    private static readonly HashSet<MusicSelectMonitor> DoneMsSetData = [];
    private static readonly HashSet<MusicSelectMonitor> DoneMsMissionInit = [];
    private static readonly HashSet<DaisyChainList> DoneAdvancedInit = [];
    private static readonly Dictionary<ResultProcess, (int Frame, List<Action> List)> DeferredResultActions = new();
    private static readonly Dictionary<MusicSelectProcess, (int Frame, List<Action> List)> DeferredMusicStartSeqs = new();

    private static ProcessBase _activeOnStartProcess;
    private static int _stagedCount, _preMonHits;

    internal static bool DeferResultMonitorSubtrees { get; private set; }
    internal static bool HasAnyActiveJob => ActiveJobs.Count > 0;
    internal static bool HasActiveJob(ProcessManager mgr) => mgr != null && ActiveJobs.ContainsKey(mgr);

    internal static void ClearManager(ProcessManager mgr)
    {
        if (mgr == null || !ActiveJobs.TryGetValue(mgr, out var job)) return;
        CleanupJob(job);
        ActiveJobs.Remove(mgr);
    }

    internal static void ClearAll()
    {
        foreach (var job in ActiveJobs.Values) CleanupJob(job);
        ActiveJobs.Clear();
        foreach (var q in PreMonitors.Values)
            while (q.Count > 0) DestroyIfAlive(q.Dequeue());
        PreMonitors.Clear();
        foreach (var go in PreGameCtrls.Values) DestroyIfAlive(go);
        PreGameCtrls.Clear();
        ReadyToStart.Clear();
        DoneTrackStartInit.Clear();
        DoneResultInit.Clear();
        DoneMsSetData.Clear();
        DoneMsMissionInit.Clear();
        DoneAdvancedInit.Clear();
        DeferredResultActions.Clear();
        DeferredMusicStartSeqs.Clear();
        _activeOnStartProcess = null;
    }

    private static (FieldInfo, FieldInfo, FieldInfo, bool, string) MsSub(string prefab, string parent, string target, bool disableAfter, string initKind) =>
        (AccessTools.Field(typeof(MusicSelectMonitor), prefab),
         AccessTools.Field(typeof(MusicSelectMonitor), parent),
         AccessTools.Field(typeof(MusicSelectMonitor), target),
         disableAfter, initKind);

    internal static void Install(HarmonyLib.Harmony h)
    {
        h.Patch(AccessTools.Method(typeof(ProcessManager), nameof(ProcessManager.AddProcess), [typeof(ProcessBase), typeof(byte)]),
            postfix: new HarmonyMethod(typeof(StagedStart), nameof(AfterAddProcess)));

        h.Patch(AccessTools.Method(typeof(TrackStartMonitor), nameof(TrackStartMonitor.Initialize), [typeof(int), typeof(bool)]),
            prefix: new HarmonyMethod(typeof(StagedStart), nameof(SkipDoneTrackStartInit)));
        h.Patch(AccessTools.Method(typeof(ResultMonitor), nameof(ResultMonitor.Initialize), [typeof(int), typeof(bool)]),
            prefix: new HarmonyMethod(typeof(StagedStart), nameof(SkipDoneResultInit)));
        h.Patch(AccessTools.Method(typeof(MusicSelectMonitor), nameof(MusicSelectMonitor.SetData)),
            prefix: new HarmonyMethod(typeof(StagedStart), nameof(SkipDoneMsSetData)));
        if (MsInitRivalMethod != null) h.Patch(MsInitRivalMethod, prefix: new HarmonyMethod(typeof(StagedStart), nameof(SkipDoneMsRival)));
        if (MsInitNationalMethod != null) h.Patch(MsInitNationalMethod, prefix: new HarmonyMethod(typeof(StagedStart), nameof(SkipDoneMsNational)));

        var skipAdv = new HarmonyMethod(typeof(StagedStart), nameof(SkipDoneAdvancedInit));
        foreach (var name in new[] { "MusicSelectChainList", "NormalChainList", "MenuChainList", "GenreSelectChainList", "MusicSelectDaisyChainList" })
        {
            var m = AccessTools.DeclaredMethod(AccessTools.TypeByName("Monitor.MusicSelect.ChainList." + name), "AdvancedInitialize");
            if (m != null) h.Patch(m, prefix: skipAdv);
        }

        h.Patch(AccessTools.Method(typeof(MusicSelectMonitor), nameof(MusicSelectMonitor.Initialize), [typeof(int), typeof(bool)]),
            transpiler: new HarmonyMethod(typeof(StagedStart), nameof(SkipPrebuiltMissionInMonitorInit)));

        var skipInactiveResult = new HarmonyMethod(typeof(StagedStart), nameof(SkipInactiveResultMonitor));
        foreach (var name in new[] { "InitRivalScore", "SetRivalScore" })
        {
            var m = AccessTools.Method(typeof(ResultMonitor), name);
            if (m != null) h.Patch(m, prefix: skipInactiveResult);
        }

        h.Patch(AccessTools.Method(typeof(ResultProcess), "OnStart", Type.EmptyTypes),
            prefix: new HarmonyMethod(typeof(StagedStart), nameof(EnterTrackedOnStart)),
            finalizer: new HarmonyMethod(typeof(StagedStart), nameof(ExitTrackedOnStart)));
        h.Patch(AccessTools.Method(typeof(ResultMonitor), nameof(ResultMonitor.SetStartData)),
            prefix: new HarmonyMethod(typeof(StagedStart), nameof(OnResultSetStartData)));
        h.Patch(AccessTools.Method(typeof(ResultMonitor), nameof(ResultMonitor.TimelineInterpretation)),
            prefix: new HarmonyMethod(typeof(StagedStart), nameof(OnResultTimelineInterpretation)));
        h.Patch(AccessTools.Method(typeof(ResultProcess), "OnUpdate", Type.EmptyTypes),
            prefix: new HarmonyMethod(typeof(StagedStart), nameof(FlushResultAction)));

        h.Patch(AccessTools.Method(typeof(MusicSelectProcess), "OnStart", Type.EmptyTypes),
            prefix: new HarmonyMethod(typeof(StagedStart), nameof(EnterTrackedOnStart)),
            finalizer: new HarmonyMethod(typeof(StagedStart), nameof(ExitTrackedOnStart)));
        foreach (var sub in new[] { "GenreSelectSequence", "MusicSelectSequence", "MenuSelectSequence" })
        {
            var m = AccessTools.DeclaredMethod(AccessTools.TypeByName("Process.SubSequence." + sub), "OnStartSequence");
            if (m != null) h.Patch(m, prefix: new HarmonyMethod(typeof(StagedStart), nameof(DeferMusicStartSeq)));
        }
        h.Patch(AccessTools.Method(typeof(MusicSelectProcess), "OnUpdate", Type.EmptyTypes),
            prefix: new HarmonyMethod(typeof(StagedStart), nameof(FlushMusicStartSeq)));
    }

    private static bool SkipInactiveResultMonitor(ResultMonitor __instance) => !DualSideRuntime.Seeded || __instance.IsActive();

    // Called directly from DualSideRuntime.TurnBegins after switching to the manager's side.
    internal static void Step(ProcessManager mgr)
    {
        if (!DualSideRuntime.Seeded || DualSideRuntime.Current is not (0 or 1) || mgr == null) return;
        var list = ProcessListRef(mgr);
        if (list == null) return;

        if (ActiveJobs.TryGetValue(mgr, out var job))
        {
            if (HasPendingRelease(list)) return;
            if (job.Control == null || job.Control.State == ProcessManager.ProcessState.Released)
            {
                CleanupJob(job);
                ActiveJobs.Remove(mgr);
            }
            else
            {
                var hasMore = false;
                try { hasMore = job.Steps.MoveNext(); }
                catch (Exception ex)
                {
                    MelonLogger.Warning($"[DualSide] StagedStart step failed for {job.Control.Process?.GetType().Name}: {ex}");
                    CleanupJob(job);
                }
                if (!hasMore)
                {
                    ReadyToStart.Add(job.Control.Process);
                    job.Control.State = ProcessManager.ProcessState.Start;
                    ActiveJobs.Remove(mgr);
                }
                return;
            }
        }

        var side = DualSideRuntime.Current;
        for (var node = list.First; node != null; node = node.Next)
        {
            var ctrl = node.Value;
            if (ctrl.State != ProcessManager.ProcessState.Start || ReadyToStart.Remove(ctrl.Process)) continue;
            var steps = CreateSteps(ctrl.Process, side);
            if (steps == null) continue;
            ctrl.State = ProcessManager.ProcessState.Expried;
            ActiveJobs[mgr] = new Job { Control = ctrl, Steps = steps };
            _stagedCount++;
            return;
        }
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
            if (monitor != null) { _preMonHits++; return true; }
        }
        monitor = null;
        return false;
    }

    private static bool SkipDoneTrackStartInit(TrackStartMonitor __instance) => !DoneTrackStartInit.Remove(__instance);
    private static bool SkipDoneResultInit(ResultMonitor __instance) => !DoneResultInit.Remove(__instance);
    private static bool SkipDoneMsSetData(MusicSelectMonitor __instance) => !DoneMsSetData.Remove(__instance);
    private static bool SkipDoneMsRival(MusicSelectMonitor __instance) => MsRivalObjField?.GetValue(__instance) == null;
    private static bool SkipDoneMsNational(MusicSelectMonitor __instance) => MsNationalObjField?.GetValue(__instance) == null;
    private static bool SkipDoneAdvancedInit(DaisyChainList __instance) => !DoneAdvancedInit.Remove(__instance);

    public static bool ShouldInitMission(UserData userData, MusicSelectMonitor monitor) =>
        !DoneMsMissionInit.Remove(monitor) && userData != null && userData.IsActiveMission();

    private static IEnumerable<CodeInstruction> SkipPrebuiltMissionInMonitorInit(IEnumerable<CodeInstruction> code)
    {
        var isActiveMission = AccessTools.Method(typeof(UserData), nameof(UserData.IsActiveMission), Type.EmptyTypes);
        var check = AccessTools.Method(typeof(StagedStart), nameof(ShouldInitMission));
        foreach (var op in code)
        {
            if (isActiveMission != null && op.Calls(isActiveMission))
            {
                yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(op);
                yield return new CodeInstruction(OpCodes.Call, check);
                continue;
            }
            yield return op;
        }
    }

    private static void EnterTrackedOnStart(ProcessBase __instance)
    {
        if (__instance is MusicSelectProcess) PreparedGamePool.WarmPlayerParticles();
        if (DualSideRuntime.Seeded && DualSideRuntime.Current is 0 or 1) _activeOnStartProcess = __instance;
    }

    private static void ExitTrackedOnStart() => _activeOnStartProcess = null;

    private static bool OnResultSetStartData(ResultMonitor __instance, Animator clearRankOriginal, MusicClearrankID clearRank, int difficulty, ResultProcess.ResultScoreViewType resultScoreViewType, bool isSingle, bool isClear, int naviCharaID, bool isUtage)
    {
        if (__instance == null) return true;
        if (DualSideRuntime.Seeded && !__instance.IsActive()) return false;
        if (_activeOnStartProcess is not ResultProcess rp) return true;
        if (!DeferredResultActions.TryGetValue(rp, out var entry)) DeferredResultActions[rp] = entry = (Time.frameCount, new List<Action>(2));
        entry.List.Add(() => __instance.SetStartData(clearRankOriginal, clearRank, difficulty, resultScoreViewType, isSingle, isClear, naviCharaID, isUtage));
        return false;
    }

    // Must stay paired with OnResultSetStartData because TimelineInterpretation binds objects created in SetStartData.
    private static bool OnResultTimelineInterpretation(ResultMonitor __instance)
    {
        if (__instance == null) return true;
        if (DualSideRuntime.Seeded && !__instance.IsActive()) return false;
        if (_activeOnStartProcess is not ResultProcess rp) return true;
        if (!DeferredResultActions.TryGetValue(rp, out var entry)) DeferredResultActions[rp] = entry = (Time.frameCount, new List<Action>(2));
        entry.List.Add(__instance.TimelineInterpretation);
        return false;
    }

    private static bool FlushResultAction(ResultProcess __instance) => FlushDeferred(DeferredResultActions, __instance);

    private static bool DeferMusicStartSeq(object __instance, MethodBase __originalMethod)
    {
        if (_activeOnStartProcess is not MusicSelectProcess msp) return true;
        if (!DeferredMusicStartSeqs.TryGetValue(msp, out var entry)) DeferredMusicStartSeqs[msp] = entry = (Time.frameCount, new List<Action>(2));
        entry.List.Add(() => __originalMethod.Invoke(__instance, null));
        return false;
    }

    private static bool FlushMusicStartSeq(MusicSelectProcess __instance) => FlushDeferred(DeferredMusicStartSeqs, __instance);

    private static bool FlushDeferred<T>(Dictionary<T, (int Frame, List<Action> List)> map, T key)
    {
        if (!map.TryGetValue(key, out var entry) || entry.List.Count == 0) return true;
        if (Time.frameCount <= entry.Frame) return false;
        var act = entry.List[0];
        entry.List.RemoveAt(0);
        if (entry.List.Count == 0) map.Remove(key);
        else map[key] = (Time.frameCount, entry.List);
        act();
        return false;
    }

    private static void AfterAddProcess(ProcessManager __instance, ProcessBase process)
    {
        if (!DualSideRuntime.Seeded || DualSideRuntime.Current is not (0 or 1) || process == null) return;
        if (ActiveJobs.ContainsKey(__instance) || ReadyToStart.Contains(process)) return;
        var list = ProcessListRef(__instance);
        if (list == null) return;

        for (var node = list.Last; node != null; node = node.Previous)
        {
            if (!ReferenceEquals(node.Value.Process, process)) continue;
            if (node.Value.State != ProcessManager.ProcessState.Start) return;
            var steps = CreateSteps(process, DualSideRuntime.Current);
            if (steps == null) return;
            node.Value.State = ProcessManager.ProcessState.Expried;
            ActiveJobs[__instance] = new Job { Control = node.Value, Steps = steps };
            _stagedCount++;
            return;
        }
    }

    private static bool HasPendingRelease(LinkedList<ProcessManager.ProcessControle> list)
    {
        for (var n = list.First; n != null; n = n.Next)
            if (n.Value.State == ProcessManager.ProcessState.Released) return true;
        return false;
    }

    private static void CleanupJob(Job job)
    {
        var proc = job?.Control?.Process;
        if (proc == null) return;
        if (PreMonitors.TryGetValue(proc, out var q))
        {
            PreMonitors.Remove(proc);
            while (q.Count > 0)
            {
                var go = q.Dequeue();
                if (go != null && PreGameCtrls.TryGetValue(go.transform, out var ctrl))
                {
                    PreGameCtrls.Remove(go.transform);
                    DestroyIfAlive(ctrl);
                }
                DestroyIfAlive(go);
            }
        }
        ReadyToStart.Remove(proc);
    }

    private static void DestroyIfAlive(GameObject go)
    {
        if (go != null) Object.Destroy(go);
    }

    private static GameObject InvokeCreateMonitor(ProcessBase proc, GameObject prefab, Transform parent) =>
        (GameObject)CreateMonitorMethod.Invoke(proc, [prefab, parent]);

    private static void EnqueuePreMonitors(ProcessBase proc, params GameObject[] items)
    {
        var q = new Queue<GameObject>(items.Length);
        foreach (var go in items) q.Enqueue(go);
        PreMonitors[proc] = q;
    }

    private static IEnumerator<bool> CreateSteps(ProcessBase proc, int side)
    {
        if (ContainerField?.GetValue(proc) is not ProcessDataContainer box) return null;
        return proc switch
        {
            GameProcess gp => StageGame(gp, box, side),
            TrackStartProcess tsp => StageTrackStart(tsp, box),
            ResultProcess rp => StageResult(rp, box, side),
            NextTrackProcess ntp => StageNextTrack(ntp, box),
            MusicSelectProcess msp => StageMusicSelect(msp, box, side),
            _ => null
        };
    }

    private static IEnumerator<bool> StageTrackStart(TrackStartProcess proc, ProcessDataContainer box)
    {
        var prefs = AssetWarmup.Load<GameObject>("Process/TrackStart/TrackStartProcess");
        var left = InvokeCreateMonitor(proc, prefs, box.LeftMonitor);
        var right = InvokeCreateMonitor(proc, prefs, box.RightMonitor);
        EnqueuePreMonitors(proc, left, right);
        yield return true;

        var m0 = left.GetComponent<TrackStartMonitor>();
        var m1 = right.GetComponent<TrackStartMonitor>();
        m0.Initialize(0, Singleton<UserDataManager>.Instance.GetUserData(0).IsEntry);
        m1.Initialize(1, Singleton<UserDataManager>.Instance.GetUserData(1).IsEntry);
        DoneTrackStartInit.Add(m0);
        DoneTrackStartInit.Add(m1);
        yield return true;
    }

    private static IEnumerator<bool> StageNextTrack(NextTrackProcess proc, ProcessDataContainer box)
    {
        var prefs = AssetWarmup.Load<GameObject>("Process/NextTrack/NextTrackProcess");
        var left = InvokeCreateMonitor(proc, prefs, box.LeftMonitor);
        var right = InvokeCreateMonitor(proc, prefs, box.RightMonitor);
        yield return true;

        var isFesta = Singleton<FestaManager>.Instance.IsFestaAppearance();
        var mainFadePref = AssetWarmup.Load<GameObject>(isFesta ? "Process/ChangeScreen/Prefabs/ChangeScreen_03" : "Process/ChangeScreen/Prefabs/ChangeScreen_01");
        var subFadePref = AssetWarmup.Load<GameObject>("Process/ChangeScreen/Prefabs/Sub_ChangeScreen");

        var m0 = left.GetComponent<NextTrackMonitor>();
        var m1 = right.GetComponent<NextTrackMonitor>();
        var c00 = InvokeCreateMonitor(proc, mainFadePref, m0.MainFadeRoot.transform);
        var c01 = InvokeCreateMonitor(proc, subFadePref, left.transform.Find("Canvas/Sub"));
        yield return true;

        var c10 = InvokeCreateMonitor(proc, mainFadePref, m1.MainFadeRoot.transform);
        var c11 = InvokeCreateMonitor(proc, subFadePref, right.transform.Find("Canvas/Sub"));
        EnqueuePreMonitors(proc, left, right, c00, c01, c10, c11);
        yield return true;
    }

    private static IEnumerator<bool> StageGame(GameProcess proc, ProcessDataContainer box, int side)
    {
        var prefs = AssetWarmup.Load<GameObject>("Process/Game/GameProcess");
        var left = InvokeCreateMonitor(proc, prefs, box.LeftMonitor);
        var right = InvokeCreateMonitor(proc, prefs, box.RightMonitor);
        EnqueuePreMonitors(proc, left, right);
        yield return true;

        var activeMon = (side == 0 ? left : right).GetComponent<GameMonitor>();
        if (!Singleton<UserDataManager>.Instance.GetUserData(side).IsEntry || activeMon == null) yield break;

        if (GameCtrlPrefabField?.GetValue(activeMon) is GameObject ctrlPrefab)
            PreGameCtrls[activeMon.transform] = PreparedGamePool.TakeActive(ctrlPrefab, activeMon.transform);
        yield return true;
    }

    private static IEnumerator<bool> StageResult(ResultProcess proc, ProcessDataContainer box, int side)
    {
        var prefs = AssetWarmup.Load<GameObject>("Process/Result/ResultProcess");
        GameObject left = null, right = null;
        if (side == 0) right = InvokeCreateMonitor(proc, prefs, box.RightMonitor);
        else left = InvokeCreateMonitor(proc, prefs, box.LeftMonitor);
        yield return true;

        DeferResultMonitorSubtrees = true;
        try
        {
            if (side == 0) left = InvokeCreateMonitor(proc, prefs, box.LeftMonitor);
            else right = InvokeCreateMonitor(proc, prefs, box.RightMonitor);
        }
        finally { DeferResultMonitorSubtrees = false; }
        EnqueuePreMonitors(proc, left, right);
        var activeMon = (side == 0 ? left : right).GetComponent<ResultMonitor>();
        yield return true;

        if (activeMon != null && ResultBgCanvasField?.GetValue(activeMon) is GameObject { activeSelf: false } bg) { bg.SetActive(true); yield return true; }
        if (activeMon != null && ResultMainField?.GetValue(activeMon) is CanvasGroup { gameObject.activeSelf: false } main) { main.gameObject.SetActive(true); yield return true; }

        var m0 = left.GetComponent<ResultMonitor>();
        var m1 = right.GetComponent<ResultMonitor>();
        m0.Initialize(0, Singleton<UserDataManager>.Instance.GetUserData(0).IsEntry);
        m1.Initialize(1, Singleton<UserDataManager>.Instance.GetUserData(1).IsEntry);
        DoneResultInit.Add(m0);
        DoneResultInit.Add(m1);
        yield return true;
    }

    private static IEnumerator<bool> StageMusicSelect(MusicSelectProcess proc, ProcessDataContainer box, int side)
    {
        var prefs = AssetWarmup.Load<GameObject>("Process/MusicSelect/MusicSelectProcess");
        var left = InvokeCreateMonitor(proc, prefs, box.LeftMonitor);
        var right = InvokeCreateMonitor(proc, prefs, box.RightMonitor);
        EnqueuePreMonitors(proc, left, right);
        yield return true;

        var activeMon = (side == 0 ? left : right).GetComponent<MusicSelectMonitor>();
        if (activeMon == null || !Singleton<UserDataManager>.Instance.GetUserData(side).IsEntry) yield break;

        var lists = new[]
        {
            MsMusicListField?.GetValue(activeMon) as DaisyChainList,
            MsNormalListField?.GetValue(activeMon) as DaisyChainList,
            MsMenuListField?.GetValue(activeMon) as DaisyChainList,
            MsGenreListField?.GetValue(activeMon) as DaisyChainList
        };
        foreach (var list in lists)
        {
            if (list == null) continue;
            while (!PreparedCards.InitChainStep(list, 6)) yield return true;
            yield return true;
        }

        MsProcessField?.SetValue(activeMon, proc);
        MsAssetMgrField?.SetValue(activeMon, box.assetManager);
        if (MsBtnCtrlField?.GetValue(activeMon) is ButtonSelectController btn) btn.Initialize(side, true);
        if (MsInfoBtnCtrlField?.GetValue(activeMon) is ButtonSelectController infoBtn) infoBtn.InitializeForInfo(side, true);
        if (MsDiffCtrlField?.GetValue(activeMon) is DifficultyContoroller diffCtrl) diffCtrl.Initialize(side, false);
        yield return true;

        var subsPerFrame = DualSideRuntime.InSong(1 - side) ? 1 : 3;
        for (var i = 0; i < MsSubPrefabs.Length; i++)
        {
            InstantiateMsSubPrefab(activeMon, proc, side, MsSubPrefabs[i]);
            if ((i + 1) % subsPerFrame == 0 || i == MsSubPrefabs.Length - 1) yield return true;
        }

        if (activeMon.IsActive()) MechaManager.LedIf[side].ButtonLedReset();
        if (GameManager.IsFreedomMode && MsFreedomPrefabField?.GetValue(activeMon) is GameObject freePref && MsMainField?.GetValue(activeMon) is CanvasGroup mainCg)
        {
            var anim = Object.Instantiate(freePref, mainCg.transform).GetComponent<Animator>();
            MsFreedomAnimField?.SetValue(activeMon, anim);
            anim.gameObject.SetActive(false);
        }
        DoneMsSetData.Add(activeMon);
        yield return true;

        foreach (var list in lists)
        {
            if (list is Monitor.MusicSelect.ChainList.MusicSelectDaisyChainList msList)
            {
                msList.AdvancedInitialize(proc, box.assetManager, side);
                DoneAdvancedInit.Add(msList);
            }
        }
        yield return true;

        var ud = Singleton<UserDataManager>.Instance.GetUserData(side);
        if (ud != null && ud.IsActiveMission()
            && MsMissionWinPrefabField?.GetValue(activeMon) is GameObject mPref && MsMissionWinParentField?.GetValue(activeMon) is GameObject mPar
            && MsMissionBtnPrefabField?.GetValue(activeMon) is GameObject bPref && MsMissionBtnParentField?.GetValue(activeMon) is GameObject bPar)
        {
            var mw = Object.Instantiate(mPref, mPar.transform);
            MsMissionWinField?.SetValue(activeMon, mw);
            var mwUi = mw.GetComponent<MissionWindowUI>();
            MsMissionWinUiField?.SetValue(activeMon, mwUi);
            MsMissionWinAnimField?.SetValue(activeMon, mw.GetComponent<Animator>());
            mwUi?.Initialize(side);
            yield return true;

            var mb = Object.Instantiate(bPref, bPar.transform);
            var mbUi = mb.GetComponent<MissionWindowOpenButtonUI>();
            MsMissionBtnUiField?.SetValue(activeMon, mbUi);
            mbUi?.Initialize();
            MsSetMissionAnimMethod?.Invoke(activeMon, ["Out"]);
            MsIsActiveMissionField?.SetValue(activeMon, true);
            DoneMsMissionInit.Add(activeMon);
            yield return true;
        }

        var hiddenMon = (side == 0 ? right : left).GetComponent<MusicSelectMonitor>();
        MsInitRivalMethod?.Invoke(activeMon, null);
        yield return true;
        MsInitNationalMethod?.Invoke(activeMon, null);
        yield return true;
        if (hiddenMon != null)
        {
            MsInitRivalMethod?.Invoke(hiddenMon, null);
            yield return true;
            MsInitNationalMethod?.Invoke(hiddenMon, null);
            yield return true;
        }
    }

    private static void InstantiateMsSubPrefab(MusicSelectMonitor mon, MusicSelectProcess proc, int side,
        (FieldInfo Prefab, FieldInfo Parent, FieldInfo Target, bool DisableAfter, string InitKind) spec)
    {
        if (spec.Prefab == null || spec.Parent == null || spec.Target == null) return;
        if (spec.Prefab.GetValue(mon) is not GameObject prefab || spec.Parent.GetValue(mon) is not Transform parent) return;

        var go = Object.Instantiate(prefab, parent);
        object val = spec.Target.FieldType == typeof(GameObject) ? go : go.GetComponent(spec.Target.FieldType);
        spec.Target.SetValue(mon, val);
        if (spec.DisableAfter) { go.SetActive(false); return; }
        if (spec.InitKind == null || val == null) return;

        switch (spec.InitKind)
        {
            case "InitializeBoolFalse":
                AccessTools.Method(val.GetType(), "Initialize", [typeof(bool)])?.Invoke(val, [false]);
                break;
            case "Initialize0":
                AccessTools.Method(val.GetType(), "Initialize", Type.EmptyTypes)?.Invoke(val, null);
                break;
            case "LongCaution":
                AccessTools.Method(val.GetType(), "Initialize", Type.EmptyTypes)?.Invoke(val, null);
                AccessTools.Method(val.GetType(), "SetVisable", [typeof(bool)])?.Invoke(val, [false]);
                break;
            case "FestaInfo":
                if (Singleton<FestaManager>.Instance.isOpenFesta && Singleton<FestaManager>.Instance.CanAttendFesta(side))
                {
                    var ud = Singleton<UserDataManager>.Instance.GetUserData(side);
                    var fs = Singleton<DataManager>.Instance.GetFestaSide(ud.userFestaData.festaSideId);
                    AccessTools.Method(val.GetType(), "SetDate")?.Invoke(val, [Singleton<FestaManager>.Instance.openFestaData.openEventId.id]);
                    AccessTools.Method(val.GetType(), "SetFestaColor")?.Invoke(val, [Utility.ConvertColor(fs.color)]);
                    AccessTools.Method(val.GetType(), "SetFestaSideName")?.Invoke(val, [fs.name.str]);
                }
                AccessTools.Method(val.GetType(), "SetVisable", [typeof(bool)])?.Invoke(val, [false]);
                break;
            case "PlayStatus":
            case "AchieveRate":
                AccessTools.Method(val.GetType(), "Initialize", [typeof(IMusicSelectProcess), typeof(int)])?.Invoke(val, [proc, side]);
                AccessTools.Method(val.GetType(), "SetActive", [typeof(bool)])?.Invoke(val, [false]);
                break;
        }
    }

    internal static void ReportStats()
    {
        if (_stagedCount > 0 || _preMonHits > 0)
            MelonLogger.Msg($"[DualSide] StagedStart stats: stagedProcesses={_stagedCount} preMonHits={_preMonHits}");
    }
}