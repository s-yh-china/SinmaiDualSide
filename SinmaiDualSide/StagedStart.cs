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
    private static readonly FieldInfo GameSeqField = AccessTools.Field(typeof(GameProcess), "_sequence");
    private static readonly FieldInfo GameMovieField = AccessTools.Field(typeof(GameProcess), "_gameMovie");
    private static readonly FieldInfo GameMonitorsField = AccessTools.Field(typeof(GameProcess), "_monitors");
    private static readonly FieldInfo SoundPlayersField = AccessTools.Field(typeof(SoundCtrl), "_players");
    private static readonly FieldInfo SoundAcbsField = AccessTools.Field(typeof(SoundCtrl), "_acbs");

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
    private static readonly FieldInfo MsMissionWinPrefabField = AccessTools.Field(typeof(MusicSelectMonitor), "_missionWindowPrefab");
    private static readonly FieldInfo MsMissionWinParentField = AccessTools.Field(typeof(MusicSelectMonitor), "_missionWindowParent");
    private static readonly FieldInfo MsMissionWinField = AccessTools.Field(typeof(MusicSelectMonitor), "_missionWindow");
    private static readonly FieldInfo MsMissionWinUiField = AccessTools.Field(typeof(MusicSelectMonitor), "_missionWindowUI");
    private static readonly FieldInfo MsMissionWinAnimField = AccessTools.Field(typeof(MusicSelectMonitor), "_missionWindowAnim");
    private static readonly FieldInfo MsMissionBtnPrefabField = AccessTools.Field(typeof(MusicSelectMonitor), "_missionWindowOpenButtonPrefab");
    private static readonly FieldInfo MsMissionBtnParentField = AccessTools.Field(typeof(MusicSelectMonitor), "_missionWindowOpenButtonParent");
    private static readonly FieldInfo MsMissionBtnUiField = AccessTools.Field(typeof(MusicSelectMonitor), "_missionWindowOpenButtonUI");
    private static readonly FieldInfo MsIsActiveMissionField = AccessTools.Field(typeof(MusicSelectMonitor), "_isActiveMission");
    private static readonly MethodInfo MsSetMissionAnimMethod = AccessTools.Method(typeof(MusicSelectMonitor), "SetMissionWindowAnim", new[] { typeof(string) });

    private static readonly Dictionary<ProcessManager, Job> ActiveJobs = new();
    private static readonly HashSet<ProcessBase> ReadyToStart = new();

    private static readonly Dictionary<ProcessBase, Queue<GameObject>> PreMonitors = new();
    private static readonly Dictionary<Transform, GameObject> PreGameCtrls = new();
    private static readonly HashSet<TrackStartMonitor> DoneTrackStartInit = new();
    private static readonly HashSet<ResultMonitor> DoneResultInit = new();
    private static readonly HashSet<MusicSelectMonitor> DoneMsSetData = new();
    private static readonly HashSet<MusicSelectMonitor> DoneMsMissionInit = new();
    private static readonly HashSet<DaisyChainList> DoneAdvancedInit = new();
    private static readonly HashSet<int> PreNotesScoreSides = new();
    private static readonly Dictionary<GameProcess, (float Since, bool Logged)> InitWatch = new();
    private static bool _suppressMissionInit;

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

        h.Patch(AccessTools.Method(typeof(MusicSelectMonitor), nameof(MusicSelectMonitor.Initialize), new[] { typeof(int), typeof(bool) }),
            prefix: new HarmonyMethod(typeof(StagedStart), nameof(BeforeMsMonitorInit)),
            finalizer: new HarmonyMethod(typeof(StagedStart), nameof(AfterMsMonitorInit)));
        var isActiveMission = AccessTools.Method(typeof(UserData), nameof(UserData.IsActiveMission), Type.EmptyTypes);
        if (isActiveMission != null)
            h.Patch(isActiveMission, prefix: new HarmonyMethod(typeof(StagedStart), nameof(SkipDoneMsMission)));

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
        h.Patch(AccessTools.Method(typeof(GameProcess), "OnUpdate", Type.EmptyTypes),
            postfix: new HarmonyMethod(typeof(StagedStart), nameof(WatchGameInitStuck)));
        h.Patch(AccessTools.Method(typeof(GameProcess), "OnRelease", Type.EmptyTypes),
            postfix: new HarmonyMethod(typeof(StagedStart), nameof(ClearGameInitWatch)));
    }

    // Logs exact readiness flags if any side stalls in GameSequence.Init for > 3 seconds.
    private static void WatchGameInitStuck(GameProcess __instance)
    {
        if (__instance == null || GameSeqField == null) return;
        int seq = Convert.ToInt32(GameSeqField.GetValue(__instance));
        if (seq != 0)
        {
            InitWatch.Remove(__instance);
            return;
        }
        float now = Time.realtimeSinceStartup;
        if (!InitWatch.TryGetValue(__instance, out var st))
        {
            InitWatch[__instance] = (now, false);
            return;
        }
        if (st.Logged || now - st.Since < 3.0f) return;
        InitWatch[__instance] = (st.Since, true);
        bool musicPrep = SoundManager.IsMusicPrepare();
        var movie = GameMovieField?.GetValue(__instance) as MovieController;
        bool moviePrep = movie != null && movie.IsMoviePrepare(0);
        var mons = GameMonitorsField?.GetValue(__instance) as GameMonitor[];
        bool m0 = mons != null && mons.Length > 0 && mons[0] != null && mons[0].IsReady();
        bool m1 = mons != null && mons.Length > 1 && mons[1] != null && mons[1].IsReady();
        int side = DualSide.Current;
        int song = side is 0 or 1 ? GameManager.SelectMusicID[side] : GameManager.SelectMusicID[0];
        string soundDiag = DescribeSoundState(side);
        MelonLogger.Warning($"[DualSide] GameProcess Init stuck >3s: side={side + 1}P song={song} musicPrep={musicPrep} moviePrep={moviePrep} mon0Ready={m0} mon1Ready={m1} {soundDiag}");

        if (!musicPrep && moviePrep && song > 0)
        {
            var music = Singleton<DataManager>.Instance.GetMusic(song);
            if (music != null)
            {
                int acbId = side == 1 ? (int)SoundManager.AcbID.Max : (int)SoundManager.AcbID.Music;
                AsyncCueSheet.InvalidateSlot(Singleton<SoundCtrl>.Instance, acbId);
                MelonLogger.Warning($"[DualSide] Retrying SoundManager.MusicPrepare({music.cueName.id}) for {side + 1}P (cache invalidated)");
                SoundManager.MusicPrepare(music.cueName.id);
            }
        }
    }

    private static string DescribeSoundState(int side)
    {
        try
        {
            var ctrl = Singleton<SoundCtrl>.Instance;
            int playerId = side == 1 ? (int)SoundManager.PlayerID.SystemEnd : (int)SoundManager.PlayerID.Music;
            int acbId = side == 1 ? (int)SoundManager.AcbID.Max : (int)SoundManager.AcbID.Music;
            var players = SoundPlayersField?.GetValue(ctrl) as System.Collections.IDictionary;
            var acbs = SoundAcbsField?.GetValue(ctrl) as System.Collections.IDictionary;
            string pStatus = "missing";
            if (players != null && players.Contains(playerId))
            {
                var pObj = players[playerId];
                var pField = AccessTools.Field(pObj.GetType(), "Player");
                var cri = pField?.GetValue(pObj) as CriAtomExPlayer;
                pStatus = cri != null ? cri.GetStatus().ToString() : "nullCri";
            }
            bool hasAcb = acbs != null && acbs.Contains(acbId);
            return $"pid={playerId} pStatus={pStatus} acbId={acbId} hasAcb={hasAcb} slot=[{AsyncCueSheet.DescribeSlot(acbId)}]";
        }
        catch (Exception ex) { return $"diagErr={ex.Message}"; }
    }

    private static void ClearGameInitWatch(GameProcess __instance)
    {
        if (__instance != null) InitWatch.Remove(__instance);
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

    private static void BeforeMsMonitorInit(MusicSelectMonitor __instance)
    {
        if (__instance != null && DoneMsMissionInit.Remove(__instance))
            _suppressMissionInit = true;
    }

    private static void AfterMsMonitorInit() => _suppressMissionInit = false;

    private static bool SkipDoneMsMission(ref bool __result)
    {
        if (!_suppressMissionInit) return true;
        __result = false;
        return false;
    }

    private static void EnterTrackedOnStart(ProcessBase __instance)
    {
        if (__instance is MusicSelectProcess)
            PreparedGamePool.WarmPlayerParticles();
        if (DualSide.Seeded && DualSide.Current is 0 or 1 && DualSide.InSong(1 - DualSide.Current))
            _activeOnStartProcess = __instance;
    }

    private static void ExitTrackedOnStart()
    {
        _activeOnStartProcess = null;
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
        // Step 1: wake both GameMonitors from pool.
        var prefs = ResourceCache.Load<GameObject>("Process/Game/GameProcess");
        var left = InvokeCreateMonitor(proc, prefs, box.LeftMonitor);
        var right = InvokeCreateMonitor(proc, prefs, box.RightMonitor);
        EnqueuePreMonitors(proc, left, right);
        yield return true;

        // Step 2: pre-mount the active GameCtrl shell only (leave GamePlayManager/NotesManager/HUD init to stock GameProcess.OnStart).
        var activeGo = side == 0 ? left : right;
        var activeMon = activeGo.GetComponent<GameMonitor>();
        bool isEntry = Singleton<UserDataManager>.Instance.GetUserData(side).IsEntry;
        if (!isEntry || activeMon == null) yield break;

        var ctrlPrefab = GameCtrlPrefabField?.GetValue(activeMon) as GameObject;
        if (ctrlPrefab != null)
        {
            var ctrlGo = PreparedGamePool.TakeActive(ctrlPrefab, activeMon.transform);
            PreGameCtrls[activeMon.transform] = ctrlGo;
        }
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

        // Steps 2..N: initialize and wake each DaisyChainList incrementally behind the curtain so first Deploy does not spike.
        var chainSpecs = new (DaisyChainList List, int PerStep, int MaxWake)[]
        {
            (MsMusicListField?.GetValue(activeMon) as DaisyChainList, 2, 11),
            (MsNormalListField?.GetValue(activeMon) as DaisyChainList, 3, 11),
            (MsMenuListField?.GetValue(activeMon) as DaisyChainList, 1, 6),
            (MsGenreListField?.GetValue(activeMon) as DaisyChainList, 3, 11),
        };
        foreach (var spec in chainSpecs)
        {
            if (spec.List == null) continue;
            while (!PreparedCards.InitChainStep(spec.List, spec.PerStep, spec.MaxWake)) yield return true;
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
        foreach (var spec in chainSpecs)
        {
            if (spec.List is Monitor.MusicSelect.ChainList.MusicSelectDaisyChainList msList)
            {
                msList.AdvancedInitialize(proc, box.assetManager, side);
                DoneAdvancedInit.Add(msList);
            }
        }
        yield return true;

        // Pre-instantiate MissionWindow and OpenButton (1 prefab/frame) for logged-in accounts with active missions.
        var ud = Singleton<UserDataManager>.Instance.GetUserData(side);
        if (ud != null && ud.IsActiveMission()
            && MsMissionWinPrefabField?.GetValue(activeMon) is GameObject mPref
            && MsMissionWinParentField?.GetValue(activeMon) is GameObject mPar
            && MsMissionBtnPrefabField?.GetValue(activeMon) is GameObject bPref
            && MsMissionBtnParentField?.GetValue(activeMon) is GameObject bPar)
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
            MsSetMissionAnimMethod?.Invoke(activeMon, new object[] { "Out" });
            MsIsActiveMissionField?.SetValue(activeMon, true);
            DoneMsMissionInit.Add(activeMon);
            yield return true;
        }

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