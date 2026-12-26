using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using MelonLoader;
using Monitor;
using Monitor.MusicSelect.ChainList;
using Process;
using SinmaiDualSide.Core;
using UnityEngine;
using Object = UnityEngine.Object;
using Type = System.Type;

namespace SinmaiDualSide.Perf;

// Pins core UI prefabs/sprites at boot and caches repeated Resources.Load / LoadAll lookups in page transitions.
internal static class AssetWarmup
{
    private static readonly Dictionary<string, Object> SingleCache = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, Array> AllCache = new(StringComparer.Ordinal);
    private static bool _started;

    internal static void Install(HarmonyLib.Harmony h)
    {
        var trans = new HarmonyMethod(typeof(AssetWarmup), nameof(RedirectResources));
        var targets = new MethodBase[]
        {
            AccessTools.Method(typeof(MusicSelectProcess), "OnStart", Type.EmptyTypes),
            AccessTools.Method(typeof(MusicSelectMonitor), nameof(MusicSelectMonitor.Initialize), new[] { typeof(int), typeof(bool) }),
            AccessTools.Method(typeof(MusicSelectChainList), nameof(MusicSelectChainList.AdvancedInitialize)),
            AccessTools.Method(typeof(ResultProcess), "OnStart", Type.EmptyTypes),
        };
        foreach (var m in targets)
            if (m != null) h.Patch(m, transpiler: trans);
    }

    internal static void Begin(MonoBehaviour host)
    {
        if (_started || host == null) return;
        _started = true;
        host.StartCoroutine(WarmRoutine());
    }

    public static T Load<T>(string path) where T : Object
    {
        if (string.IsNullOrEmpty(path)) return null;
        string key = typeof(T).FullName + "|" + path;
        if (SingleCache.TryGetValue(key, out var cached))
        {
            if (cached != null) return (T)cached;
            SingleCache.Remove(key);
        }
        var asset = Resources.Load<T>(path);
        if (asset != null)
        {
            asset.hideFlags |= HideFlags.DontUnloadUnusedAsset;
            SingleCache[key] = asset;
        }
        return asset;
    }

    public static T[] LoadAll<T>(string path) where T : Object
    {
        if (string.IsNullOrEmpty(path)) return Array.Empty<T>();
        string key = typeof(T).FullName + "|" + path;
        if (AllCache.TryGetValue(key, out var cached)) return (T[])cached;
        var assets = Resources.LoadAll<T>(path) ?? Array.Empty<T>();
        for (int i = 0; i < assets.Length; i++)
            if (assets[i] != null) assets[i].hideFlags |= HideFlags.DontUnloadUnusedAsset;
        AllCache[key] = assets;
        return assets;
    }

    private static IEnumerator WarmRoutine()
    {
        yield return null;
        string[] prefabs =
        {
            "Process/MusicSelect/MusicSelectProcess",
            "Process/TrackStart/TrackStartProcess",
            "Process/Game/GameProcess",
            "Process/Result/ResultProcess",
            "Process/NextTrack/NextTrackProcess",
            "Process/ChangeScreen/Prefabs/ChangeScreen_01",
            "Process/ChangeScreen/Prefabs/Sub_ChangeScreen",
        };
        GameObject musicSelectPrefab = null;
        int pinned = 0;
        foreach (string path in prefabs)
        {
            while (DualSideRuntime.InSong(0) || DualSideRuntime.InSong(1)) yield return null;
            var req = Resources.LoadAsync<GameObject>(path);
            if (req == null) continue;
            while (!req.isDone) yield return null;
            if (req.asset is GameObject go)
            {
                go.hideFlags |= HideFlags.DontUnloadUnusedAsset;
                SingleCache[typeof(GameObject).FullName + "|" + path] = go;
                pinned++;
                if (path.EndsWith("MusicSelectProcess", StringComparison.Ordinal)) musicSelectPrefab = go;
                PreparedGamePool.RegisterMonitorPrefab(go, 4);
            }
            yield return null;
        }

        foreach (string sheet in new[] { "Process/MusicSelect/Sprites/Option", "Process/MusicSelect/Sprites/Sort" })
        {
            while (DualSideRuntime.InSong(0) || DualSideRuntime.InSong(1)) yield return null;
            pinned += LoadAll<Sprite>(sheet).Length;
            yield return null;
        }

        foreach (string rank in new[] { "D", "C", "B", "BB", "BBB", "A", "AA", "AAA", "S", "Sp", "SS", "SSp", "SSS", "SSSp" })
        {
            if (Load<Animator>("Process/Result/Prefabs/ClearRank/" + rank) != null) pinned++;
        }

        if (musicSelectPrefab != null) PreparedCards.BeginDualPool(musicSelectPrefab);
        PreparedGamePool.RegisterGameNotes();
        MelonLogger.Msg($"[DualSide] Pinned {pinned} UI assets");
    }

    private static IEnumerable<CodeInstruction> RedirectResources(IEnumerable<CodeInstruction> code)
    {
        var loadOpen = AccessTools.Method(typeof(AssetWarmup), nameof(Load));
        var loadAllOpen = AccessTools.Method(typeof(AssetWarmup), nameof(LoadAll));
        foreach (var op in code)
        {
            if (op.opcode == OpCodes.Call && op.operand is MethodInfo call && call.DeclaringType == typeof(Resources) && call.IsGenericMethod)
            {
                var p = call.GetParameters();
                if (p.Length == 1 && p[0].ParameterType == typeof(string))
                {
                    if (call.Name == nameof(Resources.Load))
                        op.operand = loadOpen.MakeGenericMethod(call.GetGenericArguments());
                    else if (call.Name == nameof(Resources.LoadAll))
                        op.operand = loadAllOpen.MakeGenericMethod(call.GetGenericArguments());
                }
            }
            yield return op;
        }
    }
}