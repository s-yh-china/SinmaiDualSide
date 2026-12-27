using HarmonyLib;
using Manager;
using MelonLoader;
using Process;
using SinmaiDualSide.Core;
using UnityEngine;
using Object = UnityEngine.Object;
using Type = System.Type;

namespace SinmaiDualSide.Perf;

// Retires released monitor hierarchies off-screen while split and destroys them within FrameBudget limits.
internal static class DeferredDestroy
{
    private const int InSongDrainThreshold = 24;
    private static readonly Queue<GameObject> Grave = new();
    private static int _deferredCount;

    internal static bool ShouldDrainDuringSong => Grave.Count >= InSongDrainThreshold;

    internal static void Install(HarmonyLib.Harmony h)
    {
        var transpiler = new HarmonyMethod(typeof(DeferredDestroy), nameof(ReplaceDestroy));
        foreach (var type in new[]
        {
            typeof(MusicSelectProcess),
            typeof(TrackStartProcess),
            typeof(GameProcess),
            typeof(ResultProcess),
            typeof(NextTrackProcess),
            typeof(MapResultProcess),
            typeof(PhotoEditProcess),
            typeof(CollectionProcess),
            typeof(GameOverProcess),
            typeof(DataSaveProcess),
            typeof(ContinueProcess),
            typeof(UnlockProcess),
            typeof(RegionalSelectProcess)
        })
        {
            var m = AccessTools.Method(type, "OnRelease", Type.EmptyTypes);
            if (m != null) h.Patch(m, transpiler: transpiler);
        }
    }

    private static IEnumerable<CodeInstruction> ReplaceDestroy(IEnumerable<CodeInstruction> code)
    {
        var destroyObj = AccessTools.Method(typeof(Object), nameof(Object.Destroy), [typeof(Object)]);
        var retire = AccessTools.Method(typeof(DeferredDestroy), nameof(Retire));
        foreach (var op in code)
        {
            if (op.Calls(destroyObj)) op.operand = retire;
            yield return op;
        }
    }

    private static void Retire(Object target)
    {
        if (target == null) return;
        if (!DualSideRuntime.Seeded || target is not GameObject go)
        {
            Object.Destroy(target);
            return;
        }

        // Movie players hold native CRI Mana decoders and must be destroyed immediately.
        if (go.GetComponent<MovieController>() != null)
        {
            Object.Destroy(target);
            return;
        }

        go.transform.localScale = Vector3.zero;
        go.transform.localPosition = new Vector3(100000f, 0f, 0f);
        foreach (var canvas in go.GetComponentsInChildren<Canvas>(false))
            canvas.enabled = false;
        Grave.Enqueue(go);
        _deferredCount++;
    }

    internal static void StepCleanup()
    {
        if (Grave.Count == 0 || !FrameBudget.TryConsumeHeavyOp()) return;
        var go = Grave.Dequeue();
        if (go != null) Object.Destroy(go);
    }

    internal static void Shutdown()
    {
        if (_deferredCount > 0)
            MelonLogger.Msg($"[DualSide] DeferredDestroy stats: deferred={_deferredCount} remaining={Grave.Count}");
        while (Grave.Count > 0)
        {
            var go = Grave.Dequeue();
            if (go != null) Object.Destroy(go);
        }
    }
}