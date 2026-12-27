using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using HarmonyLib;
using Manager;
using Monitor;
using Monitor.Common;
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
    private static FadeProcess _partFade;
    private static bool _checkingCameraError;

    internal static bool IsPartFading => _partFade != null;

    internal static void Install(HarmonyLib.Harmony h)
    {
        _fadeCounterField = AccessTools.Field(typeof(FadeProcess), "_counter");
        _fadeStateField = AccessTools.Field(typeof(FadeProcess), "state");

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
        if (peer != null && !peer.AtTitle)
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
}