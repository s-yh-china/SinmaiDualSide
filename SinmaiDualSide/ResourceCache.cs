using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Monitor;
using Monitor.MusicSelect.ChainList;
using Process;
using UnityEngine;
using Object = UnityEngine.Object;
using Type = System.Type;

namespace SinmaiDualSide;

// Caches repeated Resources.Load / Resources.LoadAll lookups in heavy page transitions so Unity never rescans resources.assets mid-song.
internal static class ResourceCache
{
    private static readonly Dictionary<string, Object> SingleCache = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, Array> AllCache = new(StringComparer.Ordinal);

    internal static void Install(HarmonyLib.Harmony h)
    {
        var trans = new HarmonyMethod(typeof(ResourceCache), nameof(RedirectResources));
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

    internal static void WarmCommonResultAssets()
    {
        foreach (string rank in new[] { "D", "C", "B", "BB", "BBB", "A", "AA", "AAA", "S", "Sp", "SS", "SSp", "SSS", "SSSp" })
            Load<Animator>("Process/Result/Prefabs/ClearRank/" + rank);
        LoadAll<Sprite>("Process/MusicSelect/Sprites/Option");
        LoadAll<Sprite>("Process/MusicSelect/Sprites/Sort");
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
        if (AllCache.TryGetValue(key, out var cached))
            return (T[])cached;
        var assets = Resources.LoadAll<T>(path) ?? Array.Empty<T>();
        for (int i = 0; i < assets.Length; i++)
            if (assets[i] != null) assets[i].hideFlags |= HideFlags.DontUnloadUnusedAsset;
        AllCache[key] = assets;
        return assets;
    }

    private static IEnumerable<CodeInstruction> RedirectResources(IEnumerable<CodeInstruction> code)
    {
        var loadOpen = AccessTools.Method(typeof(ResourceCache), nameof(Load));
        var loadAllOpen = AccessTools.Method(typeof(ResourceCache), nameof(LoadAll));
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