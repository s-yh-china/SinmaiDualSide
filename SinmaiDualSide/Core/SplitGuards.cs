using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using AMDaemon.Allnet;
using HarmonyLib;
using MAI2.Util;
using Manager;
using Manager.MaiStudio;
using Monitor;
using Monitor.Common;
using Net.VO.Mai2;
using Process;
using SinmaiDualSide.Sidecar;
using UnityEngine;
using Type = System.Type;

namespace SinmaiDualSide.Core;

// Isolates shared resources while split: disables photo webcam (avoid 3102/stalls), suppresses cross-side appeals,
// snaps boot notice overlays, and holds Host's Part curtain until Sidecar confirms its right-half overlay is visible.
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class SplitGuards
{
    private static FieldInfo _fadeCounterField, _fadeStateField;
    private static FieldInfo _photoMusicDatasField, _photoScoresField, _photoMonitorsField;
    private static FadeProcess _partFade;
    private static bool _checkingCameraError;

    internal static bool IsPartFading => _partFade != null;

    internal static void Install(HarmonyLib.Harmony h)
    {
        _fadeCounterField = AccessTools.Field(typeof(FadeProcess), "_counter");
        _fadeStateField = AccessTools.Field(typeof(FadeProcess), "state");
        _photoMusicDatasField = AccessTools.Field(typeof(PhotoEditProcess), "_musicDatas");
        _photoScoresField = AccessTools.Field(typeof(PhotoEditProcess), "_gameScoreLists");
        _photoMonitorsField = AccessTools.Field(typeof(PhotoEditProcess), "_monitors");

        h.Patch(AccessTools.Method(typeof(CommonMonitor), nameof(CommonMonitor.RequestAppealFrame)),
            prefix: Hook(nameof(SuppressAppealWhileBothActive)));
        h.Patch(AccessTools.Method(typeof(FadeProcess), "OnLateUpdate", Type.EmptyTypes),
            prefix: Hook(nameof(HoldPartFadeUntilSidecarReady)));
        h.Patch(AccessTools.Method(typeof(FadeProcess), "OnRelease", Type.EmptyTypes),
            postfix: Hook(nameof(OnFadeRelease)));

        var camAvail = AccessTools.PropertyGetter(typeof(CameraManager), nameof(CameraManager.IsAvailableCamera));
        if (camAvail != null)
            h.Patch(camAvail, prefix: Hook(nameof(DisablePhotoCameraWhileSplit)));
        var camErr = AccessTools.PropertyGetter(typeof(CameraManager), nameof(CameraManager.ErrorNo));
        if (camErr != null)
            h.Patch(camErr, prefix: Hook(nameof(BeginCameraErrorCheck)), finalizer: Hook(nameof(EndCameraErrorCheck)));
        var playPhoto = AccessTools.Method(typeof(GameMonitor), nameof(GameMonitor.PlayPhoto), Type.EmptyTypes);
        if (playPhoto != null)
            h.Patch(playPhoto, prefix: Hook(nameof(SkipWhileSplit)));

        var setViewData = AccessTools.Method(typeof(PhotoEditProcess), "SetViewData", [typeof(int), typeof(int), typeof(bool)]);
        if (setViewData != null)
            h.Patch(setViewData, prefix: Hook(nameof(BeforePhotoEditSetViewData)), postfix: Hook(nameof(AfterPhotoEditSetViewData)));
        var setData = AccessTools.Method(typeof(PhotoEditProcess), "SetData", [typeof(int), typeof(int), typeof(int), typeof(GameManager.TargetID), typeof(bool)]);
        if (setData != null)
            h.Patch(setData, prefix: Hook(nameof(FilterPhotoEditCrossSongData)));
        var create2pPlaylog = AccessTools.Method(typeof(VOExtensions), nameof(VOExtensions.Create), [typeof(User2pPlaylog)]);
        if (create2pPlaylog != null)
            h.Patch(create2pPlaylog, prefix: Hook(nameof(CreateMatched2pPlaylog)));
        return;

        HarmonyMethod Hook(string name) => new(typeof(SplitGuards), name);
    }

    internal static void BeginPartFade(FadeProcess fade) => _partFade = fade;
    internal static void ClearPartFade() => _partFade = null;

    internal static void HideBootOverlays(Transform monitorRoot, Transform cover = null)
    {
        if (monitorRoot == null) return;
        foreach (var ctrl in monitorRoot.GetComponentsInChildren<OperationInformationController>(true))
            SnapAnimators(ctrl.transform);
        foreach (var ctrl in monitorRoot.GetComponentsInChildren<MaintenanceInformationController>(true))
            SnapAnimators(ctrl.transform);
        if (cover != null) cover.SetAsLastSibling();
    }

    private static void SnapAnimators(Transform root)
    {
        foreach (var anim in root.GetComponentsInChildren<Animator>(true))
            if (anim != null && anim.isActiveAndEnabled) anim.Update(0f);
    }

    private static bool SkipWhileSplit() => !DualProcessHost.IsSplit;
    private static void BeginCameraErrorCheck() => _checkingCameraError = true;
    private static void EndCameraErrorCheck() => _checkingCameraError = false;

    private static bool DisablePhotoCameraWhileSplit(ref bool __result)
    {
        if (!DualProcessHost.IsSplit || _checkingCameraError) return true;
        __result = false;
        return false;
    }

    private static void SuppressAppealWhileBothActive(ref DB.OptionAppealID appealId)
    {
        if (!DualProcessHost.IsSplit) return;
        var peer = DualProcessHost.PeerState;
        if (peer is { AtTitle: false })
            appealId = DB.OptionAppealID.OFF;
    }

    private static void HoldPartFadeUntilSidecarReady(FadeProcess __instance)
    {
        if (_partFade == null || !ReferenceEquals(__instance, _partFade)) return;
        if (!DualProcessHost.IsPartPending)
        {
            if (_fadeStateField != null && Convert.ToInt32(_fadeStateField.GetValue(__instance)) == 3)
                _partFade = null;
            return;
        }
        if (_fadeStateField != null && Convert.ToInt32(_fadeStateField.GetValue(__instance)) == 2)
            _fadeCounterField?.SetValue(__instance, 0);
    }

    private static void OnFadeRelease(FadeProcess __instance)
    {
        if (ReferenceEquals(__instance, _partFade)) _partFade = null;
    }

    // PhotoEditProcess stores _musicDatas as a 1D per-track array (assuming 1P & 2P played the same song).
    // After split-and-rejoin where tracks differ, refresh _musicDatas[track] for the rendering player before SetViewData.
    private static void BeforePhotoEditSetViewData(PhotoEditProcess __instance, int playerIndex, int trackNumber)
    {
        if (__instance == null || _photoMusicDatasField == null || _photoScoresField == null) return;
        if (_photoMusicDatasField.GetValue(__instance) is not MusicData[] musics || trackNumber < 0 || trackNumber >= musics.Length) return;
        if (_photoScoresField.GetValue(__instance) is not GameScoreList[,] scores
            || playerIndex < 0 || playerIndex >= scores.GetLength(0) || trackNumber >= scores.GetLength(1)) return;
        var score = scores[playerIndex, trackNumber];
        if (score == null) return;
        var music = Singleton<DataManager>.Instance?.GetMusic(score.SessionInfo.musicId);
        if (music != null) musics[trackNumber] = music;
    }

    private static bool FilterPhotoEditCrossSongData(PhotoEditProcess __instance, int playerIndex, int targetIndex, int trackNumber)
    {
        if (playerIndex == targetIndex || __instance == null || _photoScoresField == null) return true;
        if (_photoScoresField.GetValue(__instance) is not GameScoreList[,] scores
            || playerIndex < 0 || targetIndex < 0 || trackNumber < 0
            || playerIndex >= scores.GetLength(0) || targetIndex >= scores.GetLength(0) || trackNumber >= scores.GetLength(1))
            return true;
        var selfScore = scores[playerIndex, trackNumber];
        var peerScore = scores[targetIndex, trackNumber];
        return selfScore == null || peerScore == null || selfScore.SessionInfo.musicId == peerScore.SessionInfo.musicId;
    }

    private static void AfterPhotoEditSetViewData(PhotoEditProcess __instance, int playerIndex, int trackNumber)
    {
        if (__instance == null || _photoScoresField == null || _photoMonitorsField == null) return;
        if (_photoScoresField.GetValue(__instance) is not GameScoreList[,] scores
            || scores.GetLength(0) < 2 || trackNumber < 0 || trackNumber >= scores.GetLength(1)) return;
        var s0 = scores[0, trackNumber];
        var s1 = scores[1, trackNumber];
        if (s0 == null || s1 == null || s0.SessionInfo.musicId == s1.SessionInfo.musicId) return;
        if (_photoMonitorsField.GetValue(__instance) is PhotoEditMonitor[] mons
            && playerIndex >= 0 && playerIndex < mons.Length && mons[playerIndex] != null)
            mons[playerIndex].SetVisibleSync(false);
    }

    // Only emit User2pPlaylogDetail entries for tracks where both players actually played the same song and difficulty.
    private static bool CreateMatched2pPlaylog(User2pPlaylog requestVO)
    {
        if (requestVO == null) return true;
        var udm = Singleton<UserDataManager>.Instance;
        var gpm = Singleton<GamePlayManager>.Instance;
        var u0 = udm.GetUserData(0L);
        var u1 = udm.GetUserData(1L);
        var count = gpm.GetScoreListCount();
        var list = new List<User2pPlaylogDetail>();
        if (u0.IsEntry && !u0.IsGuest() && u1.IsEntry && !u1.IsGuest())
        {
            requestVO.userId1 = u0.Detail.UserID;
            requestVO.userName1 = u0.Detail.UserName;
            requestVO.userId2 = u1.Detail.UserID;
            requestVO.userName2 = u1.Detail.UserName;
            requestVO.regionId = Auth.RegionCode;
            requestVO.placeId = (int)Auth.LocationId;
            for (var i = 0; i < count; i++)
            {
                var s0 = gpm.GetGameScore(0, i);
                var s1 = gpm.GetGameScore(1, i);
                if (s0 == null || s1 == null || !s0.IsEnable || !s1.IsEnable) continue;
                if (s0.SessionInfo.musicId != s1.SessionInfo.musicId || s0.SessionInfo.difficulty != s1.SessionInfo.difficulty) continue;
                var item = new User2pPlaylogDetail
                {
                    userPlayDate = TimeManager.GetDateString(s0.UnixTime),
                    musicId = s0.SessionInfo.musicId
                };
                if (item.musicId >= 100000)
                {
                    item.level = 10;
                    if (s0.SessionInfo.isUtageCoop)
                    {
                        item.achievement = (int)gpm.GetAchivement(0, i);
                        item.deluxscore = (int)gpm.GetDeluxeScore(0, i);
                    }
                    else
                    {
                        item.achievement = (int)gpm.GetAchivement(0, i) + (int)gpm.GetAchivement(1, i);
                        item.deluxscore = (int)gpm.GetDeluxeScore(0, i) + (int)gpm.GetDeluxeScore(1, i);
                    }
                }
                else
                {
                    item.level = s0.SessionInfo.difficulty;
                    item.achievement = (int)gpm.GetAchivement(0, i) + (int)gpm.GetAchivement(1, i);
                    item.deluxscore = (int)gpm.GetDeluxeScore(0, i) + (int)gpm.GetDeluxeScore(1, i);
                }
                list.Add(item);
            }
        }
        requestVO.user2pPlaylogDetailList = list;
        return false;
    }
}