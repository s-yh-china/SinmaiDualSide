using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using MelonLoader;
using Monitor;
using Monitor.MusicSelect.ChainList;
using UI.DaisyChainList;
using UnityEngine;
using Object = UnityEngine.Object;

namespace SinmaiDualSide;

// Pre-instantiates and pre-awakes standby chain cards on calm non-song frames so song select opens without stalling.
internal static class PreparedCards
{
    private const int PerTemplateCap = 128;
    private const int MaxPerFrame = 12;
    private const double FrameBudgetMs = 4.0;
    private static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;

    private static readonly Dictionary<int, Queue<ChainObject>> Slots = new();
    private static readonly Dictionary<string, Queue<ChainObject>> SlotsByName = new(StringComparer.Ordinal);
    private static readonly List<ChainObject> DualTemplates = new();
    private static readonly HashSet<string> LoggedMissNames = new(StringComparer.Ordinal);
    private static GameObject _staging;
    private static bool _enabled;
    private static FieldInfo _source, _decoration;
    private static FieldInfo _viewTransformField, _spotArrayField, _animSpotArrayField, _scrollCardField;
    private static FieldInfo _chainObjectListField, _separateObjectListField;
    private static FieldInfo _menuObjectListField;
    private static FieldInfo _monMusicListField, _monMenuListField, _monGenreListField;
    private static int _dualTemplateCursor;
    private static int _hits, _misses;

    internal static void Install(HarmonyLib.Harmony h)
    {
        _source = AccessTools.Field(typeof(DaisyChainList), "_originalChainObject");
        _decoration = AccessTools.Field(typeof(DaisyChainList), "_originalSeparateChainObject");
        _viewTransformField = AccessTools.Field(typeof(DaisyChainList), "_viewTransform");
        _spotArrayField = AccessTools.Field(typeof(DaisyChainList), "SpotArray");
        _animSpotArrayField = AccessTools.Field(typeof(DaisyChainList), "AnimationSpotArray");
        _scrollCardField = AccessTools.Field(typeof(DaisyChainList), "ScrollChainCard");
        _chainObjectListField = AccessTools.Field(typeof(DaisyChainList), "ChainObjectList");
        _separateObjectListField = AccessTools.Field(typeof(DaisyChainList), "SeparateObjectList");
        _menuObjectListField = AccessTools.Field(typeof(MenuCardObject), "_menuObjectList");
        _monMusicListField = AccessTools.Field(typeof(MusicSelectMonitor), "_musicChainList");
        _monMenuListField = AccessTools.Field(typeof(MusicSelectMonitor), "_menuChainList");
        _monGenreListField = AccessTools.Field(typeof(MusicSelectMonitor), "_genreChainList");
        if (_source?.FieldType != typeof(ChainObject) || _decoration?.FieldType != typeof(SeparateBaseChainObject)) return;
        var site = AccessTools.DeclaredMethod(typeof(DaisyChainList), "Initialize", Type.EmptyTypes);
        if (site == null || site.ReturnType != typeof(void)) return;
        h.Patch(site,
            prefix: new HarmonyMethod(typeof(PreparedCards), nameof(SkipAlreadyInitializedList)),
            transpiler: new HarmonyMethod(typeof(PreparedCards), nameof(UseStandby)));
        h.Patch(AccessTools.Method(typeof(ChainObject), nameof(ChainObject.SetChainActive), new[] { typeof(bool) }),
            postfix: new HarmonyMethod(typeof(PreparedCards), nameof(EnsureActiveWhenShown)));
        if (_chainObjectListField != null && _menuObjectListField != null)
        {
            h.Patch(AccessTools.Method(typeof(MenuChainList), nameof(MenuChainList.Deploy)),
                prefix: new HarmonyMethod(typeof(PreparedCards), nameof(BeforeMenuDeploy)));
        }
        h.Patch(AccessTools.Method(typeof(MusicSelectChainList), nameof(MusicSelectChainList.DeployMusicList)),
            prefix: new HarmonyMethod(typeof(PreparedCards), nameof(RestoreScale)));
        h.Patch(AccessTools.Method(typeof(MusicSelectMonitor), nameof(MusicSelectMonitor.ViewUpdate)),
            postfix: new HarmonyMethod(typeof(PreparedCards), nameof(StepWarmActiveCards)));
    }

    private static void RestoreScale(DaisyChainList __instance)
    {
        if (__instance != null && __instance.transform.localScale == Vector3.zero)
            __instance.transform.localScale = Vector3.one;
    }

    private static void BeforeMenuDeploy(MenuChainList __instance)
    {
        RestoreScale(__instance);
        TrimInactiveMenuCards(__instance);
    }

    private static bool SkipAlreadyInitializedList(DaisyChainList __instance)
    {
        if (_scrollCardField?.GetValue(__instance) != null
            && _chainObjectListField?.GetValue(__instance) is List<ChainObject> list && list.Count >= 11)
            return false;
        return true;
    }

    // Builds DaisyChainList standby cards incrementally so StagedStart can spread 11 cards across 2 frames.
    internal static bool InitChainStep(DaisyChainList list, int countPerStep)
    {
        if (list == null || _chainObjectListField?.GetValue(list) is not List<ChainObject> cards) return true;
        if (_scrollCardField?.GetValue(list) != null && cards.Count >= 11) return true;

        if (_spotArrayField?.GetValue(list) == null)
        {
            _spotArrayField?.SetValue(list, new ChainObject[11]);
            _animSpotArrayField?.SetValue(list, new ChainObject[5]);
        }

        var view = _viewTransformField?.GetValue(list) as Transform;
        var src = _source?.GetValue(list) as ChainObject;
        var sepSrc = _decoration?.GetValue(list) as SeparateBaseChainObject;
        var sepList = _separateObjectListField?.GetValue(list) as List<SeparateBaseChainObject>;
        if (view == null || src == null)
        {
            list.Initialize();
            return true;
        }

        int done = 0;
        while (cards.Count < 11 && done < countPerStep)
        {
            int idx = cards.Count;
            var card = Take(src, view);
            card.name = card.name.Replace("(Clone)", idx.ToString("00"));
            card.SetChainActive(false);
            cards.Add(card);
            if (sepSrc != null && sepList != null)
            {
                var sep = TakeDecoration(sepSrc, view);
                sep.name = sep.name.Replace("(Clone)", "_" + list.gameObject.name + "_" + idx.ToString("00"));
                sep.SetChainActive(false);
                sepList.Add(sep);
            }
            done++;
        }

        if (cards.Count >= 11 && _scrollCardField?.GetValue(list) == null)
        {
            var scroll = Take(src, view);
            scroll.name = src.name + "_ScrollCard";
            scroll.ResetChain();
            scroll.SetChainActive(false);
            _scrollCardField?.SetValue(list, scroll);
            return true;
        }
        return cards.Count >= 11;
    }

    private static bool IsChainVisible(DaisyChainList list) =>
        list != null && list.gameObject.activeInHierarchy && list.transform.localScale != Vector3.zero && list.IsListEnable;

    // Progressively activates 1 hidden standby card every 2nd calm frame (Genre -> Music -> Menu) off-scale without colliding with ProgressiveDeploy.
    private static void StepWarmActiveCards(MusicSelectMonitor __instance)
    {
        if (!DualSide.Seeded || __instance == null || !__instance.IsActive()) return;
        if (ProgressiveDeploy.LastWorkFrame == Time.frameCount || Time.unscaledDeltaTime > 0.017f || (Time.frameCount & 1) != 0) return;
        var genreList = _monGenreListField?.GetValue(__instance) as DaisyChainList;
        var musicList = _monMusicListField?.GetValue(__instance) as DaisyChainList;
        var menuList = _monMenuListField?.GetValue(__instance) as MenuChainList;

        // First priority: wake Genre cards during the 0.5s PlayCoroutine fade-in before DeployGenreList runs.
        if (genreList != null && !IsChainVisible(genreList))
        {
            if (!genreList.gameObject.activeSelf)
            {
                genreList.transform.localScale = Vector3.zero;
                genreList.gameObject.SetActive(true);
            }
            if (WakeOneCard(genreList, 11, trimMenu: false)) return;
        }

        // Second priority: wake Music cards off-scale while browsing Genre.
        if (musicList != null && !IsChainVisible(musicList))
        {
            if (!musicList.gameObject.activeSelf)
            {
                musicList.transform.localScale = Vector3.zero;
                musicList.gameObject.SetActive(true);
            }
            if (WakeOneCard(musicList, 11, trimMenu: false)) return;
        }

        // Third priority: wake trimmed Menu cards off-scale while browsing Music.
        if (menuList != null && !IsChainVisible(menuList))
        {
            if (!menuList.gameObject.activeSelf)
            {
                TrimInactiveMenuCards(menuList);
                menuList.transform.localScale = Vector3.zero;
                menuList.gameObject.SetActive(true);
            }
            WakeOneCard(menuList, 6, trimMenu: true);
        }
    }

    private static bool WakeOneCard(DaisyChainList list, int maxCount, bool trimMenu)
    {
        if (_chainObjectListField?.GetValue(list) is not List<ChainObject> cards || cards.Count == 0) return false;
        int limit = Math.Min(maxCount, cards.Count);
        for (int i = 0; i < limit; i++)
        {
            var card = cards[i];
            if (card == null || card.gameObject.activeSelf) continue;
            if (trimMenu && card is MenuCardObject mc && _menuObjectListField?.GetValue(mc) is List<GameObject> pages)
            {
                for (int j = 0; j < pages.Count; j++)
                    if (j != i && pages[j] != null && pages[j].activeSelf) pages[j].SetActive(false);
            }
            card.SetChainActive(false);
            card.gameObject.SetActive(true);
            return true;
        }
        return false;
    }

    private static void EnsureActiveWhenShown(ChainObject __instance, bool isActive)
    {
        if (isActive && __instance != null && !__instance.gameObject.activeSelf)
            __instance.gameObject.SetActive(true);
    }

    // Disables the 5 unused sub-pages on inactive MenuCardObjects before GetChain activates them, cutting 5/6 of UI wake cost.
    private static void TrimInactiveMenuCards(MenuChainList __instance)
    {
        if (_chainObjectListField.GetValue(__instance) is not List<ChainObject> list) return;
        int limit = Math.Min(6, list.Count);
        for (int i = 0; i < limit; i++)
        {
            if (list[i] is not MenuCardObject card || card.gameObject.activeSelf) continue;
            if (_menuObjectListField.GetValue(card) is not List<GameObject> pages) continue;
            for (int j = 0; j < pages.Count; j++)
            {
                if (j != i && pages[j] != null && pages[j].activeSelf)
                    pages[j].SetActive(false);
            }
        }
    }

    private static IEnumerable<CodeInstruction> UseStandby(IEnumerable<CodeInstruction> original)
    {
        var code = new List<CodeInstruction>(original);
        var sites = new List<CodeInstruction>();
        CodeInstruction ornament = null;
        int ornaments = 0;
        foreach (var op in code)
        {
            if (op.opcode != OpCodes.Call || op.operand is not MethodInfo call || call.DeclaringType != typeof(Object)
                || call.Name != nameof(Object.Instantiate) || !call.IsGenericMethod)
                continue;
            var p = call.GetParameters();
            if (p.Length != 2 || p[0].ParameterType != call.ReturnType || p[1].ParameterType != typeof(Transform)) continue;
            if (call.ReturnType == typeof(ChainObject)) sites.Add(op);
            if (call.ReturnType == typeof(SeparateBaseChainObject)) { ++ornaments; ornament = op; }
        }
        _enabled = sites.Count == 2 && ornaments == 1;
        if (_enabled)
        {
            var take = AccessTools.DeclaredMethod(typeof(PreparedCards), nameof(Take));
            foreach (var site in sites) site.operand = take;
            ornament.operand = AccessTools.DeclaredMethod(typeof(PreparedCards), nameof(TakeDecoration));
        }
        return code;
    }

    private static SeparateBaseChainObject TakeDecoration(SeparateBaseChainObject source, Transform target) =>
        (SeparateBaseChainObject)Take(source, target);

    private static ChainObject Take(ChainObject source, Transform target)
    {
        if (_staging != null && source != null && target != null)
        {
            if (!Slots.TryGetValue(source.GetInstanceID(), out var queue))
                SlotsByName.TryGetValue(source.name, out queue);
            while (queue != null && queue.Count != 0)
            {
                var item = queue.Dequeue();
                if (item != null && item.transform.parent == _staging.transform)
                {
                    item.transform.SetParent(target, false);
                    _hits++;
                    return item;
                }
            }
        }
        _misses++;
        if (source != null && LoggedMissNames.Add(source.name))
            MelonLogger.Msg($"[DualSide] PreparedCards miss template: {source.name} (scene={source.gameObject.scene.IsValid()})");
        return Object.Instantiate(source, target);
    }

    internal static void BeginDualPool(GameObject prefab)
    {
        if (!_enabled || prefab == null) return;
        DualTemplates.Clear();
        void AddTemplate(ChainObject src)
        {
            if (src == null || src.gameObject.scene.IsValid()) return;
            int id = src.GetInstanceID();
            if (!Slots.TryGetValue(id, out var q))
            {
                q = new Queue<ChainObject>(PerTemplateCap);
                Slots.Add(id, q);
                if (!SlotsByName.ContainsKey(src.name)) SlotsByName.Add(src.name, q);
            }
            if (!DualTemplates.Contains(src)) DualTemplates.Add(src);
        }
        foreach (var list in prefab.GetComponentsInChildren<DaisyChainList>(true))
        {
            AddTemplate(_source.GetValue(list) as ChainObject);
            AddTemplate(_decoration.GetValue(list) as SeparateBaseChainObject);
        }
        if (DualTemplates.Count == 0) return;
        if (_staging == null)
        {
            // Keep staging active off-screen so nested Awake() work runs during calm frames, then deactivate each card.
            _staging = new GameObject("SinmaiDualSide.StandbyCards");
            _staging.transform.position = new Vector3(100000f, 100000f, 0f);
            _staging.transform.localScale = Vector3.zero;
            Object.DontDestroyOnLoad(_staging);
        }
        MelonLogger.Msg($"[DualSide] PreparedCards armed: {DualTemplates.Count} templates (cap={PerTemplateCap})");
    }

    internal static void StepDualPool()
    {
        if (!_enabled || DualTemplates.Count == 0 || _staging == null || Time.unscaledDeltaTime > 0.018f) return;
        long start = Stopwatch.GetTimestamp();
        int made = 0;
        for (int n = 0; n < DualTemplates.Count * 2 && made < MaxPerFrame; n++)
        {
            var tpl = DualTemplates[_dualTemplateCursor++ % DualTemplates.Count];
            if (tpl == null) continue;
            int id = tpl.GetInstanceID();
            if (!Slots.TryGetValue(id, out var q)) { q = new Queue<ChainObject>(PerTemplateCap); Slots[id] = q; }
            if (q.Count >= PerTemplateCap) continue;
            var item = Object.Instantiate(tpl, _staging.transform);
            item.gameObject.SetActive(false);
            q.Enqueue(item);
            made++;
            if ((Stopwatch.GetTimestamp() - start) * MsPerTick >= FrameBudgetMs) break;
        }
    }

    internal static bool HasMinStock(int minPerTemplate)
    {
        if (!_enabled || DualTemplates.Count == 0) return false;
        foreach (var tpl in DualTemplates)
        {
            if (tpl == null) continue;
            if (!Slots.TryGetValue(tpl.GetInstanceID(), out var q) || q.Count < minPerTemplate) return false;
        }
        return true;
    }

    internal static void ReportStats()
    {
        if (_hits == 0 && _misses == 0) return;
        MelonLogger.Msg($"[DualSide] PreparedCards stats: hits={_hits} misses={_misses}");
    }
}