using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using MAI2.Util;
using Manager;
using MelonLoader;
using Monitor;
using Monitor.Game;
using Process;
using UnityEngine;
using Object = UnityEngine.Object;
using Type = System.Type;

namespace SinmaiDualSide;

// Pre-instantiates and pre-awakes GameCtrl note/launcher pools and heavy monitor prefabs on calm non-song frames.
internal static class PreparedGamePool
{
    private const double PoolFrameBudgetMs = 3.5;
    private const int MaxPoolItemsPerFrame = 48;
    private static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;

    private sealed class Entry
    {
        internal Object Prefab;
        internal int TargetCount;
        internal bool IsMonitor;
        internal readonly Queue<Object> Ready = new();
    }

    private static readonly Dictionary<int, Entry> Entries = new();
    private static readonly List<Entry> Order = new();
    private static GameObject _staging;
    private static GameObject _canvasStaging;
    private static int _cursor;
    private static bool _gameNotesRegistered;
    private static bool _spritesPreloaded;
    private static FieldInfo _resultBgCanvasField;
    private static FieldInfo _resultMainField;
    private static int _poolHits, _poolMisses, _monHits, _monMisses;

    internal static void Install(HarmonyLib.Harmony h)
    {
        _resultBgCanvasField = AccessTools.Field(typeof(ResultMonitor), "_backgroundCanvasObject");
        _resultMainField = AccessTools.Field(typeof(MonitorBase), "Main");

        h.Patch(AccessTools.Method(typeof(GameCtrl), nameof(GameCtrl.CreateNotePool)),
            transpiler: new HarmonyMethod(typeof(PreparedGamePool), nameof(PatchNotePool)));
        h.Patch(AccessTools.Method(typeof(GameCtrl), nameof(GameCtrl.CreateNoteLuncher)),
            transpiler: new HarmonyMethod(typeof(PreparedGamePool), nameof(PatchNoteLauncher)));
        h.Patch(AccessTools.Method(typeof(GameMonitor), nameof(GameMonitor.Initialize), new[] { typeof(int), typeof(bool) }),
            transpiler: new HarmonyMethod(typeof(PreparedGamePool), nameof(PatchGameMonitorInit)));
        h.Patch(AccessTools.Method(typeof(TouchEffect), nameof(TouchEffect.SetUpParticle), new[] { typeof(int) }),
            transpiler: new HarmonyMethod(typeof(PreparedGamePool), nameof(PatchGameMonitorInit)));
        h.Patch(AccessTools.Method(typeof(ProcessBase), "CreateInstanceAndSetParent", new[] { typeof(GameObject), typeof(Transform) }),
            prefix: new HarmonyMethod(typeof(PreparedGamePool), nameof(BeforeCreateMonitor)));

        var preloaderAwake = AccessTools.Method(typeof(GameSpritePreLoader), "Awake", Type.EmptyTypes);
        if (preloaderAwake != null)
        {
            h.Patch(preloaderAwake,
                prefix: new HarmonyMethod(typeof(PreparedGamePool), nameof(BeforeSpritePreLoaderAwake)),
                postfix: new HarmonyMethod(typeof(PreparedGamePool), nameof(AfterSpritePreLoaderAwake)));
        }

        // Skip redundant UI/character instantiation on the hidden inactive ResultMonitor while split.
        var skipInactive = new HarmonyMethod(typeof(PreparedGamePool), nameof(SkipInactiveResultMonitor));
        foreach (string name in new[] { "InitRivalScore", "SetRivalScore", "SetStartData" })
        {
            var m = AccessTools.Method(typeof(ResultMonitor), name);
            if (m != null) h.Patch(m, prefix: skipInactive);
        }
    }

    private static bool BeforeSpritePreLoaderAwake(GameSpritePreLoader __instance)
    {
        if (!_spritesPreloaded) return true;
        __instance.gameObject.SetActive(false);
        return false;
    }

    private static void AfterSpritePreLoaderAwake()
    {
        if (_spritesPreloaded) return;
        _spritesPreloaded = true;
        foreach (string dir in new[] { "Process/Game/Sprites", "Textures/hy", "Textures/me" })
        {
            foreach (var tex in Resources.LoadAll<Texture2D>(dir))
                if (tex != null) tex.hideFlags |= HideFlags.DontUnloadUnusedAsset;
        }
    }

    private static bool SkipInactiveResultMonitor(ResultMonitor __instance) =>
        !DualSide.Seeded || __instance.IsActive();

    internal static void WarmPlayerParticles()
    {
        if (GameParticleContainer.TouchEffect == null) GameParticleContainer.Initialize();
        for (int p = 0; p < 2; p++)
        {
            var u = Singleton<UserDataManager>.Instance.GetUserData(p);
            if (u == null || !u.IsEntry) continue;
            int tap = (int)u.Option.TapDesign;
            int hold = (int)u.Option.HoldDesign;
            if (GameParticleContainer.TapEffect != null && tap >= 0 && tap < GameParticleContainer.TapEffect.Length)
                Register(GameParticleContainer.TapEffect[tap], 84);
            if (GameParticleContainer.TapExEffect != null && tap >= 0 && tap < GameParticleContainer.TapExEffect.Length)
                Register(GameParticleContainer.TapExEffect[tap], 84);
            if (GameParticleContainer.BreakEffect != null && tap >= 0 && tap < GameParticleContainer.BreakEffect.Length)
                Register(GameParticleContainer.BreakEffect[tap], 84);
            if (GameParticleContainer.HoldEffect != null && hold >= 0 && hold < GameParticleContainer.HoldEffect.Length)
                Register(GameParticleContainer.HoldEffect[hold], 84);
            if (GameParticleContainer.HoldReleaseEffect != null && hold >= 0 && hold < GameParticleContainer.HoldReleaseEffect.Length)
                Register(GameParticleContainer.HoldReleaseEffect[hold], 84);
        }
    }

    private static void EnsureStaging()
    {
        if (_staging == null)
        {
            _staging = new GameObject("SinmaiDualSide.GamePoolStaging");
            _staging.transform.position = new Vector3(100000f, 100000f, 0f);
            _staging.transform.localScale = Vector3.zero;
            Object.DontDestroyOnLoad(_staging);
        }
        if (_canvasStaging == null)
        {
            _canvasStaging = new GameObject("SinmaiDualSide.MonitorStaging", typeof(Canvas));
            var canvas = _canvasStaging.GetComponent<Canvas>();
            canvas.enabled = false;
            _canvasStaging.transform.position = new Vector3(100000f, 100000f, 0f);
            _canvasStaging.transform.localScale = Vector3.zero;
            Object.DontDestroyOnLoad(_canvasStaging);
        }
    }

    private static void Register(Object prefab, int targetCount, bool isMonitor = false)
    {
        if (prefab == null || targetCount <= 0) return;
        int id = prefab.GetInstanceID();
        if (Entries.TryGetValue(id, out var existing))
        {
            if (targetCount > existing.TargetCount) existing.TargetCount = targetCount;
            return;
        }
        var entry = new Entry { Prefab = prefab, TargetCount = targetCount, IsMonitor = isMonitor };
        Entries[id] = entry;
        Order.Add(entry);
    }

    internal static void RegisterMonitorPrefab(GameObject prefab, int count)
    {
        if (prefab == null) return;
        EnsureStaging();
        Register(prefab, count, isMonitor: true);

        // Also warm the inner GameCtrl prefab embedded on GameMonitor.
        var gm = prefab.GetComponent<GameMonitor>();
        if (gm != null)
        {
            var ctrlField = AccessTools.Field(typeof(GameMonitor), "GameContrullerPrefub");
            if (ctrlField?.GetValue(gm) is GameObject ctrlPrefab)
                Register(ctrlPrefab, 3, isMonitor: false);
        }
    }

    internal static void RegisterGameNotes()
    {
        if (_gameNotesRegistered) return;
        if (GameNotePrefabContainer.Tap == null) GameNotePrefabContainer.Initialize();
        if (GameNotePrefabContainer.Tap == null) return;
        _gameNotesRegistered = true;
        EnsureStaging();

        // Launcher / judge / effect prefabs (2 songs worth of standby capacity).
        Register(GameNotePrefabContainer.NoteLauncher, 16);
        Register(GameNotePrefabContainer.TouchBLauncher, 16);
        Register(GameNotePrefabContainer.TouchELauncher, 16);
        Register(GameNotePrefabContainer.TouchALauncher, 16);
        Register(GameNotePrefabContainer.TouchDLauncher, 16);
        Register(GameNotePrefabContainer.TouchCLauncher, 2);
        Register(GameNotePrefabContainer.SlideLauncher, 2);
        Register(GameNotePrefabContainer.TouchEffect, 82);
        Register(GameNotePrefabContainer.JudgeGrade, 16);
        Register(GameNotePrefabContainer.TouchJudgeGrade, 66);
        Register(GameNotePrefabContainer.TouchReserve, 66);
        Register(GameNotePrefabContainer.TrackSkip, 2);

        // Note pool prefabs (1.5-2 songs worth of standby capacity).
        Register(GameNotePrefabContainer.Tap, 128);
        Register(GameNotePrefabContainer.Hold, 128);
        Register(GameNotePrefabContainer.BreakHold, 128);
        Register(GameNotePrefabContainer.Star, 128);
        Register(GameNotePrefabContainer.BreakStar, 128);
        Register(GameNotePrefabContainer.Break, 128);
        Register(GameNotePrefabContainer.TouchTapB, 128);
        Register(GameNotePrefabContainer.TouchHoldC, 144);
        Register(GameNotePrefabContainer.TouchTapC, 16);
        Register(GameNotePrefabContainer.Slide, 48);
        Register(GameNotePrefabContainer.SlideFan, 8);
        Register(GameNotePrefabContainer.SlideJudge, 32);
        Register(GameNotePrefabContainer.Guide, 256);
        Register(GameNotePrefabContainer.BarGuide, 24);
        Register(GameNotePrefabContainer.Arrow, 1280);
        Register(GameNotePrefabContainer.BreakArrow, 1280);

        // Particle prefabs instantiated 41x7=287 times inside TouchEffect.SetUpParticle.
        if (GameParticleContainer.TouchEffect == null) GameParticleContainer.Initialize();
        Register(GameParticleContainer.TouchEffect, 84);
        Register(GameParticleContainer.CenterEffect, 84);
        if (GameParticleContainer.TapEffect != null && GameParticleContainer.TapEffect.Length > 0)
            Register(GameParticleContainer.TapEffect[0], 84);
        if (GameParticleContainer.TapExEffect != null && GameParticleContainer.TapExEffect.Length > 0)
            Register(GameParticleContainer.TapExEffect[0], 84);
        if (GameParticleContainer.BreakEffect != null && GameParticleContainer.BreakEffect.Length > 0)
            Register(GameParticleContainer.BreakEffect[0], 84);
        if (GameParticleContainer.HoldEffect != null && GameParticleContainer.HoldEffect.Length > 0)
            Register(GameParticleContainer.HoldEffect[0], 84);
        if (GameParticleContainer.HoldReleaseEffect != null && GameParticleContainer.HoldReleaseEffect.Length > 0)
            Register(GameParticleContainer.HoldReleaseEffect[0], 84);

        MelonLogger.Msg($"[DualSide] PreparedGamePool armed: {Order.Count} prefabs");
    }

    internal static void StepWarmup()
    {
        if (Order.Count == 0 || _staging == null || Time.unscaledDeltaTime > 0.018f) return;

        long start = Stopwatch.GetTimestamp();
        int made = 0;
        int checkedCount = 0;
        while (checkedCount < Order.Count && made < MaxPoolItemsPerFrame)
        {
            var entry = Order[_cursor++ % Order.Count];
            checkedCount++;
            if (entry.Prefab == null || entry.Ready.Count >= entry.TargetCount) continue;

            // Monitors are heavier; create at most 1 per calm frame and stop immediately after.
            if (entry.IsMonitor && made > 0) break;

            try
            {
                Transform host = entry.IsMonitor ? _canvasStaging.transform : _staging.transform;
                var inst = Object.Instantiate(entry.Prefab, host);
                var go = GetGameObject(inst);
                if (go != null) go.SetActive(false);
                entry.Ready.Enqueue(inst);
                made++;
                if (entry.IsMonitor) break;
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[DualSide] PreparedGamePool warmup failed for {entry.Prefab.name}: {ex.Message}");
                entry.TargetCount = 0;
            }

            if ((Stopwatch.GetTimestamp() - start) * MsPerTick >= PoolFrameBudgetMs) break;
        }
    }

    private static GameObject GetGameObject(Object obj)
    {
        if (obj is GameObject go) return go;
        if (obj is Component c) return c.gameObject;
        return null;
    }

    private static Transform GetTransform(Object obj)
    {
        if (obj is GameObject go) return go.transform;
        if (obj is Component c) return c.transform;
        return null;
    }

    private static bool BeforeCreateMonitor(GameObject prefs, Transform parent, ref GameObject __result)
    {
        if (prefs == null || parent == null || _canvasStaging == null) return true;
        if (!Entries.TryGetValue(prefs.GetInstanceID(), out var entry) || !entry.IsMonitor || entry.Ready.Count == 0)
        {
            if (entry != null && entry.IsMonitor) _monMisses++;
            return true;
        }

        while (entry.Ready.Count > 0)
        {
            if (entry.Ready.Dequeue() is GameObject go && go != null && go.transform.parent == _canvasStaging.transform)
            {
                // For the hidden split seat on ResultMonitor, keep Main and background Canvas disabled before waking root.
                if (DualSide.IsHiddenContainer(parent) && go.GetComponent<ResultMonitor>() is { } rm)
                {
                    if (_resultBgCanvasField?.GetValue(rm) is GameObject bg) bg.SetActive(false);
                    if (_resultMainField?.GetValue(rm) is CanvasGroup main) main.gameObject.SetActive(false);
                }
                go.transform.SetParent(parent, false);
                go.transform.localScale = Vector3.one;
                go.transform.localRotation = Quaternion.identity;
                go.transform.localPosition = Vector3.zero;
                go.SetActive(true);
                _monHits++;
                __result = go;
                return false;
            }
        }
        _monMisses++;
        return true;
    }

    private static IEnumerable<CodeInstruction> PatchNotePool(IEnumerable<CodeInstruction> original) =>
        ReplaceInstantiate(original, AccessTools.Method(typeof(PreparedGamePool), nameof(TakeInactive)));

    private static IEnumerable<CodeInstruction> PatchNoteLauncher(IEnumerable<CodeInstruction> original) =>
        ReplaceInstantiate(original, AccessTools.Method(typeof(PreparedGamePool), nameof(TakeLauncher)));

    private static IEnumerable<CodeInstruction> PatchGameMonitorInit(IEnumerable<CodeInstruction> original) =>
        ReplaceInstantiate(original, AccessTools.Method(typeof(PreparedGamePool), nameof(TakeActive)));

    private static IEnumerable<CodeInstruction> ReplaceInstantiate(IEnumerable<CodeInstruction> original, MethodInfo replacementOpenGeneric)
    {
        foreach (var op in original)
        {
            if (op.opcode == OpCodes.Call && op.operand is MethodInfo call
                && call.DeclaringType == typeof(Object)
                && call.Name == nameof(Object.Instantiate)
                && call.IsGenericMethod)
            {
                var p = call.GetParameters();
                if (p.Length == 2 && p[0].ParameterType == call.ReturnType && p[1].ParameterType == typeof(Transform))
                {
                    op.operand = replacementOpenGeneric.MakeGenericMethod(call.GetGenericArguments());
                }
            }
            yield return op;
        }
    }

    public static T TakeInactive<T>(T original, Transform parent) where T : Object =>
        TakeCore(original, parent, activate: false);

    public static T TakeActive<T>(T original, Transform parent) where T : Object =>
        TakeCore(original, parent, activate: true);

    public static T TakeLauncher<T>(T original, Transform parent) where T : Object
    {
        // JudgeGrade and JudgeTouchGrade are immediately SetActive(false) by GameCtrl.CreateNoteLuncher.
        bool keepInactive = typeof(T) == typeof(JudgeGrade) || typeof(T) == typeof(JudgeTouchGrade);
        return TakeCore(original, parent, activate: !keepInactive);
    }

    private static T TakeCore<T>(T original, Transform parent, bool activate) where T : Object
    {
        if (_staging != null && original != null && parent != null
            && Entries.TryGetValue(original.GetInstanceID(), out var entry) && entry.Ready.Count > 0)
        {
            var srcTr = GetTransform(original);
            while (entry.Ready.Count > 0)
            {
                if (entry.Ready.Dequeue() is T inst && inst != null)
                {
                    var tr = GetTransform(inst);
                    if (tr != null && tr.parent == _staging.transform)
                    {
                        tr.SetParent(parent, false);
                        if (srcTr != null)
                        {
                            tr.localPosition = srcTr.localPosition;
                            tr.localRotation = srcTr.localRotation;
                            tr.localScale = srcTr.localScale;
                        }
                        if (activate)
                        {
                            var go = GetGameObject(inst);
                            if (go != null && !go.activeSelf) go.SetActive(true);
                        }
                        _poolHits++;
                        return inst;
                    }
                }
            }
        }
        _poolMisses++;
        return Object.Instantiate(original, parent);
    }

    internal static void ReportStats()
    {
        if (_poolHits == 0 && _poolMisses == 0 && _monHits == 0 && _monMisses == 0) return;
        MelonLogger.Msg($"[DualSide] PreparedGamePool stats: poolHits={_poolHits} poolMisses={_poolMisses} monHits={_monHits} monMisses={_monMisses}");
    }
}