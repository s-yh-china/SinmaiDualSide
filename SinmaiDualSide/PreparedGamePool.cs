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
    private const double InSongFrameBudgetMs = 0.8;
    private const int MaxPoolItemsPerFrame = 48;
    private const int MaxInSongItemsPerFrame = 4;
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
    private static FieldInfo _tePlayingIdxField, _teParticlesField, _teControllersField;
    private static int _poolHits, _poolMisses, _monHits, _monMisses;

    internal static void Install(HarmonyLib.Harmony h)
    {
        _resultBgCanvasField = AccessTools.Field(typeof(ResultMonitor), "_backgroundCanvasObject");
        _resultMainField = AccessTools.Field(typeof(MonitorBase), "Main");
        _tePlayingIdxField = AccessTools.Field(typeof(TouchEffect), "_playingIndex");
        _teParticlesField = AccessTools.Field(typeof(TouchEffect), "_particleRootObject");
        _teControllersField = AccessTools.Field(typeof(TouchEffect), "_particleControler");

        h.Patch(AccessTools.Method(typeof(GameCtrl), nameof(GameCtrl.CreateNotePool)),
            transpiler: new HarmonyMethod(typeof(PreparedGamePool), nameof(PatchNotePool)));
        h.Patch(AccessTools.Method(typeof(GameCtrl), nameof(GameCtrl.CreateNoteLuncher)),
            transpiler: new HarmonyMethod(typeof(PreparedGamePool), nameof(PatchNoteLauncher)));
        h.Patch(AccessTools.Method(typeof(GameMonitor), nameof(GameMonitor.Initialize), new[] { typeof(int), typeof(bool) }),
            transpiler: new HarmonyMethod(typeof(PreparedGamePool), nameof(PatchGameMonitorInit)));
        h.Patch(AccessTools.Method(typeof(TouchEffect), nameof(TouchEffect.SetUpParticle), new[] { typeof(int) }),
            prefix: new HarmonyMethod(typeof(PreparedGamePool), nameof(FastSetUpParticle)),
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

        // Skip redundant particle/judge PreLoad() replay once shaders/textures are resident on GPU.
        var skipPreload = new HarmonyMethod(typeof(PreparedGamePool), nameof(SkipRedundantPreLoad));
        foreach (var t in new[] { typeof(TouchEffect), typeof(JudgeGrade), typeof(JudgeTouchGrade), typeof(SlideJudge) })
        {
            var m = AccessTools.Method(t, "PreLoad", Type.EmptyTypes);
            if (m != null) h.Patch(m, prefix: skipPreload);
        }

        // Skip redundant UI/character instantiation on the hidden inactive ResultMonitor while split.
        var skipInactive = new HarmonyMethod(typeof(PreparedGamePool), nameof(SkipInactiveResultMonitor));
        foreach (string name in new[] { "InitRivalScore", "SetRivalScore", "SetStartData" })
        {
            var m = AccessTools.Method(typeof(ResultMonitor), name);
            if (m != null) h.Patch(m, prefix: skipInactive);
        }
    }

    private static bool SkipRedundantPreLoad() => !(DualSide.Seeded && _spritesPreloaded);

    // Once shaders/textures are GPU-resident, mount pooled particles inactive without triggering 41x7 synchronous Play() calls.
    private static bool FastSetUpParticle(TouchEffect __instance, int monitorIndex)
    {
        if (!DualSide.Seeded || !_spritesPreloaded || _teParticlesField == null || _teControllersField == null) return true;
        if (_teParticlesField.GetValue(__instance) is not GameObject[] roots || roots.Length < 7) return true;
        if (_teControllersField.GetValue(__instance) is not Array ctrls || ctrls.Length < 7) return true;
        var ctrlType = _teControllersField.FieldType.GetElementType();
        if (ctrlType == null) return true;

        var opt = Singleton<GamePlayManager>.Instance.GetGameScore(monitorIndex).UserOption;
        int tap = (int)opt.TapDesign;
        int hold = (int)opt.HoldDesign;
        var parent = __instance.transform;
        _tePlayingIdxField?.SetValue(__instance, -1);

        roots[0] = TakeInactive(GameParticleContainer.TouchEffect, parent);
        roots[1] = TakeInactive(GameParticleContainer.TapEffect[tap], parent);
        roots[2] = TakeInactive(GameParticleContainer.HoldEffect[hold], parent);
        roots[3] = TakeInactive(GameParticleContainer.HoldReleaseEffect[hold], parent);
        roots[4] = TakeInactive(GameParticleContainer.TapExEffect[tap], parent);
        roots[5] = TakeInactive(GameParticleContainer.BreakEffect[tap], parent);
        roots[6] = TakeInactive(GameParticleContainer.CenterEffect, parent);
        for (int i = 0; i < 7; i++)
            ctrls.SetValue(roots[i] != null ? roots[i].GetComponent(ctrlType) : null, i);
        __instance.gameObject.SetActive(false);
        return false;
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
                Register(GameParticleContainer.TapEffect[tap], 126);
            if (GameParticleContainer.TapExEffect != null && tap >= 0 && tap < GameParticleContainer.TapExEffect.Length)
                Register(GameParticleContainer.TapExEffect[tap], 126);
            if (GameParticleContainer.BreakEffect != null && tap >= 0 && tap < GameParticleContainer.BreakEffect.Length)
                Register(GameParticleContainer.BreakEffect[tap], 126);
            if (GameParticleContainer.HoldEffect != null && hold >= 0 && hold < GameParticleContainer.HoldEffect.Length)
                Register(GameParticleContainer.HoldEffect[hold], 126);
            if (GameParticleContainer.HoldReleaseEffect != null && hold >= 0 && hold < GameParticleContainer.HoldReleaseEffect.Length)
                Register(GameParticleContainer.HoldReleaseEffect[hold], 126);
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
                Register(ctrlPrefab, 4, isMonitor: false);
        }
    }

    internal static void RegisterGameNotes()
    {
        if (_gameNotesRegistered) return;
        if (GameNotePrefabContainer.Tap == null) GameNotePrefabContainer.Initialize();
        if (GameNotePrefabContainer.Tap == null) return;
        _gameNotesRegistered = true;
        EnsureStaging();

        // Launcher / judge / effect prefabs (3 songs worth of standby capacity).
        Register(GameNotePrefabContainer.NoteLauncher, 24);
        Register(GameNotePrefabContainer.TouchBLauncher, 24);
        Register(GameNotePrefabContainer.TouchELauncher, 24);
        Register(GameNotePrefabContainer.TouchALauncher, 24);
        Register(GameNotePrefabContainer.TouchDLauncher, 24);
        Register(GameNotePrefabContainer.TouchCLauncher, 3);
        Register(GameNotePrefabContainer.SlideLauncher, 3);
        Register(GameNotePrefabContainer.TouchEffect, 124);
        Register(GameNotePrefabContainer.JudgeGrade, 24);
        Register(GameNotePrefabContainer.TouchJudgeGrade, 100);
        Register(GameNotePrefabContainer.TouchReserve, 100);
        Register(GameNotePrefabContainer.TrackSkip, 3);

        // Note pool prefabs (3 songs worth of standby capacity).
        Register(GameNotePrefabContainer.Tap, 240);
        Register(GameNotePrefabContainer.Hold, 240);
        Register(GameNotePrefabContainer.BreakHold, 240);
        Register(GameNotePrefabContainer.Star, 240);
        Register(GameNotePrefabContainer.BreakStar, 240);
        Register(GameNotePrefabContainer.Break, 240);
        Register(GameNotePrefabContainer.TouchTapB, 240);
        Register(GameNotePrefabContainer.TouchHoldC, 240);
        Register(GameNotePrefabContainer.TouchTapC, 48);
        Register(GameNotePrefabContainer.Slide, 96);
        Register(GameNotePrefabContainer.SlideFan, 24);
        Register(GameNotePrefabContainer.SlideJudge, 72);
        Register(GameNotePrefabContainer.Guide, 384);
        Register(GameNotePrefabContainer.BarGuide, 48);
        Register(GameNotePrefabContainer.Arrow, 1600);
        Register(GameNotePrefabContainer.BreakArrow, 1600);

        // Particle prefabs instantiated 41x7=287 times inside TouchEffect.SetUpParticle.
        if (GameParticleContainer.TouchEffect == null) GameParticleContainer.Initialize();
        Register(GameParticleContainer.TouchEffect, 126);
        Register(GameParticleContainer.CenterEffect, 126);
        if (GameParticleContainer.TapEffect != null && GameParticleContainer.TapEffect.Length > 0)
            Register(GameParticleContainer.TapEffect[0], 126);
        if (GameParticleContainer.TapExEffect != null && GameParticleContainer.TapExEffect.Length > 0)
            Register(GameParticleContainer.TapExEffect[0], 126);
        if (GameParticleContainer.BreakEffect != null && GameParticleContainer.BreakEffect.Length > 0)
            Register(GameParticleContainer.BreakEffect[0], 126);
        if (GameParticleContainer.HoldEffect != null && GameParticleContainer.HoldEffect.Length > 0)
            Register(GameParticleContainer.HoldEffect[0], 126);
        if (GameParticleContainer.HoldReleaseEffect != null && GameParticleContainer.HoldReleaseEffect.Length > 0)
            Register(GameParticleContainer.HoldReleaseEffect[0], 126);

        MelonLogger.Msg($"[DualSide] PreparedGamePool armed: {Order.Count} prefabs");
    }

    internal static void StepWarmup(bool inSong = false)
    {
        float maxDelta = inSong ? 0.0145f : 0.018f;
        if (Order.Count == 0 || _staging == null || Time.unscaledDeltaTime > maxDelta) return;

        double budgetMs = inSong ? InSongFrameBudgetMs : PoolFrameBudgetMs;
        int maxItems = inSong ? MaxInSongItemsPerFrame : MaxPoolItemsPerFrame;
        long start = Stopwatch.GetTimestamp();
        int made = 0;
        int checkedCount = 0;
        while (checkedCount < Order.Count && made < maxItems)
        {
            var entry = Order[_cursor++ % Order.Count];
            checkedCount++;
            if (entry.Prefab == null || entry.Ready.Count >= entry.TargetCount) continue;
            if (inSong && entry.IsMonitor) continue;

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

            if ((Stopwatch.GetTimestamp() - start) * MsPerTick >= budgetMs) break;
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

    private static bool BeforeCreateMonitor(ProcessBase __instance, GameObject prefs, Transform parent, ref GameObject __result)
    {
        if (StagedStart.TryTakePreMonitor(__instance, out var preMon))
        {
            __result = preMon;
            return false;
        }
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
                // Keep Main and background Canvas disabled before waking root on hidden seats or staged ResultMonitor wakes.
                if ((DualSide.IsHiddenContainer(parent) || StagedStart.DeferResultMonitorSubtrees) && go.GetComponent<ResultMonitor>() is { } rm)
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

    public static T TakeActive<T>(T original, Transform parent) where T : Object
    {
        if (typeof(T) == typeof(GameObject) && StagedStart.TryTakePrebuiltGameCtrl(parent, out var preCtrl))
            return (T)(Object)preCtrl;
        return TakeCore(original, parent, activate: true);
    }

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