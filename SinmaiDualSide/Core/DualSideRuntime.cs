using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Main;
using Manager;
using MelonLoader;
using Process;
using SinmaiDualSide.Audio;
using SinmaiDualSide.Diagnostics;
using SinmaiDualSide.Sidecar;
using UnityEngine;
using UnityEngine.Scripting;
using Type = System.Type;

namespace SinmaiDualSide.Core;

// Host-side runtime coordinator for dual-process split/rejoin.
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class DualSideRuntime
{
    internal static bool Enabled { get; private set; }
    internal static bool IsSplit => DualProcessHost.IsSplit;

    private static ProcessDataContainer _boxA;

    internal static void Install(HarmonyLib.Harmony h)
    {
        SidePhaseTracker.Install(h);
        StallProbe.Install(h);
        GameDiagnostics.Install(h);
        SplitGuards.Install(h);
        SideInput.Install(h);
        SideSound.Install(h);
        SideChoice.Install(h);
        FreedomForTwo.Install(h);

        h.Patch(Of(typeof(GameMainObject), "Start"), postfix: Hook(nameof(ShowBoth)));
        h.Patch(Of(typeof(WarningProcess), "EndWarning"), prefix: Hook(nameof(Seed)));
        h.Patch(Of(typeof(ProcessManager), nameof(ProcessManager.Update)),
            prefix: Hook(nameof(UpdateBegins)),
            finalizer: Hook(nameof(UpdateEnds)));
        h.Patch(Of(typeof(ProcessManager), nameof(ProcessManager.OnGotoTestMode)), prefix: Hook(nameof(AbortSplit)));
        h.Patch(Of(typeof(ProcessManager), nameof(ProcessManager.OnGotoErrorMode)), prefix: Hook(nameof(AbortSplit)));
        h.Patch(Of(typeof(GameMain), nameof(GameMain.OnApplicationQuit)), prefix: Hook(nameof(OnQuit)));
        h.Patch(Of(typeof(AmManager), "Execute_Run"), transpiler: Hook(nameof(AnyWidth)));

        Enabled = true;
        MelonLogger.Msg("[DualSide] Ready (Host + Sidecar mode)");
        return;

        HarmonyMethod Hook(string name) => new(typeof(DualSideRuntime), name);
        MethodInfo Of(Type type, string name, Type[] args = null) =>
            AccessTools.Method(type, name, args) ?? throw new MissingMethodException(type.Name, name);
    }

    internal static bool InSong(int side)
    {
        if (SidecarRole.IsSidecar)
            return side == 1 && SidePhaseTracker.PhaseOf(1) == DualSidePhase.Game && GarbageCollector.GCMode == GarbageCollector.Mode.Disabled;
        return side == 0 && DualProcessHost.IsSplit && SidePhaseTracker.PhaseOf(0) == DualSidePhase.Game && GarbageCollector.GCMode == GarbageCollector.Mode.Disabled;
    }

    private static void ShowBoth()
    {
        if (Camera.main == null) return;
        int w = Screen.width, h = Screen.height;
        if (w <= 0 || h <= 0) return;
        Camera.main.orthographicSize = Mathf.Max(Camera.main.orthographicSize, 1080f * h / w);
    }

    private static IEnumerable<CodeInstruction> AnyWidth(IEnumerable<CodeInstruction> code)
    {
        foreach (var op in code)
        {
            if (op.opcode == OpCodes.Ldc_R4 && op.operand is 2160f) op.operand = 0f;
            yield return op;
        }
    }

    private static void Seed(ProcessDataContainer ___container)
    {
        if (_boxA != null) return;
        _boxA = ___container;
        SideChoice.Forget();
        SideSound.Split(false);
        DualProcessHost.StartSidecar(_boxA);
    }

    private static void UpdateBegins()
    {
        StallProbe.OnFrameBoundary();
    }

    private static void UpdateEnds()
    {
        if (_boxA == null) return;
        DualProcessHost.Tick();
        if (DualProcessHost.IsSplit) GameDiagnostics.RecordFrame(Time.unscaledDeltaTime * 1000f);
        try { SideChoice.FrameHost(_boxA); }
        catch (Exception ex) { MelonLogger.Error($"[DualSide] SideChoice error: {ex}"); }
    }

    internal static void Part(FadeProcess fade, Transform curtain) => DualProcessHost.Part(fade, curtain);

    private static void AbortSplit()
    {
        SideChoice.Forget();
        DualProcessHost.AbortToSingle();
    }

    private static void OnQuit()
    {
        DualProcessHost.Shutdown();
    }
}