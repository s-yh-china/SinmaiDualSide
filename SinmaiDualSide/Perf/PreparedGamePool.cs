using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using MAI2.Util;
using Manager;
using MelonLoader;
using Monitor;
using Monitor.Game;
using Process;
using SinmaiDualSide.Core;
using UnityEngine;
using Object = UnityEngine.Object;
using Type = System.Type;

namespace SinmaiDualSide.Perf;

// Pre-instantiates monitor prefabs, note/launcher pools, and player particles on calm frames to keep GameProcess.OnStart flat.
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class PreparedGamePool
{
    private const int MaxPoolItemsPerFrame = 48;
    private const int MaxInSongItemsPerFrame = 4;

    private sealed class Entry
    {
        internal Object Prefab;
        internal int TargetCount;
        internal bool IsMonitor, IsHeavy, UseCanvas;
        internal readonly Queue<Object> Ready = new();
    }

    private static readonly Dictionary<int, Entry> Entries = new();
    private static readonly List<Entry> Order = [];
    private static GameObject _staging, _canvasStaging;
    private static int _cursor, _poolHits, _poolMisses, _monHits, _monMisses;
    private static bool _gameNotesRegistered;
    internal static bool SpritesPreloaded { get; private set; }
    private static FieldInfo _resultBgCanvasField, _resultMainField;
    private static FieldInfo _tePlayingIdxField, _teParticlesField, _teControllersField;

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
        h.Patch(AccessTools.Method(typeof(GameMonitor), nameof(GameMonitor.Initialize), [typeof(int), typeof(bool)]),
            transpiler: new HarmonyMethod(typeof(PreparedGamePool), nameof(PatchInstantiateActive)));
        h.Patch(AccessTools.Method(typeof(GameResultEffectCtrl), nameof(GameResultEffectCtrl.Initialize), [typeof(int)]),
            transpiler: new HarmonyMethod(typeof(PreparedGamePool), nameof(PatchNotePool)));
        h.Patch(AccessTools.Method(typeof(GameAchiveNum), nameof(GameAchiveNum.Initialize), [typeof(int), typeof(int)]),
            transpiler: new HarmonyMethod(typeof(PreparedGamePool), nameof(PatchNotePool)));
        h.Patch(AccessTools.Method(typeof(GamePhotoInfoCtrl), nameof(GamePhotoInfoCtrl.Initialize), Type.EmptyTypes),
            transpiler: new HarmonyMethod(typeof(PreparedGamePool), nameof(PatchNotePool)));
        h.Patch(AccessTools.Method(typeof(ResultMonitor), nameof(ResultMonitor.SetStartData)),
            transpiler: new HarmonyMethod(typeof(PreparedGamePool), nameof(PatchInstantiateActive)));
        h.Patch(AccessTools.Method(typeof(TouchEffect), nameof(TouchEffect.SetUpParticle), [typeof(int)]),
            prefix: new HarmonyMethod(typeof(PreparedGamePool), nameof(FastSetUpParticle)),
            transpiler: new HarmonyMethod(typeof(PreparedGamePool), nameof(PatchInstantiateActive)));
        h.Patch(AccessTools.Method(typeof(ProcessBase), "CreateInstanceAndSetParent", [typeof(GameObject), typeof(Transform)]),
            prefix: new HarmonyMethod(typeof(PreparedGamePool), nameof(BeforeCreateMonitor)));

        var preloaderAwake = AccessTools.Method(typeof(GameSpritePreLoader), "Awake", Type.EmptyTypes);
        if (preloaderAwake != null)
            h.Patch(preloaderAwake, prefix: new HarmonyMethod(typeof(PreparedGamePool), nameof(BeforeSpritePreLoaderAwake)),
                postfix: new HarmonyMethod(typeof(PreparedGamePool), nameof(AfterSpritePreLoaderAwake)));

        var skipPreload = new HarmonyMethod(typeof(PreparedGamePool), nameof(SkipRedundantPreLoad));
        foreach (var t in new[] { typeof(TouchEffect), typeof(JudgeGrade), typeof(JudgeTouchGrade), typeof(SlideJudge) })
        {
            var m = AccessTools.Method(t, "PreLoad", Type.EmptyTypes);
            if (m != null) h.Patch(m, prefix: skipPreload);
        }
    }

    private static bool SkipRedundantPreLoad() => !(DualSideRuntime.Seeded && SpritesPreloaded);

    private static bool FastSetUpParticle(TouchEffect __instance, int monitorIndex)
    {
        if (!DualSideRuntime.Seeded || !SpritesPreloaded || _teParticlesField == null || _teControllersField == null) return true;
        if (_teParticlesField.GetValue(__instance) is not GameObject[] roots || roots.Length < 7) return true;
        if (_teControllersField.GetValue(__instance) is not Array ctrls || ctrls.Length < 7) return true;
        var ctrlType = _teControllersField.FieldType.GetElementType();
        if (ctrlType == null) return true;

        var opt = Singleton<GamePlayManager>.Instance.GetGameScore(monitorIndex).UserOption;
        int tap = (int)opt.TapDesign, hold = (int)opt.HoldDesign;
        var parent = __instance.transform;
        _tePlayingIdxField?.SetValue(__instance, -1);

        roots[0] = TakeInactive(GameParticleContainer.TouchEffect, parent);
        roots[1] = TakeInactive(GameParticleContainer.TapEffect[tap], parent);
        roots[2] = TakeInactive(GameParticleContainer.HoldEffect[hold], parent);
        roots[3] = TakeInactive(GameParticleContainer.HoldReleaseEffect[hold], parent);
        roots[4] = TakeInactive(GameParticleContainer.TapExEffect[tap], parent);
        roots[5] = TakeInactive(GameParticleContainer.BreakEffect[tap], parent);
        roots[6] = TakeInactive(GameParticleContainer.CenterEffect, parent);
        for (var i = 0; i < 7; i++)
            ctrls.SetValue(roots[i] != null ? roots[i].GetComponent(ctrlType) : null, i);
        __instance.gameObject.SetActive(false);
        return false;
    }

    private static bool BeforeSpritePreLoaderAwake(GameSpritePreLoader __instance)
    {
        if (!SpritesPreloaded) return true;
        __instance.gameObject.SetActive(false);
        return false;
    }

    private static void AfterSpritePreLoaderAwake()
    {
        if (SpritesPreloaded) return;
        SpritesPreloaded = true;
        foreach (var dir in new[] { "Process/Game/Sprites", "Textures/hy", "Textures/me" })
            foreach (var tex in Resources.LoadAll<Texture2D>(dir))
                if (tex != null) tex.hideFlags |= HideFlags.DontUnloadUnusedAsset;
    }

    internal static void WarmPlayerAssets()
    {
        if (GameParticleContainer.TouchEffect == null) GameParticleContainer.Initialize();
        EnsureStaging();
        var assetMgr = AssetManager.Instance();
        for (var p = 0; p < 2; p++)
        {
            var u = Singleton<UserDataManager>.Instance.GetUserData(p);
            if (u is not { IsEntry: true }) continue;
            int tap = (int)u.Option.TapDesign, hold = (int)u.Option.HoldDesign;
            if (GameParticleContainer.TapEffect != null && tap >= 0 && tap < GameParticleContainer.TapEffect.Length) Register(GameParticleContainer.TapEffect[tap], 126);
            if (GameParticleContainer.TapExEffect != null && tap >= 0 && tap < GameParticleContainer.TapExEffect.Length) Register(GameParticleContainer.TapExEffect[tap], 126);
            if (GameParticleContainer.BreakEffect != null && tap >= 0 && tap < GameParticleContainer.BreakEffect.Length) Register(GameParticleContainer.BreakEffect[tap], 126);
            if (GameParticleContainer.HoldEffect != null && hold >= 0 && hold < GameParticleContainer.HoldEffect.Length) Register(GameParticleContainer.HoldEffect[hold], 126);
            if (GameParticleContainer.HoldReleaseEffect != null && hold >= 0 && hold < GameParticleContainer.HoldReleaseEffect.Length) Register(GameParticleContainer.HoldReleaseEffect[hold], 126);

            if (assetMgr != null)
            {
                var partner = Singleton<DataManager>.Instance.GetPartner(u.Detail.EquipPartnerID);
                if (partner != null)
                {
                    var navi = assetMgr.GetNaviCharaPrefab(partner.naviChara.id)?.GetComponent<NavigationCharacter>();
                    if (navi != null) Register(navi, 3, isHeavy: true, useCanvas: true);
                }
            }
        }
    }

    internal static void RegisterResultAnimator(Animator prefab)
    {
        if (prefab == null) return;
        EnsureStaging();
        Register(prefab, 2, isHeavy: true, useCanvas: true);
    }

    private static void EnsureStaging()
    {
        if (_staging == null)
        {
            _staging = new GameObject("SinmaiDualSide.GamePoolStaging")
            {
                transform = { position = new Vector3(100000f, 100000f, 0f), localScale = Vector3.zero }
            };
            Object.DontDestroyOnLoad(_staging);
        }
        if (_canvasStaging == null)
        {
            _canvasStaging = new GameObject("SinmaiDualSide.MonitorStaging", typeof(Canvas))
            {
                transform = { position = new Vector3(100000f, 100000f, 0f), localScale = Vector3.zero }
            };
            _canvasStaging.GetComponent<Canvas>().enabled = false;
            Object.DontDestroyOnLoad(_canvasStaging);
        }
    }

    private static void Register(Object prefab, int targetCount, bool isMonitor = false, bool isHeavy = false, bool useCanvas = false)
    {
        if (prefab == null || targetCount <= 0) return;
        var id = prefab.GetInstanceID();
        if (Entries.TryGetValue(id, out var existing))
        {
            if (targetCount > existing.TargetCount) existing.TargetCount = targetCount;
            existing.IsHeavy |= isHeavy || isMonitor;
            existing.UseCanvas |= useCanvas || isMonitor;
            return;
        }
        var entry = new Entry { Prefab = prefab, TargetCount = targetCount, IsMonitor = isMonitor, IsHeavy = isHeavy || isMonitor, UseCanvas = useCanvas || isMonitor };
        Entries[id] = entry;
        Order.Add(entry);
    }

    internal static void RegisterMonitorPrefab(GameObject prefab, int count)
    {
        if (prefab == null) return;
        EnsureStaging();
        Register(prefab, count, isMonitor: true, isHeavy: true, useCanvas: true);

        var gm = prefab.GetComponent<GameMonitor>();
        if (gm == null) return;
        if (AccessTools.Field(typeof(GameMonitor), "GameContrullerPrefub")?.GetValue(gm) is GameObject ctrlPrefab)
            Register(ctrlPrefab, 4, isHeavy: true);

        var resultCtrl = prefab.GetComponentInChildren<GameResultEffectCtrl>(true);
        if (resultCtrl != null)
        {
            foreach (var fieldName in new[] { "_fullComboPrefub", "_allPerfectPrefub", "_fullSyncPrefub", "_fullsyncDxPrefub", "_challengeClearPrefub" })
                if (AccessTools.Field(typeof(GameResultEffectCtrl), fieldName)?.GetValue(resultCtrl) is GameObject fxPrefab)
                    Register(fxPrefab, 3, isHeavy: true, useCanvas: true);
        }
        var achiveNum = prefab.GetComponentInChildren<GameAchiveNum>(true);
        if (achiveNum != null && AccessTools.Field(typeof(GameAchiveNum), "_courseLifeObj")?.GetValue(achiveNum) is GameObject lifePrefab)
            Register(lifePrefab, 3, isHeavy: true, useCanvas: true);
        var photoCtrl = prefab.GetComponentInChildren<GamePhotoInfoCtrl>(true);
        if (photoCtrl != null && AccessTools.Field(typeof(GamePhotoInfoCtrl), "PhotoKumaPrefab")?.GetValue(photoCtrl) is GameObject kumaPrefab)
            Register(kumaPrefab, 3, isHeavy: true, useCanvas: true);
    }

    internal static void RegisterGameNotes()
    {
        if (_gameNotesRegistered) return;
        if (GameNotePrefabContainer.Tap == null) GameNotePrefabContainer.Initialize();
        if (GameNotePrefabContainer.Tap == null) return;
        _gameNotesRegistered = true;
        EnsureStaging();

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

        if (GameParticleContainer.TouchEffect == null) GameParticleContainer.Initialize();
        Register(GameParticleContainer.TouchEffect, 126);
        Register(GameParticleContainer.CenterEffect, 126);
        if (GameParticleContainer.TapEffect is { Length: > 0 }) Register(GameParticleContainer.TapEffect[0], 126);
        if (GameParticleContainer.TapExEffect is { Length: > 0 }) Register(GameParticleContainer.TapExEffect[0], 126);
        if (GameParticleContainer.BreakEffect is { Length: > 0 }) Register(GameParticleContainer.BreakEffect[0], 126);
        if (GameParticleContainer.HoldEffect is { Length: > 0 }) Register(GameParticleContainer.HoldEffect[0], 126);
        if (GameParticleContainer.HoldReleaseEffect is { Length: > 0 }) Register(GameParticleContainer.HoldReleaseEffect[0], 126);

        MelonLogger.Msg($"[DualSide] PreparedGamePool armed: {Order.Count} prefabs");
    }

    internal static void StepWarmup(bool inSong = false)
    {
        if (Order.Count == 0 || _staging == null || !FrameBudget.CanRunBackground()) return;

        var made = 0;
        if (!inSong)
        {
            // Fill one heavy monitor/effect entry first so a cursor parked on light notes never starves IsHeavy pools.
            for (var i = 0; i < Order.Count; i++)
            {
                var heavy = Order[i];
                if (heavy.Prefab == null || !heavy.IsHeavy || heavy.Ready.Count >= heavy.TargetCount) continue;
                if (!FrameBudget.TryConsumeHeavyOp()) break;
                if (TryInstantiateEntry(heavy)) { made++; break; }
            }
        }

        var maxItems = inSong ? MaxInSongItemsPerFrame : MaxPoolItemsPerFrame;
        var checkedCount = 0;
        while (checkedCount < Order.Count && made < maxItems && FrameBudget.HasCpuBudget())
        {
            var entry = Order[_cursor++ % Order.Count];
            checkedCount++;
            if (entry.Prefab == null || entry.Ready.Count >= entry.TargetCount) continue;
            if (entry.IsHeavy)
            {
                if (inSong || made > 0 || !FrameBudget.TryConsumeHeavyOp()) continue;
                if (TryInstantiateEntry(entry)) break;
                continue;
            }
            if (TryInstantiateEntry(entry)) made++;
        }
    }

    private static bool TryInstantiateEntry(Entry entry)
    {
        try
        {
            var host = entry.UseCanvas ? _canvasStaging.transform : _staging.transform;
            var inst = Object.Instantiate(entry.Prefab, host);
            var go = GetGameObject(inst);
            if (go != null) go.SetActive(false);
            entry.Ready.Enqueue(inst);
            return true;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[DualSide] PreparedGamePool warmup failed for {entry.Prefab.name}: {ex.Message}");
            entry.TargetCount = 0;
            return false;
        }
    }

    private static GameObject GetGameObject(Object obj) => obj as GameObject ?? (obj as Component)?.gameObject;
    private static Transform GetTransform(Object obj) => obj is GameObject go ? go.transform : (obj as Component)?.transform;

    // Direct monitor checkout used by StagedStart (bypasses ProcessBase.CreateInstanceAndSetParent hook to avoid re-entrancy).
    internal static GameObject TakeMonitor(GameObject prefs, Transform parent)
    {
        if (prefs == null) return null;
        if (TryDequeueMonitor(prefs, parent, out var pooled)) return pooled;
        var created = Object.Instantiate(prefs, parent);
        created.transform.localScale = Vector3.one;
        created.transform.localRotation = Quaternion.identity;
        created.transform.localPosition = Vector3.zero;
        return created;
    }

    private static bool TryDequeueMonitor(GameObject prefs, Transform parent, out GameObject monitor)
    {
        monitor = null;
        if (prefs == null || parent == null || _canvasStaging == null) return false;
        if (!Entries.TryGetValue(prefs.GetInstanceID(), out var entry) || !entry.IsMonitor) return false;

        while (entry.Ready.Count > 0)
        {
            if (entry.Ready.Dequeue() is GameObject go && go != null && go.transform.parent == _canvasStaging.transform)
            {
                if ((DualSideRuntime.IsHiddenContainer(parent) || StagedStart.DeferResultMonitorSubtrees) && go.GetComponent<ResultMonitor>() is { } rm)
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
                monitor = go;
                return true;
            }
        }
        _monMisses++;
        return false;
    }

    private static bool BeforeCreateMonitor(ProcessBase __instance, GameObject prefs, Transform parent, ref GameObject __result)
    {
        if (StagedStart.TryTakePreMonitor(__instance, out var preMon)) { __result = preMon; return false; }
        if (TryDequeueMonitor(prefs, parent, out var pooled)) { __result = pooled; return false; }
        return true;
    }

    private static IEnumerable<CodeInstruction> PatchNotePool(IEnumerable<CodeInstruction> original) =>
        ReplaceInstantiate(original, AccessTools.Method(typeof(PreparedGamePool), nameof(TakeInactive)));
    private static IEnumerable<CodeInstruction> PatchNoteLauncher(IEnumerable<CodeInstruction> original) =>
        ReplaceInstantiate(original, AccessTools.Method(typeof(PreparedGamePool), nameof(TakeLauncher)));
    private static IEnumerable<CodeInstruction> PatchInstantiateActive(IEnumerable<CodeInstruction> original) =>
        ReplaceInstantiate(original, AccessTools.Method(typeof(PreparedGamePool), nameof(TakeActive)));

    private static IEnumerable<CodeInstruction> ReplaceInstantiate(IEnumerable<CodeInstruction> original, MethodInfo replacementOpenGeneric)
    {
        foreach (var op in original)
        {
            if (op.opcode == OpCodes.Call && op.operand is MethodInfo call
                && call.DeclaringType == typeof(Object) && call.Name == nameof(Object.Instantiate) && call.IsGenericMethod)
            {
                var p = call.GetParameters();
                if (p.Length == 2 && p[0].ParameterType == call.ReturnType && p[1].ParameterType == typeof(Transform))
                    op.operand = replacementOpenGeneric.MakeGenericMethod(call.GetGenericArguments());
            }
            yield return op;
        }
    }

    public static T TakeInactive<T>(T original, Transform parent) where T : Object => TakeCore(original, parent, activate: false);

    public static T TakeActive<T>(T original, Transform parent) where T : Object
    {
        if (typeof(T) == typeof(GameObject) && StagedStart.TryTakePrebuiltGameCtrl(parent, out var preCtrl))
            return (T)(Object)preCtrl;
        return TakeCore(original, parent, activate: true);
    }

    public static T TakeLauncher<T>(T original, Transform parent) where T : Object
    {
        var keepInactive = typeof(T) == typeof(JudgeGrade) || typeof(T) == typeof(JudgeTouchGrade);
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
                    if (tr != null && (tr.parent == _staging.transform || _canvasStaging != null && tr.parent == _canvasStaging.transform))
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