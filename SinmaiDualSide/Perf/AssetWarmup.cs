using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using MAI2.Util;
using Manager;
using MelonLoader;
using Monitor;
using Monitor.MusicSelect.ChainList;
using Process;
using SinmaiDualSide.Core;
using UnityEngine;
using Object = UnityEngine.Object;
using Type = System.Type;

namespace SinmaiDualSide.Perf;

// Pins core UI prefabs/sprites at boot and caches repeated Resources.Load / LoadAll and read-only AssetManager lookups.
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class AssetWarmup
{
    private const int AssetCacheLimit = 64;
    private static readonly Dictionary<string, Object> SingleCache = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, Array> AllCache = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, Texture2D> TextureCache = new(StringComparer.Ordinal);
    private static readonly Dictionary<int, GameObject> NaviPrefabCache = new();
    private static bool _started;

    internal static void Install(HarmonyLib.Harmony h)
    {
        var trans = new HarmonyMethod(typeof(AssetWarmup), nameof(RedirectResources));
        var targets = new MethodBase[]
        {
            AccessTools.Method(typeof(MusicSelectProcess), "OnStart", Type.EmptyTypes),
            AccessTools.Method(typeof(MusicSelectMonitor), nameof(MusicSelectMonitor.Initialize), [typeof(int), typeof(bool)]),
            AccessTools.Method(typeof(MusicSelectChainList), nameof(MusicSelectChainList.AdvancedInitialize)),
            AccessTools.Method(typeof(ResultProcess), "OnStart", Type.EmptyTypes),
            AccessTools.Method(typeof(NextTrackProcess), "OnStart", Type.EmptyTypes),
            AccessTools.Method(typeof(FadeProcess), "OnStart", Type.EmptyTypes),
            AccessTools.Method(typeof(MapResultProcess), "OnStart", Type.EmptyTypes),
            AccessTools.Method(typeof(PhotoEditProcess), "OnStart", Type.EmptyTypes),
            AccessTools.Method(typeof(CollectionProcess), "OnStart", Type.EmptyTypes),
            AccessTools.Method(typeof(GameOverProcess), "OnStart", Type.EmptyTypes),
            AccessTools.Method(typeof(DataSaveProcess), "OnStart", Type.EmptyTypes),
            AccessTools.Method(typeof(ContinueProcess), "OnStart", Type.EmptyTypes),
            AccessTools.Method(typeof(UnlockProcess), "OnStart", Type.EmptyTypes),
            AccessTools.Method(typeof(AdvertiseProcess), "OnStart", Type.EmptyTypes),
            AccessTools.Method(typeof(RegionalSelectProcess), "OnStart", Type.EmptyTypes),
            AccessTools.Method(typeof(EntryProcess), "OnStart", Type.EmptyTypes)
        };
        foreach (var m in targets)
            if (m != null) h.Patch(m, transpiler: trans);

        var preTex = new HarmonyMethod(typeof(AssetWarmup), nameof(BeforeGetCachedTexture));
        var postTex = new HarmonyMethod(typeof(AssetWarmup), nameof(AfterGetCachedTexture));
        foreach (var name in new[] { nameof(AssetManager.GetCharacterTexture2D), nameof(AssetManager.GetScoreRankingTexture2D) })
        {
            var m = AccessTools.Method(typeof(AssetManager), name, [typeof(string)]);
            if (m != null) h.Patch(m, prefix: preTex, postfix: postTex);
        }
        var getNavi = AccessTools.Method(typeof(AssetManager), nameof(AssetManager.GetNaviCharaPrefab), [typeof(int)]);
        if (getNavi != null)
            h.Patch(getNavi, prefix: new HarmonyMethod(typeof(AssetWarmup), nameof(BeforeGetNaviPrefab)),
                postfix: new HarmonyMethod(typeof(AssetWarmup), nameof(AfterGetNaviPrefab)));
    }

    private static bool BeforeGetCachedTexture(string filename, ref Texture2D __result)
    {
        if (string.IsNullOrEmpty(filename) || !TextureCache.TryGetValue(filename, out var cached)) return true;
        if (cached != null) { __result = cached; return false; }
        TextureCache.Remove(filename);
        return true;
    }

    private static void AfterGetCachedTexture(string filename, Texture2D __result)
    {
        if (string.IsNullOrEmpty(filename) || __result == null) return;
        if (TextureCache.Count >= AssetCacheLimit) TextureCache.Clear();
        TextureCache[filename] = __result;
    }

    private static bool BeforeGetNaviPrefab(int id, ref GameObject __result)
    {
        if (!NaviPrefabCache.TryGetValue(id, out var cached)) return true;
        if (cached != null) { __result = cached; return false; }
        NaviPrefabCache.Remove(id);
        return true;
    }

    private static void AfterGetNaviPrefab(int id, GameObject __result)
    {
        if (__result == null) return;
        if (NaviPrefabCache.Count >= 32) NaviPrefabCache.Clear();
        NaviPrefabCache[id] = __result;
    }

    internal static void Begin(MonoBehaviour host)
    {
        if (_started || host == null) return;
        _started = true;
        host.StartCoroutine(WarmRoutine());
    }

    internal static bool TryGetCached<T>(string path, out T asset) where T : Object
    {
        if (!string.IsNullOrEmpty(path) && SingleCache.TryGetValue(typeof(T).FullName + "|" + path, out var cached))
        {
            if (cached != null) { asset = (T)cached; return true; }
            SingleCache.Remove(typeof(T).FullName + "|" + path);
        }
        asset = null;
        return false;
    }

    internal static void Pin<T>(string path, T asset) where T : Object
    {
        if (string.IsNullOrEmpty(path) || asset == null) return;
        asset.hideFlags |= HideFlags.DontUnloadUnusedAsset;
        SingleCache[typeof(T).FullName + "|" + path] = asset;
    }

    public static T Load<T>(string path) where T : Object
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (TryGetCached<T>(path, out var cached)) return cached;
        var asset = Resources.Load<T>(path);
        Pin(path, asset);
        return asset;
    }

    public static T[] LoadAll<T>(string path) where T : Object
    {
        if (string.IsNullOrEmpty(path)) return [];
        var key = typeof(T).FullName + "|" + path;
        if (AllCache.TryGetValue(key, out var cached)) return (T[])cached;
        var assets = Resources.LoadAll<T>(path) ?? [];
        foreach (var asset in assets)
            if (asset != null) asset.hideFlags |= HideFlags.DontUnloadUnusedAsset;
        AllCache[key] = assets;
        return assets;
    }

    private static IEnumerator WarmRoutine()
    {
        yield return null;
        var isFesta = Singleton<FestaManager>.Instance.IsFestaAppearance();
        (string Path, int Count)[] prefabs =
        [
            ("Process/MusicSelect/MusicSelectProcess", 4),
            ("Process/TrackStart/TrackStartProcess", 4),
            ("Process/Game/GameProcess", 4),
            ("Process/Result/ResultProcess", 4),
            ("Process/NextTrack/NextTrackProcess", 4),
            ("Process/Fade/FadeProcess", 8),
            ("Process/ChangeScreen/Prefabs/ChangeScreen_01", isFesta ? 2 : 8),
            ("Process/ChangeScreen/Prefabs/ChangeScreen_03", isFesta ? 8 : 2),
            ("Process/ChangeScreen/Prefabs/Sub_ChangeScreen", 8)
        ];
        GameObject musicSelectPrefab = null;
        var pinned = 0;
        foreach (var (path, count) in prefabs)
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
                PreparedGamePool.RegisterMonitorPrefab(go, count);
            }
            yield return null;
        }

        foreach (var sheet in new[] { "Process/MusicSelect/Sprites/Option", "Process/MusicSelect/Sprites/Sort" })
        {
            while (DualSideRuntime.InSong(0) || DualSideRuntime.InSong(1)) yield return null;
            pinned += LoadAll<Sprite>(sheet).Length;
            yield return null;
        }

        foreach (var rank in new[] { "D", "C", "B", "BB", "BBB", "A", "AA", "AAA", "S", "Sp", "SS", "SSp", "SSS", "SSSp" })
        {
            var anim = Load<Animator>("Process/Result/Prefabs/ClearRank/" + rank);
            if (anim != null)
            {
                pinned++;
                PreparedGamePool.RegisterResultAnimator(anim);
            }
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
                    op.operand = call.Name switch
                    {
                        nameof(Resources.Load) => loadOpen.MakeGenericMethod(call.GetGenericArguments()),
                        nameof(Resources.LoadAll) => loadAllOpen.MakeGenericMethod(call.GetGenericArguments()),
                        _ => op.operand
                    };
                }
            }
            yield return op;
        }
    }
}