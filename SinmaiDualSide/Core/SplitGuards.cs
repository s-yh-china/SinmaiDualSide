using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using HarmonyLib;
using Manager;
using Monitor;
using Monitor.Common;
using UnityEngine;
using Type = System.Type;

namespace SinmaiDualSide.Core;

// Isolates shared global resources while split: CustomMaterial, submonitor appeal banners, photo webcam, and split curtain timing.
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
            prefix: Hook(nameof(HoldPartFadeUntilBReady)));
        h.Patch(AccessTools.Method(typeof(FadeProcess), "OnRelease", Type.EmptyTypes),
            postfix: Hook(nameof(OnFadeRelease)));

        var customMatRemoveAll = AccessTools.Method(AccessTools.TypeByName("CustomMaterial"), "RemoveAll", Type.EmptyTypes);
        if (customMatRemoveAll != null)
            h.Patch(customMatRemoveAll, prefix: Hook(nameof(SkipWhileSplit)));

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

    // Begin(true) runs inside FadeProcess.OnLateUpdate after Unity's Animator pass, so snap Out-state notices before render.
    internal static void HideBootOverlays(Transform rightMonitor, Transform cover)
    {
        if (rightMonitor == null) return;
        foreach (var ctrl in rightMonitor.GetComponentsInChildren<OperationInformationController>(true))
            SnapAnimators(ctrl.transform);
        foreach (var ctrl in rightMonitor.GetComponentsInChildren<MaintenanceInformationController>(true))
            SnapAnimators(ctrl.transform);
        if (cover != null) cover.SetAsLastSibling();
    }

    private static void SnapAnimators(Transform root)
    {
        foreach (var anim in root.GetComponentsInChildren<Animator>(true))
            if (anim != null && anim.isActiveAndEnabled) anim.Update(0f);
    }

    private static bool SkipWhileSplit() => !DualSideRuntime.Seeded;
    private static void BeginCameraErrorCheck() => _checkingCameraError = true;
    private static void EndCameraErrorCheck() => _checkingCameraError = false;

    private static bool DisablePhotoCameraWhileSplit(ref bool __result)
    {
        if (!DualSideRuntime.Seeded || _checkingCameraError) return true;
        __result = false;
        return false;
    }

    private static void SuppressAppealWhileBothActive(ref DB.OptionAppealID appealId)
    {
        if (!DualSideRuntime.Seeded || DualSideRuntime.Current is not (0 or 1)) return;
        var other = SidePhaseTracker.PhaseOf(1 - DualSideRuntime.Current);
        if (other != SidePhase.Attract && other != SidePhase.Boot)
            appealId = DB.OptionAppealID.OFF;
    }

    private static void HoldPartFadeUntilBReady(FadeProcess __instance)
    {
        if (_partFade == null || !ReferenceEquals(__instance, _partFade)) return;
        if (!DualSideRuntime.Seeded || !DualSideRuntime.HasActiveStagedJobB)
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