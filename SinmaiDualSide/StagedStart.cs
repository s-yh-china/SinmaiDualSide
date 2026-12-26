using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using IO;
using MAI2.Util;
using Manager;
using MelonLoader;
using Monitor;
using Monitor.Game;
using Process;
using UI.DaisyChainList;
using UnityEngine;
using Util;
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
    private static readonly MethodInfo GameIsPartyPlayMethod = AccessTools.Method(typeof(GameProcess), "IsPartyPlay", Type.EmptyTypes);

    // MusicSelectMonitor.SetData fields for staged instantiation.
    private static readonly FieldInfo MsProcessField = AccessTools.Field(typeof(MusicSelectMonitor), "_musicSelect");
    private static readonly FieldInfo MsAssetMgrField = AccessTools.Field(typeof(MusicSelectMonitor), "_assetManager");
    private static readonly FieldInfo MsBtnCtrlField = AccessTools.Field(typeof(MusicSelectMonitor), "_buttonController");
    private static readonly FieldInfo MsInfoBtnCtrlField = AccessTools.Field(typeof(MusicSelectMonitor), "_infoButtonController");
    private static readonly FieldInfo MsDiffCtrlField = AccessTools.Field(typeof(MusicSelectMonitor), "_difficultyContoroller");
    private static readonly FieldInfo MsMainField = AccessTools.Field(typeof(MonitorBase), "Main");

    private static readonly (FieldInfo Prefab, FieldInfo Parent, FieldInfo Target, bool DisableAfter, string InitMethod)[] MsSubPrefabs =
    {
        BuildMsSub("_extraInfoObj", "_extraInfoParent", "_extraInfo", false, "InitializeBoolFalse"),
        BuildMsSub("_originalSelectorBackgroundObject", "_selectorBackgroundObjectTargetParent", "_selectorBgController", false, null),
        BuildMsSub("_originalUtageDecoBGObj", "_selectorBackgroundObjectTargetParent", "_utageDecoBGController", true, null),
        BuildMsSub("_categorySelectorBackgroundObject", "_selectorBackgroundObjectTargetParent", "_genreSelectorBgController", true, null),
        BuildMsSub("_originalChallengeDecoBGObj", "_testChallengeDecoBGTargetParent", "_challengeDecoBGController", true, null),
        BuildMsSub("_originalChallengeBGObj", "_testChallengeBGTargetParent", "_challengeBGController", true, null),
        BuildMsSub("_originalUtageBGObj", "_testChallengeBGTargetParent", "_utageBG", true, null),
        BuildMsSub("_originalCourseBGObj", "_courseBGParent", "_courseBg", true, null),
        BuildMsSub("_originalCourseInfoObj", "_courseInfoParent", "_courseInfo", true, null),
        BuildMsSub("_originalCourseTransitionObj", "_courseTransitionParent", "_courseTransition", true, null),
        BuildMsSub("_longMusicCautionPrefab", "_longMusicCautionParent", "_longMusicCautionController", false, "LongCaution"),
        BuildMsSub("festaDecoBgObj", "_festaDecoBGParent", "_festaSelectorController", true, null),
        BuildMsSub("_originalSeasonRankingObj", "_seasonRankingParent", "_seasonPointRankingInfo", true, null),
        BuildMsSub("_originalFestaInfoObj", "_festaInfoParent", "_festaInfoController", false, "FestaInfo"),
        BuildMsSub("_originalTrialInfoObj", "_trialInfoParent", "_trialInfo", false, "Initialize0"),
        BuildMsSub("_passTicketStatusObj", "_passTicketStatusParent", "_passTicketStatus", false, "Initialize0"),
        BuildMsSub("_utageCommentObj", "_utageCommentParent", "_utageCommentController", true, null),
        BuildMsSub("_utageFixedOptionObj", "_utageFixedOptionParent", "_utageFixedOptionController", true, null),
        BuildMsSub("_originalMusicPlayStatusObj", "_musicPlayStatusTargetParent", "_musicPlayStatusController", false, "PlayStatus"),
        BuildMsSub("_originalAchievementRateObj", "_achievementRateTargetParent", "_achievementRateController", false, "AchieveRate"),
    };

    private static readonly FieldInfo MsFreedomPrefabField = AccessTools.Field(typeof(MusicSelectMonitor), "_originalFreedomModeTimeUp");
    private static readonly FieldInfo MsFreedomAnimField = AccessTools.Field(typeof(MusicSelectMonitor), "_freedomModeTimeUpAnimator");
    private static readonly FieldInfo MspCatSortField = AccessTools.Field(typeof(MusicSelectProcess), "_categorySortSetting");
    private static readonly FieldInfo MspMusicSortField = AccessTools.Field(typeof(MusicSelectProcess), "_musicSortSetting");

    private static readonly Dictionary<ProcessManager, Job> ActiveJobs = new();
    private static readonly HashSet<ProcessBase> ReadyToStart = new();

    private static readonly Dictionary<ProcessBase, Queue<GameObject>> PreMonitors = new();
    private static readonly Dictionary<Transform, GameObject> PreGameCtrls = new();
    private static readonly HashSet<GameCtrl> DoneLuncher = new();
    private static readonly HashSet<GameCtrl> DonePool = new();
    private static readonly HashSet<GameMonitor> DoneGameDisp = new();
    private static readonly HashSet<TrackStartMonitor> DoneTrackStartInit = new();
    private static readonly HashSet<ResultMonitor> DoneResultInit = new();
    private static readonly HashSet<MusicSelectMonitor> DoneMsSetData = new();
    private static readonly HashSet<DaisyChainList> DoneAdvancedInit = new();
    private static readonly HashSet<int> PreGamePlayReadySides = new();
    private static readonly HashSet<int> PreNotesScoreSides = new();

    private static MusicSelectProcess _cachedSortProc;
    private static object _cachedSortCat, _cachedSortMusic, _cachedSortResult;

    private static readonly Dictionary<ResultProcess, (int Frame, List<Action> List)> DeferredResultActions = new();
    private static readonly Dictionary<MusicSelectProcess, (int Frame, List<Action> List)> DeferredMusicStartSeqs = new();
    private static ProcessBase _activeOnStartProcess;
    private static int _stagedCount, _preMonHits;

    internal static bool DeferResultMonitorSubtrees { get; private set; }

    private static (FieldInfo, FieldInfo, FieldInfo, bool, string) BuildMsSub(string prefab, string parent, string target, bool disableAfter, string initMethod) =>
        (AccessTools.Field(typeof(MusicSelectMonitor), prefab),
         AccessTools.Field(typeof(MusicSelectMonitor), parent),
         AccessTools.Field(typeof(MusicSelectMonitor), target),
         disableAfter, initMethod);

    internal static void Install(HarmonyLib.Harmony h)
    {
        // Priority.Low so DualSide.TurnBegins switches DualSide.Current first.
        h.Patch(AccessTools.Method(typeof(ProcessManager), nameof(ProcessManager.Update)),
            prefix: new HarmonyMethod(typeof(StagedStart), nameof(BeforeProcessManagerUpdate)) { priority = Priority.Low });
        h.Patch(AccessTools.Method(typeof(ProcessManager), nameof(ProcessManager.AddProcess), new[] { typeof(ProcessBase), typeof(byte) }),
            postfix: new HarmonyMethod(typeof(StagedStart), nameof(AfterAddProcess)));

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

        h.Patch(AccessTools.Method(typeof(MusicSelectMonitor), nameof(MusicSelectMonitor.SetData)),
            prefix: new HarmonyMethod(typeof(StagedStart), nameof(SkipDoneMsSetData)));
        if (MsInitRivalMethod != null)
            h.Patch(MsInitRivalMethod, prefix: new HarmonyMethod(typeof(StagedStart), nameof(SkipDoneMsRival)));
        if (MsInitNationalMethod != null)
            h.Patch(MsInitNationalMethod, prefix: new HarmonyMethod(typeof(StagedStart), nameof(SkipDoneMsNational)));
        h.Patch(AccessTools.Method(typeof(NotesListManager), nameof(NotesListManager.CreateScore)),
            prefix: new HarmonyMethod(typeof(StagedStart), nameof(SkipPreNotesCreateScore)));

        var skipAdv = new HarmonyMethod(typeof(StagedStart), nameof(SkipDoneAdvancedInit));
        foreach (var t in new[]
        {
            AccessTools.TypeByName("Monitor.MusicSelect.ChainList.MusicSelectChainList"),
            AccessTools.TypeByName("Monitor.MusicSelect.ChainList.NormalChainList"),
            AccessTools.TypeByName("Monitor.MusicSelect.ChainList.MenuChainList"),
            AccessTools.TypeByName("Monitor.MusicSelect.ChainList.GenreSelectChainList"),
            AccessTools.TypeByName("Monitor.MusicSelect.ChainList.MusicSelectDaisyChainList"),
        })
        {
            var m = t == null ? null : AccessTools.DeclaredMethod(t, "AdvancedInitialize");
            if (m != null) h.Patch(m, prefix: skipAdv);
        }

        var catSort = AccessTools.Method(typeof(MusicSelectProcess), "CategoryTabSort");
        if (catSort != null)
        {
            h.Patch(catSort,
                prefix: new HarmonyMethod(typeof(StagedStart), nameof(ReuseCachedCategorySort)),
                postfix: new HarmonyMethod(typeof(StagedStart), nameof(StoreCachedCategorySort)));
        }

        // Defer ResultMonitor.SetStartData and TimelineInterpretation to the first frames of ResultProcess.OnUpdate (still behind FadeProcess).
        h.Patch(AccessTools.Method(typeof(ResultProcess), "OnStart", Type.EmptyTypes),
            prefix: new HarmonyMethod(typeof(StagedStart), nameof(EnterTrackedOnStart)),
            finalizer: new HarmonyMethod(typeof(StagedStart), nameof(ExitTrackedOnStart)));
        h.Patch(AccessTools.Method(typeof(ResultMonitor), nameof(ResultMonitor.SetStartData)),
            prefix: new HarmonyMethod(typeof(StagedStart), nameof(DeferResultSetStartData)));
        h.Patch(AccessTools.Method(typeof(ResultMonitor), nameof(ResultMonitor.TimelineInterpretation)),
            prefix: new HarmonyMethod(typeof(StagedStart), nameof(DeferResultTimeline)));
        h.Patch(AccessTools.Method(typeof(ResultProcess), "OnUpdate", Type.EmptyTypes),
            prefix: new HarmonyMethod(typeof(StagedStart), nameof(FlushResultAction)));

        // Defer MusicSelect sub-sequence OnStartSequence to the first frame of MusicSelectProcess.OnUpdate (MainSequence.Init has 4 black frames).
        h.Patch(AccessTools.Method(typeof(MusicSelectProcess), "OnStart", Type.EmptyTypes),
            prefix: new HarmonyMethod(typeof(StagedStart), nameof(EnterTrackedOnStart)),
            finalizer: new HarmonyMethod(typeof(StagedStart), nameof(ExitTrackedOnStart)));
        foreach (var sub in new[] { "GenreSelectSequence", "MusicSelectSequence", "MenuSelectSequence" })
        {
            var st = AccessTools.TypeByName("Process.SubSequence." + sub);
            var m = st == null ? null : AccessTools.DeclaredMethod(st, "OnStartSequence");
            if (m != null) h.Patch(m, prefix: new HarmonyMethod(typeof(StagedStart), nameof(DeferMusicStartSeq)));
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
    private static bool SkipDoneMsSetData(MusicSelectMonitor __instance) => !DoneMsSetData.Remove(__instance);
    private static bool SkipDoneMsRival(MusicSelectMonitor __instance) => MsRivalObjField?.GetValue(__instance) == null;
    private static bool SkipDoneMsNational(MusicSelectMonitor __instance) => MsNationalObjField?.GetValue(__instance) == null;
    private static bool SkipDoneAdvancedInit(DaisyChainList __instance) => !DoneAdvancedInit.Remove(__instance);

    private static bool SkipPreNotesCreateScore()
    {
        int side = DualSide.Current;
        return side < 0 || !PreNotesScoreSides.Remove(side);
    }

    private static bool ReuseCachedCategorySort(MusicSelectProcess __instance, ref object __result)
    {
        if (!ReferenceEquals(_activeOnStartProcess, __instance) || !ReferenceEquals(_cachedSortProc, __instance) || _cachedSortResult == null)
            return true;
        if (Equals(MspCatSortField?.GetValue(__instance), _cachedSortCat) && Equals(MspMusicSortField?.GetValue(__instance), _cachedSortMusic))
        {
            __result = _cachedSortResult;
            return false;
        }
        return true;
    }

    private static void StoreCachedCategorySort(MusicSelectProcess __instance, object __result)
    {
        if (!ReferenceEquals(_activeOnStartProcess, __instance) || __result == null) return;
        _cachedSortProc = __instance;
        _cachedSortCat = MspCatSortField?.GetValue(__instance);
        _cachedSortMusic = MspMusicSortField?.GetValue(__instance);
        _cachedSortResult = __result;
    }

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

    private static void ExitTrackedOnStart()
    {
        _activeOnStartProcess = null;
        _cachedSortProc = null;
        _cachedSortResult = null;
    }

    private static bool DeferResultSetStartData(ResultMonitor __instance, Animator clearRankOriginal, MusicClearrankID clearRank, int difficulty, ResultProcess.ResultScoreViewType resultScoreViewType, bool isSingle, bool isClear, int naviCharaID, bool isUtage)
    {
        if (_activeOnStartProcess is not ResultProcess rp || __instance == null || !__instance.IsActive()) return true;
        if (!DeferredResultActions.TryGetValue(rp, out var entry))
            DeferredResultActions[rp] = entry = (Time.frameCount, new List<Action>(4));
        entry.List.Add(() => __instance.SetStartData(clearRankOriginal, clearRank, difficulty, resultScoreViewType, isSingle, isClear, naviCharaID, isUtage));
        return false;
    }

    private static bool DeferResultTimeline(ResultMonitor __instance)
    {
        if (_activeOnStartProcess is not ResultProcess rp || __instance == null || !__instance.IsActive()) return true;
        if (!DeferredResultActions.TryGetValue(rp, out var entry))
            DeferredResultActions[rp] = entry = (Time.frameCount, new List<Action>(4));
        entry.List.Add(() => __instance.TimelineInterpretation());
        return false;
    }

    private static bool FlushResultAction(ResultProcess __instance)
    {
        if (!DeferredResultActions.TryGetValue(__instance, out var entry) || entry.List.Count == 0) return true;
        if (Time.frameCount <= entry.Frame) return false;
        var act = entry.List[0];
        entry.List.RemoveAt(0);
        if (entry.List.Count == 0) DeferredResultActions.Remove(__instance);
        else DeferredResultActions[__instance] = (Time.frameCount, entry.List);
        act();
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
        else DeferredMusicStartSeqs[__instance] = (Time.frameCount, entry.List);
        act();
        return false;
    }

    // Intercepts heavy processes added mid-Update (such as NextTrackProcess added by ResultProcess) before the loop executes them same-frame.
    private static void AfterAddProcess(ProcessManager __instance, ProcessBase process)
    {
        if (!DualSide.Seeded || DualSide.Current is not (0 or 1) || process == null) return;
        if (ActiveJobs.ContainsKey(__instance) || ReadyToStart.Contains(process)) return;
        int side = DualSide.Current;
        if (!DualSide.InSong(1 - side)) return;
        var list = ProcessListRef(__instance);
        if (list == null) return;

        for (var node = list.Last; node != null; node = node.Previous)
        {
            if (!ReferenceEquals(node.Value.Process, process)) continue;
            if (node.Value.State != ProcessManager.ProcessState.Start) return;
            var steps = CreateSteps(process, side);
            if (steps == null) return;
            node.Value.State = ProcessManager.ProcessState.Expried;
            ActiveJobs[__instance] = new Job { Control = node.Value, Steps = steps };
            _stagedCount++;
            return;
        }
    }

    // Holds off StagedStart steps on any frame where an outgoing process is queued for OnRelease in LateUpdate.
    private static bool HasPendingRelease(LinkedList<ProcessManager.ProcessControle> list)
    {
        for (var n = list.First; n != null; n = n.Next)
            if (n.Value.State == ProcessManager.ProcessState.Released) return true;
        return false;
    }

    private static void BeforeProcessManagerUpdate(ProcessManager __instance)
    {
        if (!DualSide.Seeded || DualSide.Current is not (0 or 1)) return;
        var list = ProcessListRef(__instance);
        if (list == null) return;

        // Advance active staged job by 1 micro-step this frame (skip if an OnRelease is pending in LateUpdate).
        if (ActiveJobs.TryGetValue(__instance, out var job))
        {
            if (HasPendingRelease(list)) return;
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

            // Pause on this frame so any concurrent OnRelease finishes cleanly before Step 1 runs next frame.
            ctrl.State = ProcessManager.ProcessState.Expried;
            ActiveJobs[__instance] = new Job { Control = ctrl, Steps = steps };
            _stagedCount++;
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

    private static void EnqueuePreMonitors(ProcessBase proc, params GameObject[] items)
    {
        var q = new Queue<GameObject>(items.Length);
        foreach (var go in items) q.Enqueue(go);
        PreMonitors[proc] = q;
    }

    private static IEnumerator<bool> CreateSteps(ProcessBase proc, int side)
    {
        var container = ContainerField?.GetValue(proc) as ProcessDataContainer;
        if (container == null) return null;

        if (proc is GameProcess gp) return StageGame(gp, container, side);
        if (proc is TrackStartProcess tsp) return StageTrackStart(tsp, container);
        if (proc is ResultProcess rp) return StageResult(rp, container, side);
        if (proc is NextTrackProcess ntp) return StageNextTrack(ntp, container);
        if (proc is MusicSelectProcess msp) return StageMusicSelect(msp, container, side);
        return null;
    }

    private static IEnumerator<bool> StageTrackStart(TrackStartProcess proc, ProcessDataContainer box)
    {
        var prefs = ResourceCache.Load<GameObject>("Process/TrackStart/TrackStartProcess");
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
        var prefs = ResourceCache.Load<GameObject>("Process/NextTrack/NextTrackProcess");
        var left = InvokeCreateMonitor(proc, prefs, box.LeftMonitor);
        var right = InvokeCreateMonitor(proc, prefs, box.RightMonitor);
        yield return true;

        bool isFesta = Singleton<FestaManager>.Instance.IsFestaAppearance();
        var mainFadePref = ResourceCache.Load<GameObject>(isFesta ? "Process/ChangeScreen/Prefabs/ChangeScreen_03" : "Process/ChangeScreen/Prefabs/ChangeScreen_01");
        var subFadePref = ResourceCache.Load<GameObject>("Process/ChangeScreen/Prefabs/Sub_ChangeScreen");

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
        var prefs = ResourceCache.Load<GameObject>("Process/Game/GameProcess");
        var left = InvokeCreateMonitor(proc, prefs, box.LeftMonitor);
        var right = InvokeCreateMonitor(proc, prefs, box.RightMonitor);
        EnqueuePreMonitors(proc, left, right);
        yield return true;

        var activeGo = side == 0 ? left : right;
        var activeMon = activeGo.GetComponent<GameMonitor>();
        bool isEntry = Singleton<UserDataManager>.Instance.GetUserData(side).IsEntry;
        if (!isEntry || activeMon == null) yield break;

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
            activeCtrl.CreateNoteLuncher();
            DoneLuncher.Add(activeCtrl);
            yield return true;

            activeCtrl.CreateNotePool();
            DonePool.Add(activeCtrl);
            yield return true;
        }

        GameMonIdxField?.SetValue(activeMon, side);
        GameMonNoteMngField?.SetValue(activeMon, NotesManager.Instance(side));
        activeMon.AllHideGameDispCtrl();
        activeMon.InitGameDispCtrl();
        DoneGameDisp.Add(activeMon);
        yield return true;
    }

    private static IEnumerator<bool> StageResult(ResultProcess proc, ProcessDataContainer box, int side)
    {
        var prefs = ResourceCache.Load<GameObject>("Process/Result/ResultProcess");
        GameObject left = null, right = null;
        // Step 1: wake lightweight hidden seat.
        if (side == 0) right = InvokeCreateMonitor(proc, prefs, box.RightMonitor);
        else left = InvokeCreateMonitor(proc, prefs, box.LeftMonitor);
        yield return true;

        // Step 2: wake active ResultMonitor root shell with Main & background Canvas temporarily disabled.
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

        // Step 3: wake active ResultMonitor background Canvas.
        if (activeMon != null && ResultBgCanvasField?.GetValue(activeMon) is GameObject bg && !bg.activeSelf)
        {
            bg.SetActive(true);
            yield return true;
        }

        // Step 4: wake active ResultMonitor Main UI tree.
        if (activeMon != null && ResultMainField?.GetValue(activeMon) is CanvasGroup main && !main.gameObject.activeSelf)
        {
            main.gameObject.SetActive(true);
            yield return true;
        }

        // Step 5: run ResultMonitor.Initialize on both monitors.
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
        // Step 1: wake both empty MusicSelectMonitor shells.
        var prefs = ResourceCache.Load<GameObject>("Process/MusicSelect/MusicSelectProcess");
        var left = InvokeCreateMonitor(proc, prefs, box.LeftMonitor);
        var right = InvokeCreateMonitor(proc, prefs, box.RightMonitor);
        EnqueuePreMonitors(proc, left, right);
        yield return true;

        var activeMon = (side == 0 ? left : right).GetComponent<MusicSelectMonitor>();
        if (activeMon == null || !Singleton<UserDataManager>.Instance.GetUserData(side).IsEntry) yield break;

        // Steps 2..9: initialize each DaisyChainList across 2 frames (6 cards per frame).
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
            while (!PreparedCards.InitChainStep(list, 6)) yield return true;
            yield return true;
        }

        // Steps 10..16: execute active MusicSelectMonitor.SetData across multiple frames (3 sub-prefabs per frame).
        MsProcessField?.SetValue(activeMon, proc);
        MsAssetMgrField?.SetValue(activeMon, box.assetManager);
        if (MsBtnCtrlField?.GetValue(activeMon) is ButtonSelectController btn) btn.Initialize(side, true);
        if (MsInfoBtnCtrlField?.GetValue(activeMon) is ButtonSelectController infoBtn) infoBtn.InitializeForInfo(side, true);
        if (MsDiffCtrlField?.GetValue(activeMon) is DifficultyContoroller diffCtrl) diffCtrl.Initialize(side, false);
        yield return true;

        // Steps 10..29: instantiate 1 MusicSelectMonitor sub-prefab per frame so no frame exceeds 16ms.
        for (int i = 0; i < MsSubPrefabs.Length; i++)
        {
            InstantiateMsSubPrefab(activeMon, proc, side, MsSubPrefabs[i]);
            yield return true;
        }

        if (activeMon.IsActive()) MechaManager.LedIf[side].ButtonLedReset();
        if (GameManager.IsFreedomMode
            && MsFreedomPrefabField?.GetValue(activeMon) is GameObject freePref
            && MsMainField?.GetValue(activeMon) is CanvasGroup mainCg)
        {
            var anim = Object.Instantiate(freePref, mainCg.transform).GetComponent<Animator>();
            MsFreedomAnimField?.SetValue(activeMon, anim);
            anim.gameObject.SetActive(false);
        }
        DoneMsSetData.Add(activeMon);
        yield return true;

        // Pre-run AdvancedInitialize on all 4 chains (caches ~60 sprite loads off MusicSelectProcess.OnStart).
        foreach (var list in lists)
        {
            if (list is Monitor.MusicSelect.ChainList.MusicSelectDaisyChainList msList)
            {
                msList.AdvancedInitialize(proc, box.assetManager, side);
                DoneAdvancedInit.Add(msList);
            }
        }
        yield return true;

        // Pre-instantiate RivalDataObject and NationalDataObject on 1 prefab per frame (both seats so Monitor.Initialize does zero Instantiate).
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

        // Pre-run NotesListManager.CreateScore off the main OnStart frame.
        Singleton<NotesListManager>.Instance.CreateScore();
        PreNotesScoreSides.Add(side);
        yield return true;
    }

    private static void InstantiateMsSubPrefab(
        MusicSelectMonitor mon,
        MusicSelectProcess proc,
        int side,
        (FieldInfo Prefab, FieldInfo Parent, FieldInfo Target, bool DisableAfter, string InitKind) spec)
    {
        if (spec.Prefab == null || spec.Parent == null || spec.Target == null) return;
        if (spec.Prefab.GetValue(mon) is not GameObject prefab || spec.Parent.GetValue(mon) is not Transform parent) return;

        var go = Object.Instantiate(prefab, parent);
        object val = spec.Target.FieldType == typeof(GameObject) ? go : go.GetComponent(spec.Target.FieldType);
        spec.Target.SetValue(mon, val);

        if (spec.DisableAfter)
        {
            go.SetActive(false);
            return;
        }

        if (spec.InitKind == null || val == null) return;
        switch (spec.InitKind)
        {
            case "InitializeBoolFalse":
                AccessTools.Method(val.GetType(), "Initialize", new[] { typeof(bool) })?.Invoke(val, new object[] { false });
                break;
            case "Initialize0":
                AccessTools.Method(val.GetType(), "Initialize", Type.EmptyTypes)?.Invoke(val, null);
                break;
            case "LongCaution":
                AccessTools.Method(val.GetType(), "Initialize", Type.EmptyTypes)?.Invoke(val, null);
                AccessTools.Method(val.GetType(), "SetVisable", new[] { typeof(bool) })?.Invoke(val, new object[] { false });
                break;
            case "FestaInfo":
                if (Singleton<FestaManager>.Instance.isOpenFesta && Singleton<FestaManager>.Instance.CanAttendFesta(side))
                {
                    var ud = Singleton<UserDataManager>.Instance.GetUserData(side);
                    var fs = Singleton<DataManager>.Instance.GetFestaSide(ud.userFestaData.festaSideId);
                    AccessTools.Method(val.GetType(), "SetDate")?.Invoke(val, new object[] { Singleton<FestaManager>.Instance.openFestaData.openEventId.id });
                    AccessTools.Method(val.GetType(), "SetFestaColor")?.Invoke(val, new object[] { Utility.ConvertColor(fs.color) });
                    AccessTools.Method(val.GetType(), "SetFestaSideName")?.Invoke(val, new object[] { fs.name.str });
                }
                AccessTools.Method(val.GetType(), "SetVisable", new[] { typeof(bool) })?.Invoke(val, new object[] { false });
                break;
            case "PlayStatus":
            case "AchieveRate":
                AccessTools.Method(val.GetType(), "Initialize", new[] { typeof(IMusicSelectProcess), typeof(int) })?.Invoke(val, new object[] { proc, side });
                AccessTools.Method(val.GetType(), "SetActive", new[] { typeof(bool) })?.Invoke(val, new object[] { false });
                break;
        }
    }

    internal static void ReportStats()
    {
        if (_stagedCount > 0 || _preMonHits > 0)
            MelonLogger.Msg($"[DualSide] StagedStart stats: stagedProcesses={_stagedCount} preMonHits={_preMonHits}");
    }
}