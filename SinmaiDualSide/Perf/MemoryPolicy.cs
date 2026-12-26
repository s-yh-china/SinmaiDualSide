using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Manager;
using MelonLoader;
using Process;
using SinmaiDualSide.Core;
using UnityEngine;
using UnityEngine.Scripting;
using Type = System.Type;

namespace SinmaiDualSide.Perf;

// Keeps GC disabled whenever either side is in a song, defers split-session collections to idle frames, and preserves textures.
internal static class MemoryPolicy
{
    private const long HeldGarbageLimit = 1500L << 20;
    private const long IdleGcThreshold = 400L << 20;

    private static readonly bool[] NoGc = new bool[2];
    private static long _heapAfter;
    private static bool _pendingCleanup;
    private static float _lastCleanupAt = -10f;

    internal static bool IsGcDisabled(int side) => side is 0 or 1 && NoGc[side];
    internal static void ResetSide(int side) { if (side is 0 or 1) NoGc[side] = false; }

    internal static void Install(HarmonyLib.Harmony h)
    {
        var polite = new HarmonyMethod(typeof(MemoryPolicy), nameof(PoliteCollection));
        foreach (string name in new[] { "OnStart", "OnRelease", "ForceGC" })
            h.Patch(AccessTools.Method(typeof(GameProcess), name), transpiler: polite);
        foreach (var type in new[] { typeof(AdvertiseProcess), typeof(EntryProcess), typeof(CollectionProcess), typeof(PlInformationProcess), typeof(TutorialProcess) })
            h.Patch(AccessTools.Method(type, "OnStart", Type.EmptyTypes), transpiler: polite);
        h.Patch(AccessTools.Method(typeof(MAI2System.SystemConfig), "unloadUnusedAndGC", Type.EmptyTypes),
            prefix: new HarmonyMethod(typeof(MemoryPolicy), nameof(BeforeUnloadUnusedAndGC)),
            postfix: new HarmonyMethod(typeof(MemoryPolicy), nameof(AfterUnloadUnusedAndGC)));
    }

    internal static void FlushPendingCleanup()
    {
        if (!_pendingCleanup || GarbageCollector.GCMode == GarbageCollector.Mode.Disabled) return;
        if (DualSideRuntime.Seeded)
        {
            if (DualSideRuntime.InSong(0) || DualSideRuntime.InSong(1)) return;
            if (Time.unscaledTime - _lastCleanupAt < 15f) return;
            if (GC.GetTotalMemory(false) - _heapAfter < IdleGcThreshold) return;
            // While split, only collect managed garbage; skip UnloadUnusedAssets so decoded AssetBundle textures stay resident.
            _pendingCleanup = false;
            _lastCleanupAt = Time.unscaledTime;
            GC.Collect();
            _heapAfter = GC.GetTotalMemory(false);
            MelonLogger.Msg($"[DualSide] Idle split GC ({_heapAfter >> 20} MB)");
            return;
        }
        if (Time.unscaledTime - _lastCleanupAt < 2f) return;
        _pendingCleanup = false;
        _lastCleanupAt = Time.unscaledTime;
        Resources.UnloadUnusedAssets();
        GC.Collect();
        _heapAfter = GC.GetTotalMemory(false);
        MelonLogger.Msg($"[DualSide] Flushed deferred cleanup ({_heapAfter >> 20} MB)");
    }

    private static bool BeforeUnloadUnusedAndGC()
    {
        if (!DualSideRuntime.Seeded) return true;
        long heap = GC.GetTotalMemory(false);
        if (heap - _heapAfter < HeldGarbageLimit)
        {
            _pendingCleanup = true;
            MelonLogger.Msg($"[DualSide] Deferred unloadUnusedAndGC ({heap >> 20} MB)");
            return false;
        }
        MelonLogger.Warning($"[DualSide] Heap {heap >> 20} MB, allowing unloadUnusedAndGC while split");
        _pendingCleanup = false;
        _lastCleanupAt = Time.unscaledTime;
        return true;
    }

    private static void AfterUnloadUnusedAndGC() => _heapAfter = GC.GetTotalMemory(false);

    private static void SetGcMode(GarbageCollector.Mode mode)
    {
        int side = DualSideRuntime.Current < 0 ? 0 : DualSideRuntime.Current;
        NoGc[side] = mode == GarbageCollector.Mode.Disabled;
        GarbageCollector.GCMode = NoGc[0] || NoGc[1] ? GarbageCollector.Mode.Disabled : GarbageCollector.Mode.Enabled;
    }

    private static void Collect()
    {
        long heap = GC.GetTotalMemory(false);
        if (DualSideRuntime.Seeded && heap - _heapAfter < HeldGarbageLimit)
        {
            _pendingCleanup = true;
            return;
        }
        bool busy = DualSideRuntime.Current >= 0 && NoGc[1 - DualSideRuntime.Current];
        var mode = GarbageCollector.GCMode;
        if (busy) { GarbageCollector.GCMode = GarbageCollector.Mode.Enabled; MelonLogger.Warning($"[DualSide] Heap {heap >> 20} MB, forcing GC during song"); }
        GC.Collect();
        if (busy) GarbageCollector.GCMode = mode;
        _heapAfter = GC.GetTotalMemory(false);
    }

    private static void LongSongTaken(bool useExternalSetting, bool isEntry1P, bool isEntry2P)
    {
        if (DualSideRuntime.Seeded) GameManager.TempMaxTrackCount = GameManager.ThisMaxTrackCount - GameManager.PlayedLongMusicNum;
        else GameManager.SetMaxTrack(useExternalSetting, isEntry1P, isEntry2P);
    }

    private static IEnumerable<CodeInstruction> PoliteCollection(IEnumerable<CodeInstruction> code)
    {
        var setMode = AccessTools.PropertySetter(typeof(GarbageCollector), nameof(GarbageCollector.GCMode));
        var collect = AccessTools.Method(typeof(GC), nameof(GC.Collect), Type.EmptyTypes);
        var tracks = AccessTools.Method(typeof(GameManager), nameof(GameManager.SetMaxTrack));
        foreach (var op in code)
        {
            if (op.Calls(setMode)) op.operand = AccessTools.Method(typeof(MemoryPolicy), nameof(SetGcMode));
            else if (op.Calls(collect)) op.operand = AccessTools.Method(typeof(MemoryPolicy), nameof(Collect));
            else if (op.Calls(tracks)) op.operand = AccessTools.Method(typeof(MemoryPolicy), nameof(LongSongTaken));
            yield return op;
        }
    }
}