using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using DB;
using HarmonyLib;
using MAI2.Util;
using Manager;
using Manager.MaiStudio;
using Manager.Party.Party;
using Manager.UserDatas;
using MelonLoader;
using Monitor;
using Monitor.MusicSelect.ChainList;
using Net.VO.Mai2;
using Process;
using UI.DaisyChainList;
using UnityEngine;
using Util;
using Type = System.Type;

namespace SinmaiDualSide;

// Spreads Genre/Music/Menu chain deploys (1 card/frame), avoids SetActive(false) Canvas teardown on chain switches, and skips Animator.Rebind while split.
internal static class ProgressiveDeploy
{
    private sealed class PendingFill
    {
        internal DaisyChainList List;
        internal Queue<Action> Steps;
        internal int DeferredFromFrame;
    }

    private static readonly FieldInfo SpotArrayField = AccessTools.Field(typeof(DaisyChainList), "SpotArray");
    private static readonly FieldInfo CurrentCoroutineField = AccessTools.Field(typeof(DaisyChainList), "CurrentCoroutine");
    private static readonly FieldInfo MusicCorutineField = AccessTools.Field(typeof(MusicSelectChainList), "_corutine");
    private static readonly FieldInfo MusicIsDiffField = AccessTools.Field(typeof(MusicSelectChainList), "_isDifficultySelect");
    private static readonly FieldInfo SelectProcessField = AccessTools.Field(typeof(MusicSelectDaisyChainList), "SelectProcess");
    private static readonly FieldInfo AssetManagerField = AccessTools.Field(typeof(MusicSelectDaisyChainList), "AssetManager");
    private static readonly FieldInfo MonitorIndexField = AccessTools.Field(typeof(MusicSelectDaisyChainList), "MonitorIndex");
    private static readonly FieldInfo MenuMusicListField = AccessTools.Field(typeof(MenuChainList), "_musicSelectChainList");
    private static readonly MethodInfo GetTrialNgMethod = AccessTools.Method(typeof(MenuChainList), "GetTrialNGReason");
    private static readonly MethodInfo GetChainGeneric = AccessTools.Method(typeof(DaisyChainList), "GetChain");
    private static readonly MethodInfo GetSeparateMethod = AccessTools.Method(typeof(DaisyChainList), "GetSeparate", new[] { typeof(string), typeof(string) });
    private static readonly MethodInfo SetSpotMethod = AccessTools.Method(typeof(DaisyChainList), "SetSpot", new[] { typeof(int), typeof(ChainObject) });

    private static readonly MethodInfo GetGenreChainMethod = GetChainGeneric?.MakeGenericMethod(typeof(GenreChainCardObject));
    private static readonly MethodInfo GetMusicChainMethod = GetChainGeneric?.MakeGenericMethod(typeof(MusicChainCardObejct));
    private static readonly MethodInfo GetMenuChainMethod = GetChainGeneric?.MakeGenericMethod(typeof(MenuCardObject));

    private static readonly FieldInfo MenuObjListField = AccessTools.Field(typeof(MenuCardObject), "_menuObjectList");
    private static readonly FieldInfo MenuRightAnimField = AccessTools.Field(typeof(MenuCardObject), "_rightButtonAnimators");
    private static readonly FieldInfo MenuLeftAnimField = AccessTools.Field(typeof(MenuCardObject), "_leftButtonAnimators");
    private static readonly FieldInfo MenuDurationField = AccessTools.Field(typeof(MenuCardObject), "_duration");
    private static readonly FieldInfo MenuTypeField = AccessTools.Field(typeof(MenuCardObject), "_type");
    private static readonly FieldInfo MenuRectField = AccessTools.Field(typeof(MenuCardObject), "_rect");
    private static readonly FieldInfo MenuOptionCardField = AccessTools.Field(typeof(MenuCardObject), "_optionCard");

    private static readonly Dictionary<DaisyChainList, PendingFill> Active = new();
    private static readonly int[] FillOrder = { 5, 4, 6, 3, 7, 2, 8, 1, 9, 0, 10 };
    private static int _genreDeploys, _musicDeploys, _menuDeploys, _fastMenuInits;
    internal static int LastWorkFrame { get; private set; } = -1;

    internal static void Install(HarmonyLib.Harmony h)
    {
        h.Patch(AccessTools.Method(typeof(GenreSelectChainList), nameof(GenreSelectChainList.DeployGenreList)),
            prefix: new HarmonyMethod(typeof(ProgressiveDeploy), nameof(BeforeDeployGenreList)));
        h.Patch(AccessTools.Method(typeof(MusicSelectChainList), nameof(MusicSelectChainList.DeployMusicList)),
            prefix: new HarmonyMethod(typeof(ProgressiveDeploy), nameof(BeforeDeployMusicList)));
        h.Patch(AccessTools.Method(typeof(MenuChainList), nameof(MenuChainList.Deploy)),
            prefix: new HarmonyMethod(typeof(ProgressiveDeploy), nameof(BeforeDeployMenuList)));

        h.Patch(AccessTools.Method(typeof(DaisyChainList), nameof(DaisyChainList.ViewUpdate)),
            prefix: new HarmonyMethod(typeof(ProgressiveDeploy), nameof(StepPending)));
        h.Patch(AccessTools.Method(typeof(DaisyChainList), nameof(DaisyChainList.RemoveAll)),
            prefix: new HarmonyMethod(typeof(ProgressiveDeploy), nameof(CancelPending)));

        var flush = new HarmonyMethod(typeof(ProgressiveDeploy), nameof(FlushPending));
        foreach (var m in new[]
        {
            AccessTools.Method(typeof(DaisyChainList), nameof(DaisyChainList.Scroll)),
            AccessTools.Method(typeof(DaisyChainList), nameof(DaisyChainList.SetScrollCard)),
            AccessTools.Method(typeof(DaisyChainList), nameof(DaisyChainList.PlayOut)),
            AccessTools.Method(typeof(MenuChainList), nameof(MenuChainList.ChangeDifficulty)),
            AccessTools.Method(typeof(MenuChainList), nameof(MenuChainList.SetVolume)),
            AccessTools.Method(typeof(MenuChainList), nameof(MenuChainList.SetTrialData)),
            AccessTools.Method(typeof(MenuChainList), nameof(MenuChainList.ChangeOptionCard)),
            AccessTools.Method(typeof(MenuChainList), nameof(MenuChainList.SetCardSize)),
            AccessTools.Method(typeof(MenuChainList), nameof(MenuChainList.SetChangeConnectCardSize)),
            AccessTools.Method(typeof(MenuChainList), nameof(MenuChainList.SetConnectMember)),
            AccessTools.Method(typeof(MenuChainList), nameof(MenuChainList.PressedButton)),
        })
        {
            if (m != null) h.Patch(m, prefix: flush);
        }

        h.Patch(AccessTools.Method(typeof(MenuCardObject), nameof(MenuCardObject.Initialize), new[] { typeof(MusicSelectProcess.MenuType), typeof(int) }),
            prefix: new HarmonyMethod(typeof(ProgressiveDeploy), nameof(FastMenuCardInit)));
        h.Patch(AccessTools.Method(typeof(MenuCardObject), nameof(MenuCardObject.ChangeOptionCard)),
            prefix: new HarmonyMethod(typeof(ProgressiveDeploy), nameof(SkipHiddenOptionCard)));

        // Replace GameObject.SetActive on DaisyChainList transitions inside MusicSelectMonitor with zero-teardown localScale toggling.
        var trans = new HarmonyMethod(typeof(ProgressiveDeploy), nameof(RedirectChainSetActive));
        foreach (string name in new[] { "OnStartMusicSelect", "OnStartGenreSelect" })
        {
            var m = AccessTools.Method(typeof(MusicSelectMonitor), name);
            if (m != null) h.Patch(m, transpiler: trans);
        }
        foreach (string co in new[] { "PlayCoroutine", "OnStartMenuSelectCoroutine", "OnStartDifficultySelectCoroutine", "OnStartUtageDifficultySelectCoroutine" })
        {
            var m = AccessTools.Method(typeof(MusicSelectMonitor), co);
            var moveNext = m == null ? null : AccessTools.EnumeratorMoveNext(m);
            if (moveNext != null) h.Patch(moveNext, transpiler: trans);
        }
    }

    private static bool ShouldDefer() =>
        DualSide.Seeded && DualSide.Current is 0 or 1 && DualSide.InSong(1 - DualSide.Current);

    // Keeps already-warmed DaisyChainLists active at localScale=0 instead of triggering 11-card UGUI OnDisable/OnEnable spikes.
    public static void SetChainAwareActive(GameObject go, bool active)
    {
        if (DualSide.Seeded && go != null && go.GetComponent<DaisyChainList>() != null)
        {
            if (active)
            {
                go.transform.localScale = Vector3.one;
                if (!go.activeSelf) go.SetActive(true);
            }
            else
            {
                go.transform.localScale = Vector3.zero;
            }
            return;
        }
        go.SetActive(active);
    }

    private static IEnumerable<CodeInstruction> RedirectChainSetActive(IEnumerable<CodeInstruction> code)
    {
        var orig = AccessTools.Method(typeof(GameObject), nameof(GameObject.SetActive), new[] { typeof(bool) });
        var rep = AccessTools.Method(typeof(ProgressiveDeploy), nameof(SetChainAwareActive), new[] { typeof(GameObject), typeof(bool) });
        foreach (var op in code)
        {
            if ((op.opcode == OpCodes.Callvirt || op.opcode == OpCodes.Call) && Equals(op.operand, orig))
            {
                op.opcode = OpCodes.Call;
                op.operand = rep;
            }
            yield return op;
        }
    }

    private static void CancelPending(DaisyChainList __instance)
    {
        if (__instance != null) Active.Remove(__instance);
    }

    private static void FlushPending(DaisyChainList __instance)
    {
        if (__instance == null || !Active.TryGetValue(__instance, out var job)) return;
        Active.Remove(__instance);
        while (job.Steps.Count > 0) job.Steps.Dequeue()();
    }

    internal static void StepPending(DaisyChainList __instance)
    {
        if (__instance == null || !Active.TryGetValue(__instance, out var job)) return;
        if (Time.frameCount <= job.DeferredFromFrame + 1) return;

        // Fill strictly 1 card every 2nd frame so Unity Canvas/TMP rebuilds never stack back-to-back.
        if (job.Steps.Count > 0)
        {
            job.Steps.Dequeue()();
            job.DeferredFromFrame = Time.frameCount;
            LastWorkFrame = Time.frameCount;
        }

        if (job.Steps.Count == 0)
            Active.Remove(__instance);
    }

    // Places a newly filled outer spot relative to its inner neighbor without disturbing active center entrance animations.
    private static void PlaceEdgeSpot(DaisyChainList list, int spotIdx)
    {
        if (SpotArrayField?.GetValue(list) is not ChainObject[] spots) return;
        var card = spots[spotIdx];
        if (card == null) return;

        var center = spots[5];
        int centerSib = center != null ? center.transform.GetSiblingIndex() : -1;
        Vector3 scale = spotIdx == 5 ? card.ActiveScale : card.InactiveScale;
        float halfW = card.GetSize(spotIdx == 5).x * scale.x * 0.5f;

        Vector3 pos;
        if (spotIdx < 5)
        {
            int inner = spotIdx + 1;
            while (inner < 5 && spots[inner] == null) inner++;
            var neighbor = spots[inner];
            if (neighbor != null)
            {
                Vector3 nScale = inner == 5 ? neighbor.ActiveScale : neighbor.InactiveScale;
                float nHalfW = neighbor.GetSize(inner == 5).x * nScale.x * 0.5f;
                pos = new Vector3(neighbor.FromPosition.x - nHalfW - halfW, 0f, 0f);
            }
            else pos = Vector3.zero;
            card.IsAnimation = false;
            card.Immediate(pos, scale);
            if (centerSib >= 0) card.transform.SetSiblingIndex(Math.Max(0, centerSib - (5 - spotIdx) - 1));
        }
        else if (spotIdx > 5)
        {
            int inner = spotIdx - 1;
            while (inner > 5 && spots[inner] == null) inner--;
            var neighbor = spots[inner];
            if (neighbor != null)
            {
                Vector3 nScale = inner == 5 ? neighbor.ActiveScale : neighbor.InactiveScale;
                float nHalfW = neighbor.GetSize(inner == 5).x * nScale.x * 0.5f;
                pos = new Vector3(neighbor.FromPosition.x + nHalfW + halfW, 0f, 0f);
            }
            else pos = Vector3.zero;
            card.IsAnimation = false;
            card.Immediate(pos, scale);
            if (centerSib >= 0) card.transform.SetSiblingIndex(Math.Max(0, centerSib - (spotIdx - 5) - 1));
        }
    }

    private static bool BeforeDeployGenreList(GenreSelectChainList __instance, bool isAnimation)
    {
        if (!ShouldDefer() || __instance == null || GetGenreChainMethod == null || SetSpotMethod == null) return true;
        var selectProcess = SelectProcessField?.GetValue(__instance) as IMusicSelectProcess;
        if (selectProcess == null) return true;

        Active.Remove(__instance);
        __instance.RemoveAll();
        _genreDeploys++;

        void FillOne(int spotIdx, bool placeEdge)
        {
            int offset = -5 + spotIdx;
            selectProcess.IsGenreBoundary(offset, out _);
            var chain = (GenreChainCardObject)GetGenreChainMethod.Invoke(__instance, null);
            if (chain != null && __instance.SetObjectData(chain, offset))
            {
                chain.ChangeSize(spotIdx == 5);
                SetSpotMethod.Invoke(__instance, new object[] { spotIdx, chain });
                if (placeEdge) PlaceEdgeSpot(__instance, spotIdx);
            }
        }

        // Frame 0: fill center card (5) only; remaining 10 fill 1 per frame outward from center.
        FillOne(5, false);
        __instance.Positioning(true, isAnimation);
        __instance.IsListEnable = true;
        LastWorkFrame = Time.frameCount;

        var queue = new Queue<Action>(10);
        for (int k = 1; k < FillOrder.Length; k++)
        {
            int spot = FillOrder[k];
            queue.Enqueue(() => FillOne(spot, true));
        }
        Active[__instance] = new PendingFill { List = __instance, Steps = queue, DeferredFromFrame = Time.frameCount };
        return false;
    }

    private struct MusicSlotPlan
    {
        internal bool IsBoundary;
        internal int OverCount;
        internal int MusicOffset;
    }

    private static bool BeforeDeployMusicList(MusicSelectChainList __instance, bool isAnimation, bool isChangeAnimation)
    {
        if (!ShouldDefer() || __instance == null || GetMusicChainMethod == null || GetSeparateMethod == null || SetSpotMethod == null) return true;
        var selectProcess = SelectProcessField?.GetValue(__instance) as IMusicSelectProcess;
        if (selectProcess == null) return true;
        int monitorIndex = (int)MonitorIndexField.GetValue(__instance);

        Active.Remove(__instance);
        MusicIsDiffField?.SetValue(__instance, false);
        if (CurrentCoroutineField?.GetValue(__instance) is Coroutine cur)
        {
            __instance.StopCoroutine(cur);
            CurrentCoroutineField.SetValue(__instance, null);
        }
        if (MusicCorutineField?.GetValue(__instance) is Coroutine sub)
        {
            __instance.StopCoroutine(sub);
            MusicCorutineField.SetValue(__instance, null);
        }
        __instance.RemoveAll();
        _musicDeploys++;

        int boundaryBeforeCenter = 0;
        for (int i = 0; i < 5; i++)
        {
            if (selectProcess.IsMusicBoundary(-5 + i, out _)) boundaryBeforeCenter++;
        }
        int musicOffset = -5 + boundaryBeforeCenter;
        var plans = new MusicSlotPlan[11];
        for (int j = 0; j < 11; j++)
        {
            if (selectProcess.IsMusicBoundary(-5 + j, out int overCount))
            {
                if (overCount == -2) overCount++;
                plans[j] = new MusicSlotPlan { IsBoundary = true, OverCount = overCount };
            }
            else
            {
                plans[j] = new MusicSlotPlan { IsBoundary = false, MusicOffset = musicOffset++ };
            }
        }

        void FillOne(int spotIdx, bool placeEdge)
        {
            var plan = plans[spotIdx];
            if (plan.IsBoundary)
            {
                string catA = selectProcess.GetCategoryName(monitorIndex, plan.OverCount - 1);
                string catB = selectProcess.GetCategoryName(monitorIndex, plan.OverCount);
                var sep = (SeparateBaseChainObject)GetSeparateMethod.Invoke(__instance, new object[] { catB, catA });
                SetSpotMethod.Invoke(__instance, new object[] { spotIdx, sep });
            }
            else
            {
                var chain = (MusicChainCardObejct)GetMusicChainMethod.Invoke(__instance, null);
                if (chain != null)
                {
                    __instance.SetChainData(chain, plan.MusicOffset, true, -1, isChangeAnimation);
                    chain.ChangeSize(spotIdx == 5);
                    SetSpotMethod.Invoke(__instance, new object[] { spotIdx, chain });
                }
            }
            if (placeEdge) PlaceEdgeSpot(__instance, spotIdx);
        }

        // Frame 0: fill center card (5) only; remaining 10 fill 1 per frame outward from center.
        FillOne(5, false);
        __instance.Positioning(true, isAnimation);
        __instance.IsListEnable = true;
        LastWorkFrame = Time.frameCount;

        var queue = new Queue<Action>(10);
        for (int k = 1; k < FillOrder.Length; k++)
        {
            int spot = FillOrder[k];
            queue.Enqueue(() => FillOne(spot, true));
        }
        Active[__instance] = new PendingFill { List = __instance, Steps = queue, DeferredFromFrame = Time.frameCount };
        return false;
    }

    // Spreads MenuChainList.Deploy (6 MenuCards) across 6 frames starting from center spot 5.
    private static bool BeforeDeployMenuList(MenuChainList __instance)
    {
        if (!ShouldDefer() || __instance == null || GetMenuChainMethod == null || SetSpotMethod == null) return true;
        if (Singleton<SpecialRomManager>.Instance.IsSpecialStage()) return true;
        var party = Party.Get();
        if (party != null && (party.IsHost() || party.IsClient())) return true;

        var selectProcess = SelectProcessField?.GetValue(__instance) as IMusicSelectProcess;
        var assetManager = AssetManagerField?.GetValue(__instance) as AssetManager;
        var musicList = MenuMusicListField?.GetValue(__instance) as MusicSelectChainList;
        if (selectProcess == null || assetManager == null || musicList == null) return true;
        int monitorIndex = (int)MonitorIndexField.GetValue(__instance);

        Active.Remove(__instance);
        __instance.RemoveAll();
        _menuDeploys++;

        int currentMenu = selectProcess.GetCurrentMenu(monitorIndex);
        int startSpot = 5 - currentMenu;
        var userData = Singleton<UserDataManager>.Instance.GetUserData(monitorIndex);

        var spotToType = new Dictionary<int, MusicSelectProcess.MenuType>(6);
        int mt = 0;
        for (int i = 0; i < 11 && mt < (int)MusicSelectProcess.MenuType.Max; i++)
        {
            if (i < startSpot) continue;
            spotToType[i] = (MusicSelectProcess.MenuType)mt++;
        }

        void FillMenuCard(int spotIdx, bool placeEdge)
        {
            if (!spotToType.TryGetValue(spotIdx, out var menuType)) return;
            var chain = (MenuCardObject)GetMenuChainMethod.Invoke(__instance, null);
            if (chain == null) return;
            chain.ResetChain();
            chain.Initialize(menuType, selectProcess.TrialPlayIndex);
            chain.SetActiveSuggestOption(false);
            chain.ChangeOptionCard(userData.Option.OptionKind);

            switch (menuType)
            {
                case MusicSelectProcess.MenuType.GameStart:
                    PopulateGameStartMenuCard(chain, selectProcess, assetManager, musicList, userData, monitorIndex);
                    break;
                case MusicSelectProcess.MenuType.TrialPlay:
                {
                    int tp = selectProcess.TrialPlayIndex;
                    chain.SetTrialData(tp, tp > 0, tp < 2);
                    chain.SetTrialDisableReason(GetTrialNgMethod != null ? (string)GetTrialNgMethod.Invoke(__instance, null) : "");
                    chain.SetActiveSize(selectProcess.GetCurrentMenu(monitorIndex) == 1);
                    break;
                }
                case MusicSelectProcess.MenuType.Volume:
                    chain.SetVolume(userData.Option.HeadPhoneVolume, selectProcess.GetVolumeAmount(monitorIndex));
                    break;
                case MusicSelectProcess.MenuType.Matching:
                    PopulateMatchingMenuCard(chain, selectProcess);
                    break;
                case MusicSelectProcess.MenuType.Option:
                {
                    int playCnt = userData.Detail.PlayCount + 1;
                    OptionKindID optKind = userData.Option.OptionKind;
                    int diffIdx = selectProcess.DifficultySelectIndex[monitorIndex];
                    bool canSuggest = !GameManager.IsCourseMode && !selectProcess.IsGhostFolder(0)
                        && !selectProcess.IsChallengeFolder(0) && !selectProcess.IsUtageMusicFolder();
                    if (playCnt <= 20 && diffIdx < 3 && (int)optKind < diffIdx && canSuggest)
                        chain.SetActiveSuggestOption(true);
                    break;
                }
                case MusicSelectProcess.MenuType.Favorite:
                    chain.FavoriteCardObject.gameObject.SetActive(true);
                    chain.FavoriteCardObject.Initialize(monitorIndex, selectProcess.GetMusic(0).MusicData.GetID());
                    chain.SetActiveSize(selectProcess.GetCurrentMenu(monitorIndex) == 4);
                    break;
            }

            if (spotIdx == 5)
            {
                chain.OnCenterIn();
                chain.MatchingCardObject.SetRecruitBaseSize(true);
            }
            else
            {
                chain.OnCenterOut();
                chain.MatchingCardObject.SetRecruitBaseSize(false);
            }
            SetSpotMethod.Invoke(__instance, new object[] { spotIdx, chain });
            if (placeEdge) PlaceEdgeSpot(__instance, spotIdx);
        }

        // Frame 0: fill center card (spot 5); remaining cards fill 1 per frame outward from center.
        FillMenuCard(5, false);
        __instance.IsListEnable = true;
        LastWorkFrame = Time.frameCount;

        var queue = new Queue<Action>(6);
        for (int k = 1; k < FillOrder.Length; k++)
        {
            int spot = FillOrder[k];
            if (!spotToType.ContainsKey(spot)) continue;
            queue.Enqueue(() => FillMenuCard(spot, true));
        }
        if (queue.Count > 0)
            Active[__instance] = new PendingFill { List = __instance, Steps = queue, DeferredFromFrame = Time.frameCount };
        return false;
    }

    private static void PopulateMatchingMenuCard(MenuCardObject chain, IMusicSelectProcess selectProcess)
    {
        chain.MatchingCardObject.gameObject.SetActive(true);
        if (SingletonStateMachine<AmManager, AmManager.EState>.Instance.Backup.gameSetting.MachineGroupID == MachineGroupID.OFF)
        {
            chain.MatchingCardObject.SetMatchingInfo(MatchingChainCardObject.MatchingPattern.Disable);
            chain.MatchingCardObject.SetNgReason(CommonMessageID.MusicSelectConnectNG_Single.GetName());
            return;
        }
        if (GameManager.IsFreedomMode)
        {
            chain.MatchingCardObject.SetMatchingInfo(MatchingChainCardObject.MatchingPattern.Disable);
            chain.MatchingCardObject.SetNgReason(CommonMessageID.MusicSelectConnectNG_Freedom.GetName());
        }
        else if (GameManager.IsCourseMode)
        {
            chain.MatchingCardObject.SetMatchingInfo(MatchingChainCardObject.MatchingPattern.Disable);
            chain.MatchingCardObject.SetNgReason(CommonMessageID.MusicSelectConnectNG_Course.GetName());
        }
        else if (selectProcess.IsGhostFolder(0))
        {
            chain.MatchingCardObject.SetMatchingInfo(MatchingChainCardObject.MatchingPattern.Disable);
            chain.MatchingCardObject.SetNgReason(CommonMessageID.MusicSelectConnectNG_Ghost.GetName());
        }
        else if (selectProcess.IsChallengeFolder(0))
        {
            chain.MatchingCardObject.SetMatchingInfo(MatchingChainCardObject.MatchingPattern.Disable);
            chain.MatchingCardObject.SetNgReason(CommonMessageID.MusicSelectConnectNG_Challenge.GetName());
        }
        else if (selectProcess.IsUtageMusicFolder())
        {
            chain.MatchingCardObject.SetMatchingInfo(MatchingChainCardObject.MatchingPattern.Disable);
            chain.MatchingCardObject.SetNgReason(CommonMessageID.MusicSelectConnectNG_Utage.GetName());
        }
        else
        {
            chain.MatchingCardObject.SetMatchingInfo(MatchingChainCardObject.MatchingPattern.Enable);
        }
    }

    private static void PopulateGameStartMenuCard(
        MenuCardObject chain,
        IMusicSelectProcess selectProcess,
        AssetManager assetManager,
        MusicSelectChainList musicList,
        UserData userData,
        int monitorIndex)
    {
        var mc = chain.MusicCardObject;
        mc.gameObject.SetActive(true);
        mc.ChangeSize(true);

        var combine = selectProcess.GetCombineMusic(0);
        var musicSelectData = combine.musicSelectData[(int)selectProcess.ScoreType];
        var msDetail = combine.msDetailData;
        bool isGhost = selectProcess.IsGhostFolder(0);
        bool isRecRate = selectProcess.IsRecommendRateFolder(0);
        bool isRating = selectProcess.IsRatingFolder(0);
        bool isMapTask = selectProcess.IsMapTaskFolder(0);
        bool isChallenge = selectProcess.IsChallengeFolder(0);
        bool isTournament = selectProcess.IsTournamentFolder(0);
        bool isNewMusic = selectProcess.IsNewMusicFolder();

        bool isRanking = false;
        int rankScore = 0, rankPos = -1;
        if (isTournament)
        {
            int tid = selectProcess.GetTournamentRankingID(0);
            int total = Singleton<ScoreRankingManager>.Instance.getSrDataForMS(tid).MusicInfoList.Count;
            var gsd = selectProcess.GetGenreSelectDataForMusicIndex(monitorIndex, 0);
            if (gsd != null && total == gsd.totalMusicNum)
            {
                isRanking = true;
                var usr = userData.ScoreRankingList.Find(s => s.tournamentId == tid);
                if (usr != null) { rankScore = (int)usr.totalScore; rankPos = usr.ranking; }
            }
        }

        int diff = selectProcess.DifficultySelectIndex[monitorIndex];
        if (diff == -1) diff = 0;

        var userScore = selectProcess.GetUserScore(monitorIndex, diff, musicSelectData.MusicData.name.id);
        var notesWrapper = Singleton<NotesListManager>.Instance.GetNotesList()[combine.GetID(selectProcess.ScoreType)];
        int ach = -1;
        uint dxScore = 0, dxMax = 0;
        var clearRank = MusicClearrankID.Invalid;
        var combo = PlayComboflagID.None;
        var sync = PlaySyncflagID.None;
        if (userScore != null)
        {
            ach = (int)userScore.achivement;
            clearRank = GameManager.GetClearRank(ach, musicSelectData.MusicData.utagePlayStyle == UtagePlayStyle.DoublePlayerScore);
            combo = userScore.combo;
            sync = userScore.sync;
            dxScore = userScore.deluxscore;
            dxMax = (uint)(musicSelectData.ScoreData[diff].maxNotes * 3);
        }

        mc.SetMusicData(musicSelectData.MusicData.name.str, musicSelectData.MusicData.artistName.str,
            musicSelectData.ScoreData[diff].notesDesigner.str, musicSelectData.MusicData.bpm,
            assetManager.GetJacketThumbTexture2D(musicSelectData.MusicData.thumbnailName), diff);
        mc.SetScoreAchivement(clearRank, ach, dxScore, dxMax, combo, sync);
        mc.SetCopyright(string.Empty != musicSelectData.MusicData.rightFile ? assetManager.GetRightTexture2D(musicSelectData.MusicData.rightFile) : null);
        mc.SetScoreAttackRankingInfo(isTournament, isRanking, rankScore, rankPos);
        bool isUtage = musicSelectData.MusicData.GetID() >= 100000;
        bool isUtage2P = musicSelectData.MusicData.utagePlayStyle == UtagePlayStyle.DoublePlayerScore;
        mc.SetLevel(musicSelectData.ScoreData[diff].level, (MusicLevelID)musicSelectData.ScoreData[diff].musicLevelID, diff, isUtage);
        mc.SetLongIconVisable(Singleton<DataManager>.Instance.IsLong(musicSelectData.MusicData.longMusic));
        mc.SetCircleChallenageIconVisable(isNewMusic && combine.isCircleTaskScore);
        mc.SetDifficulty(musicList.GetDifficultyBackSprite(diff, isUtage), musicList.GetDifficultyTagDeluxeSprite(diff, isUtage),
            musicList.GetDifficultyTagStandardSprite(diff), musicList.GetDifficultyMiniBackSprite(diff, isUtage));
        mc.SetTagAddRank(musicList.GetRankTagAddDeluxeSprite((int)clearRank), musicList.GetRankTagAddStandardSprite((int)clearRank), isUtage);

        int id = musicSelectData.MusicData.name.id;
        bool isBonus = false;
        if (!GameManager.IsCourseMode && !GameManager.IsFreedomMode)
            for (int n = 0; n < notesWrapper.IsMapBonus.Count; n++) isBonus |= notesWrapper.IsMapBonus[n];
        bool isDx = id >= 10000 && id < 20000;
        bool dxExist = isDx && combine.existDeluxeScore;
        bool stdExist = !isDx && combine.existStandardScore;
        if (isUtage) { isDx = true; stdExist = false; dxExist = true; }
        mc.SetScoreKind(isDx, dxExist, stdExist, false);
        mc.SetScoreKindUtage(isUtage, isUtage2P, musicSelectData.MusicData.utageKanjiName);
        mc.SetRemasterExistIcon(diff == 3 && notesWrapper.IsEnable[4], diff == 3 && notesWrapper.IsUnlock[4]);

        int genreId = musicSelectData.MusicData.genreName.id;
        Color bgColor = Utility.ConvertColor(Singleton<DataManager>.Instance.GetMusicGenre(genreId).Color);
        bool isPopular = selectProcess.GetMusicCategoryNameFromMusicIndex(0).Contains(Singleton<DataManager>.Instance.GetMusicGenre(2).genreName);
        mc.SetRanking(isPopular ? musicList.GetRankingGenreSprite(genreId) : null, bgColor);
        mc.SetNewLable(notesWrapper.IsNewMusic);
        mc.SetBonus(isBonus);
        mc.SetLabel(notesWrapper.IsNeedUnlock[monitorIndex][diff], notesWrapper.IsRating[monitorIndex][diff]);
        mc.SetChallengeView(isChallenge);
        if (isChallenge) mc.SetChallengeLife(msDetail.startLife);

        bool lockChallenge = false;
        if (isGhost)
        {
            int ep = selectProcess.GetExtraPlayer(0);
            var gt = selectProcess.GetGhostType(0);
            bool ok = musicSelectData.Difficulty <= diff;
            mc.SetGhost(ok, (int)gt);
            mc.SetPlayerPlate(ok, ep);
            var ghost = Singleton<GhostManager>.Instance.GetGhostToEnum(musicSelectData.GhostTarget);
            if (ghost != null)
            {
                if (gt == GhostManager.GhostType.Map && ok)
                    mc.SetGhost(ResourceCache.Load<Sprite>("Process/MusicSelect/Sprites/MusicSelect/MusicPlate/NPC/UI_MSS_GhostB_Icon_" + ghost.IconId.ToString("000000")));
                var grank = selectProcess.IsReliefGhost(0) ? (MusicClearrankID)(ghost.Rank - 1) : GameManager.GetClearRank(ghost.Achievement, false);
                mc.SetGhostRank(ok, grank);
                mc.SetGhostClass(ghost.ClassRank);
            }
            else mc.SetGhostRank(false, MusicClearrankID.Invalid);
        }
        else if (isRecRate)
        {
            mc.SetGhost(false, 0);
            mc.SetGhostRank(false, MusicClearrankID.Invalid);
            bool[] has = new bool[2];
            for (int p = 0; p < 2; p++)
            {
                var arr = Singleton<NetDataManager>.Instance.GetUserRateMusic(p);
                for (int r = 0; r < arr.Length; r++) if (arr[r].musicId == musicSelectData.MusicData.GetID()) { has[p] = true; break; }
            }
            mc.SetPlayerPlate(true, has[0] ? 0 : 1, (has[0] && has[1]) ? 1 : -1);
        }
        else if (isRating)
        {
            mc.SetGhost(false, 0);
            mc.SetPlayerPlate(diff == musicSelectData.Difficulty, musicSelectData.RatingPlayer);
            mc.SetGhostRank(false, MusicClearrankID.Invalid);
        }
        else if (isMapTask || isChallenge)
        {
            mc.SetGhost(false, 0);
            mc.SetGhostRank(false, MusicClearrankID.Invalid);
            bool p0 = isMapTask ? notesWrapper.IsMapTaskMusic[0] : notesWrapper.ChallengeDetail[0].isEnable;
            bool p1 = isMapTask ? notesWrapper.IsMapTaskMusic[1] : notesWrapper.ChallengeDetail[1].isEnable;
            mc.SetPlayerPlate(true, p0 ? 0 : 1, (p0 && p1) ? 1 : -1);
            if (isChallenge && notesWrapper.ChallengeDetail[monitorIndex].isEnable) lockChallenge = true;
        }
        else
        {
            mc.SetGhost(false, 0);
            mc.SetPlayerPlate(false, 0);
            mc.SetGhostRank(false, MusicClearrankID.Invalid);
        }

        if (isChallenge && lockChallenge) mc.SetLockScore(5);
        if (selectProcess.GetCurrentMenu(monitorIndex) != 2) mc.ChangeSize(false);
    }

    // Replaces heavy Animator.Rebind() and skips unused TrialCardObject.Initialize on non-trial MenuCards while split.
    private static bool FastMenuCardInit(MenuCardObject __instance, MusicSelectProcess.MenuType menuType, int trialPlayIndex)
    {
        if (!ShouldDefer() || __instance == null) return true;
        if (MenuObjListField?.GetValue(__instance) is not List<GameObject> pages) return true;

        MenuRectField?.SetValue(__instance, new Rect(0f, 0f, 1f, 1f));
        for (int i = 0; i < pages.Count; i++)
        {
            if (i != (int)menuType && pages[i] != null && pages[i].activeSelf)
                pages[i].SetActive(false);
        }

        if (MenuRightAnimField?.GetValue(__instance) is Animator[] rightAnims
            && MenuLeftAnimField?.GetValue(__instance) is Animator[] leftAnims)
        {
            int len = Math.Min(rightAnims.Length, leftAnims.Length);
            for (int j = 0; j < len; j++)
            {
                var ra = rightAnims[j];
                if (ra != null && ra.gameObject.activeInHierarchy)
                {
                    ra.Play("Loop", 0, 0f);
                    MenuDurationField?.SetValue(__instance, ra.GetCurrentAnimatorStateInfo(0).length * 1000f);
                }
                var la = leftAnims[j];
                if (la != null && la.gameObject.activeInHierarchy)
                    la.Play("Loop", 0, 0f);
            }
        }

        if (menuType == MusicSelectProcess.MenuType.TrialPlay && __instance.TrialCardObject != null)
            __instance.TrialCardObject.Initialize(trialPlayIndex);

        MenuTypeField?.SetValue(__instance, menuType);
        _fastMenuInits++;
        return false;
    }

    private static bool SkipHiddenOptionCard(MenuCardObject __instance)
    {
        if (!ShouldDefer() || __instance == null) return true;
        if (MenuOptionCardField?.GetValue(__instance) is Component opt && !opt.gameObject.activeInHierarchy)
            return false;
        return true;
    }

    internal static void ReportStats()
    {
        if (_genreDeploys > 0 || _musicDeploys > 0 || _menuDeploys > 0 || _fastMenuInits > 0)
            MelonLogger.Msg($"[DualSide] ProgressiveDeploy stats: genre={_genreDeploys} music={_musicDeploys} menu={_menuDeploys} fastMenu={_fastMenuInits}");
    }
}