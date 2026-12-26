using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Manager;
using MelonLoader;
using Monitor.MusicSelect.ChainList;
using Process;
using UI.DaisyChainList;
using UnityEngine;

namespace SinmaiDualSide;

// Spreads Genre/Music chain list card filling across frames and skips redundant Animator.Rebind on MenuCardObject while the other side is playing.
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
    private static readonly FieldInfo MonitorIndexField = AccessTools.Field(typeof(MusicSelectDaisyChainList), "MonitorIndex");
    private static readonly MethodInfo GetChainGeneric = AccessTools.Method(typeof(DaisyChainList), "GetChain");
    private static readonly MethodInfo GetSeparateMethod = AccessTools.Method(typeof(DaisyChainList), "GetSeparate", new[] { typeof(string), typeof(string) });
    private static readonly MethodInfo SetSpotMethod = AccessTools.Method(typeof(DaisyChainList), "SetSpot", new[] { typeof(int), typeof(ChainObject) });

    private static readonly MethodInfo GetGenreChainMethod = GetChainGeneric?.MakeGenericMethod(typeof(GenreChainCardObject));
    private static readonly MethodInfo GetMusicChainMethod = GetChainGeneric?.MakeGenericMethod(typeof(MusicChainCardObejct));

    private static readonly FieldInfo MenuObjListField = AccessTools.Field(typeof(MenuCardObject), "_menuObjectList");
    private static readonly FieldInfo MenuRightAnimField = AccessTools.Field(typeof(MenuCardObject), "_rightButtonAnimators");
    private static readonly FieldInfo MenuLeftAnimField = AccessTools.Field(typeof(MenuCardObject), "_leftButtonAnimators");
    private static readonly FieldInfo MenuDurationField = AccessTools.Field(typeof(MenuCardObject), "_duration");
    private static readonly FieldInfo MenuTypeField = AccessTools.Field(typeof(MenuCardObject), "_type");
    private static readonly FieldInfo MenuRectField = AccessTools.Field(typeof(MenuCardObject), "_rect");
    private static readonly FieldInfo MenuOptionCardField = AccessTools.Field(typeof(MenuCardObject), "_optionCard");

    private static readonly Dictionary<DaisyChainList, PendingFill> Active = new();
    private static readonly int[] FillOrder = { 5, 4, 6, 3, 7, 2, 8, 1, 9, 0, 10 };
    private static int _genreDeploys, _musicDeploys, _fastMenuInits;

    internal static void Install(HarmonyLib.Harmony h)
    {
        h.Patch(AccessTools.Method(typeof(GenreSelectChainList), nameof(GenreSelectChainList.DeployGenreList)),
            prefix: new HarmonyMethod(typeof(ProgressiveDeploy), nameof(BeforeDeployGenreList)));
        h.Patch(AccessTools.Method(typeof(MusicSelectChainList), nameof(MusicSelectChainList.DeployMusicList)),
            prefix: new HarmonyMethod(typeof(ProgressiveDeploy), nameof(BeforeDeployMusicList)));

        h.Patch(AccessTools.Method(typeof(DaisyChainList), nameof(DaisyChainList.ViewUpdate)),
            prefix: new HarmonyMethod(typeof(ProgressiveDeploy), nameof(StepPending)));
        h.Patch(AccessTools.Method(typeof(DaisyChainList), nameof(DaisyChainList.RemoveAll)),
            prefix: new HarmonyMethod(typeof(ProgressiveDeploy), nameof(CancelPending)));
        h.Patch(AccessTools.Method(typeof(DaisyChainList), nameof(DaisyChainList.Scroll)),
            prefix: new HarmonyMethod(typeof(ProgressiveDeploy), nameof(FlushPending)));
        h.Patch(AccessTools.Method(typeof(DaisyChainList), nameof(DaisyChainList.SetScrollCard)),
            prefix: new HarmonyMethod(typeof(ProgressiveDeploy), nameof(FlushPending)));
        h.Patch(AccessTools.Method(typeof(DaisyChainList), nameof(DaisyChainList.PlayOut)),
            prefix: new HarmonyMethod(typeof(ProgressiveDeploy), nameof(FlushPending)));

        h.Patch(AccessTools.Method(typeof(MenuCardObject), nameof(MenuCardObject.Initialize), new[] { typeof(MusicSelectProcess.MenuType), typeof(int) }),
            prefix: new HarmonyMethod(typeof(ProgressiveDeploy), nameof(FastMenuCardInit)));
        h.Patch(AccessTools.Method(typeof(MenuCardObject), nameof(MenuCardObject.ChangeOptionCard)),
            prefix: new HarmonyMethod(typeof(ProgressiveDeploy), nameof(SkipHiddenOptionCard)));
    }

    private static bool ShouldDefer() =>
        DualSide.Seeded && DualSide.Current is 0 or 1 && DualSide.InSong(1 - DualSide.Current);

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

    private static void StepPending(DaisyChainList __instance)
    {
        if (__instance == null || !Active.TryGetValue(__instance, out var job)) return;
        if (Time.frameCount <= job.DeferredFromFrame) return;

        // Fill 2 edge spots per frame so Canvas/TMP rebuilds stay well under 16ms.
        for (int n = 0; n < 2 && job.Steps.Count > 0; n++)
            job.Steps.Dequeue()();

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

        // Frame 0: fill the 3 visible center cards (5, 4, 6) and position them immediately.
        FillOne(5, false);
        FillOne(4, false);
        FillOne(6, false);
        __instance.Positioning(true, isAnimation);
        __instance.IsListEnable = true;

        // Remaining 8 off-screen cards fill 2 per frame on subsequent ViewUpdate frames.
        var queue = new Queue<Action>(8);
        for (int k = 3; k < FillOrder.Length; k++)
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

        // Frame 0: fill the 3 visible center cards (5, 4, 6) and position them immediately.
        FillOne(5, false);
        FillOne(4, false);
        FillOne(6, false);
        __instance.Positioning(true, isAnimation);
        __instance.IsListEnable = true;

        var queue = new Queue<Action>(8);
        for (int k = 3; k < FillOrder.Length; k++)
        {
            int spot = FillOrder[k];
            queue.Enqueue(() => FillOne(spot, true));
        }
        Active[__instance] = new PendingFill { List = __instance, Steps = queue, DeferredFromFrame = Time.frameCount };
        return false;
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
        if (_genreDeploys > 0 || _musicDeploys > 0 || _fastMenuInits > 0)
            MelonLogger.Msg($"[DualSide] ProgressiveDeploy stats: genre={_genreDeploys} music={_musicDeploys} fastMenu={_fastMenuInits}");
    }
}