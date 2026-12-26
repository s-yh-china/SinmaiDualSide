using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Manager;
using MelonLoader;
using Process;
using UnityEngine;
using Object = UnityEngine.Object;
using Type = System.Type;

namespace SinmaiDualSide;

// Parks released monitor hierarchies off-screen while the other side is playing, destroying them on calm frames.
internal static class DeferredDestroy
{
    private static readonly Queue<GameObject> Grave = new();
    private static GameObject _graveyard;
    private static int _deferredCount;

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
        })
        {
            var m = AccessTools.Method(type, "OnRelease", Type.EmptyTypes);
            if (m != null) h.Patch(m, transpiler: transpiler);
        }
    }

    private static IEnumerable<CodeInstruction> ReplaceDestroy(IEnumerable<CodeInstruction> code)
    {
        var destroyObj = AccessTools.Method(typeof(Object), nameof(Object.Destroy), new[] { typeof(Object) });
        var retire = AccessTools.Method(typeof(DeferredDestroy), nameof(Retire));
        foreach (var op in code)
        {
            if (op.Calls(destroyObj)) op.operand = retire;
            yield return op;
        }
    }

    private static void EnsureGraveyard()
    {
        if (_graveyard != null) return;
        _graveyard = new GameObject("SinmaiDualSide.Graveyard");
        _graveyard.SetActive(false);
        Object.DontDestroyOnLoad(_graveyard);
    }

    private static void Retire(Object target)
    {
        if (target == null) return;
        int other = DualSide.Current >= 0 ? 1 - DualSide.Current : -1;
        if (!DualSide.Seeded || other < 0 || !DualSide.InSong(other) || target is not GameObject go)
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

        EnsureGraveyard();
        go.transform.SetParent(_graveyard.transform, false);
        go.SetActive(false);
        Grave.Enqueue(go);
        _deferredCount++;
    }

    internal static void StepCleanup()
    {
        if (Grave.Count == 0) return;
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