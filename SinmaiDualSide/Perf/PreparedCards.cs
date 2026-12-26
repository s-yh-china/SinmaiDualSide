using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using MelonLoader;
using UI.DaisyChainList;
using UnityEngine;
using Object = UnityEngine.Object;

namespace SinmaiDualSide.Perf;

// Pre-instantiates standby DaisyChainList cards on calm frames and wakes them incrementally during StagedStart.
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class PreparedCards
{
    private const int PerTemplateCap = 128;
    private const int MaxPerFrame = 12;
    private const double FrameBudgetMs = 4.0;
    private static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;

    private static readonly Dictionary<int, Queue<ChainObject>> Slots = new();
    private static readonly Dictionary<string, Queue<ChainObject>> SlotsByName = new(StringComparer.Ordinal);
    private static readonly List<ChainObject> DualTemplates = [];
    private static readonly HashSet<string> LoggedMissNames = new(StringComparer.Ordinal);
    private static GameObject _staging;
    private static bool _enabled;
    private static FieldInfo _source, _decoration;
    private static FieldInfo _viewTransformField, _spotArrayField, _animSpotArrayField, _scrollCardField;
    private static FieldInfo _chainObjectListField, _separateObjectListField;
    private static int _dualTemplateCursor, _hits, _misses;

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
        if (_source?.FieldType != typeof(ChainObject) || _decoration?.FieldType != typeof(SeparateBaseChainObject)) return;
        var site = AccessTools.DeclaredMethod(typeof(DaisyChainList), "Initialize", Type.EmptyTypes);
        if (site == null || site.ReturnType != typeof(void)) return;
        h.Patch(site,
            prefix: new HarmonyMethod(typeof(PreparedCards), nameof(SkipAlreadyInitializedList)),
            transpiler: new HarmonyMethod(typeof(PreparedCards), nameof(UseStandby)));
        h.Patch(AccessTools.Method(typeof(ChainObject), nameof(ChainObject.SetChainActive), [typeof(bool)]),
            postfix: new HarmonyMethod(typeof(PreparedCards), nameof(EnsureActiveWhenShown)));
    }

    private static bool SkipAlreadyInitializedList(DaisyChainList __instance) =>
        !(_scrollCardField?.GetValue(__instance) != null
          && _chainObjectListField?.GetValue(__instance) is List<ChainObject> { Count: >= 11 });

    // Builds DaisyChainList standby cards incrementally and wakes active slots behind the curtain so first Deploy does not spike.
    internal static bool InitChainStep(DaisyChainList list, int countPerStep, int maxActiveCards = 11)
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
        if (view == null || src == null) { list.Initialize(); return true; }

        var done = 0;
        while (cards.Count < 11 && done < countPerStep)
        {
            var idx = cards.Count;
            var card = TakeCore(src, view, wake: idx < maxActiveCards);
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
            var scroll = TakeCore(src, view, wake: false);
            scroll.name = src.name + "_ScrollCard";
            scroll.ResetChain();
            scroll.SetChainActive(false);
            _scrollCardField?.SetValue(list, scroll);
            return true;
        }
        return cards.Count >= 11;
    }

    private static void EnsureActiveWhenShown(ChainObject __instance, bool isActive)
    {
        if (isActive && __instance != null && !__instance.gameObject.activeSelf)
            __instance.gameObject.SetActive(true);
    }

    private static IEnumerable<CodeInstruction> UseStandby(IEnumerable<CodeInstruction> original)
    {
        var code = new List<CodeInstruction>(original);
        var sites = new List<CodeInstruction>();
        CodeInstruction ornament = null;
        var ornaments = 0;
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
        (SeparateBaseChainObject)TakeCore(source, target, wake: false);

    private static ChainObject Take(ChainObject source, Transform target) => TakeCore(source, target, wake: false);

    private static ChainObject TakeCore(ChainObject source, Transform target, bool wake)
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
                    if (wake && !item.gameObject.activeSelf) item.gameObject.SetActive(true);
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
        foreach (var list in prefab.GetComponentsInChildren<DaisyChainList>(true))
        {
            AddTemplate(_source.GetValue(list) as ChainObject);
            AddTemplate(_decoration.GetValue(list) as SeparateBaseChainObject);
        }
        if (DualTemplates.Count == 0) return;
        if (_staging == null)
        {
            _staging = new GameObject("SinmaiDualSide.StandbyCards")
            {
                transform = { position = new Vector3(100000f, 100000f, 0f), localScale = Vector3.zero }
            };
            Object.DontDestroyOnLoad(_staging);
        }
        MelonLogger.Msg($"[DualSide] PreparedCards armed: {DualTemplates.Count} templates (cap={PerTemplateCap})");
        return;

        void AddTemplate(ChainObject src)
        {
            if (src == null || src.gameObject.scene.IsValid()) return;
            var id = src.GetInstanceID();
            if (!Slots.TryGetValue(id, out var q))
            {
                q = new Queue<ChainObject>(PerTemplateCap);
                Slots.Add(id, q);
                if (!SlotsByName.ContainsKey(src.name)) SlotsByName.Add(src.name, q);
            }
            if (!DualTemplates.Contains(src)) DualTemplates.Add(src);
        }
    }

    internal static void StepDualPool()
    {
        if (!_enabled || DualTemplates.Count == 0 || _staging == null || Time.unscaledDeltaTime > 0.018f) return;
        var start = Stopwatch.GetTimestamp();
        var made = 0;
        for (var n = 0; n < DualTemplates.Count * 2 && made < MaxPerFrame; n++)
        {
            var tpl = DualTemplates[_dualTemplateCursor++ % DualTemplates.Count];
            if (tpl == null) continue;
            var id = tpl.GetInstanceID();
            if (!Slots.TryGetValue(id, out var q)) { q = new Queue<ChainObject>(PerTemplateCap); Slots[id] = q; }
            if (q.Count >= PerTemplateCap) continue;
            var item = Object.Instantiate(tpl, _staging.transform);
            item.gameObject.SetActive(false);
            q.Enqueue(item);
            made++;
            if ((Stopwatch.GetTimestamp() - start) * MsPerTick >= FrameBudgetMs) break;
        }
    }

    internal static void ReportStats()
    {
        if (_hits == 0 && _misses == 0) return;
        MelonLogger.Msg($"[DualSide] PreparedCards stats: hits={_hits} misses={_misses}");
    }
}