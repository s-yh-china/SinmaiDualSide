using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using AMDaemon;
using HarmonyLib;
using MAI2.Util;
using Main;
using Manager;
using MelonLoader;
using Monitor.Common;
using Net;
using Net.Packet;
using Net.Packet.Helper;
using Process;
using SinmaiDualSide.Audio;
using SinmaiDualSide.Diagnostics;
using SinmaiDualSide.Perf;
using UnityEngine;
using UnityEngine.Playables;
using UnityEngine.Scripting;
using Credit = Manager.Credit;
using Object = UnityEngine.Object;
using Stopwatch = System.Diagnostics.Stopwatch;
using Type = System.Type;

namespace SinmaiDualSide.Core;

// Runs a second ProcessManager for 2P on the same frame when players part, swapping per-side state between turns.
internal static class DualSideRuntime
{
    private const int MaxRestarts = 3;
    private const long HeldGarbageLimit = 1500L << 20;
    private const long IdleGcThreshold = 400L << 20;
    private static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;

    internal static bool Enabled { get; private set; }
    internal static bool Seeded { get; private set; }
    internal static int Current { get; private set; } = -1;

    private static SideState _state;
    private static ProcessDataContainer _boxA, _boxB;
    private static ProcessManager _flowB;
    private static Transform _left, _right, _hiddenA, _hiddenB, _cover;
    private static FadeProcess _partFade;
    private static int _restarts;
    private static bool _failed;
    private static bool _warmingStarted;
    private static bool _ranBFirst;
    private static bool _checkingCameraError;
    private static long _frameStartTicks;
    private static int _lifeB;
    private static int _readerOwner = -1;

    private static readonly List<Object> WarmAssets = new();
    private static readonly Dictionary<object, int> Timelines = new();
    private static readonly bool[] _noGc = new bool[2];
    private static long _heapAfter;
    private static bool _pendingCleanup;
    private static float _lastCleanupAt = -10f;

    private static AccessTools.FieldRef<long> _freedomTime;
    private static Action<bool> _setFreedomCountDown;
    private static FieldInfo _fadeCounterField, _fadeStateField;

    internal static void Install(HarmonyLib.Harmony h)
    {
        HarmonyMethod Hook(string name) => new(typeof(DualSideRuntime), name);
        MethodInfo Of(Type type, string name, Type[] args = null) =>
            AccessTools.Method(type, name, args) ?? throw new MissingMethodException(type.Name, name);

        _freedomTime = AccessTools.StaticFieldRefAccess<long>(AccessTools.Field(typeof(GameManager), "_freedomTime"));
        _setFreedomCountDown = (Action<bool>)Delegate.CreateDelegate(typeof(Action<bool>), AccessTools.PropertySetter(typeof(GameManager), "IsFreedomCountDown"));
        _fadeCounterField = AccessTools.Field(typeof(FadeProcess), "_counter");
        _fadeStateField = AccessTools.Field(typeof(FadeProcess), "state");

        SidePhaseTracker.Install(h);
        StallProbe.Install(h);
        SideInput.Install(h);
        SideSound.Install(h);
        AsyncCueSheet.Install(h);
        SongListCache.Install(h);
        ResourceCache.Install(h);
        PreparedCards.Install(h);
        PreparedGamePool.Install(h);
        StagedStart.Install(h);
        DeferredDestroy.Install(h);
        MusicClock.Install(h);
        SideChoice.Install(h);
        FreedomForTwo.Install(h);

        h.Patch(Of(typeof(GameMainObject), "Start"), postfix: Hook(nameof(ShowBoth)));
        h.Patch(Of(typeof(WarningProcess), "EndWarning"), prefix: Hook(nameof(Seed)));
        h.Patch(Of(typeof(ProcessManager), nameof(ProcessManager.OnGotoTestMode)), prefix: Hook(nameof(FoldWith)));
        h.Patch(Of(typeof(ProcessManager), nameof(ProcessManager.OnGotoErrorMode)), prefix: Hook(nameof(FoldWith)));
        h.Patch(Of(typeof(GameMain), nameof(GameMain.OnApplicationQuit)), prefix: Hook(nameof(OnQuit)));

        foreach (string step in new[] { nameof(ProcessManager.Update), nameof(ProcessManager.LateUpdate) })
            h.Patch(Of(typeof(ProcessManager), step), prefix: Hook(nameof(TurnBegins)), finalizer: Hook(step == nameof(ProcessManager.Update) ? nameof(UpdateEnds) : nameof(LateUpdateEnds)));
        h.Patch(Of(typeof(MonoBehaviour), nameof(MonoBehaviour.StartCoroutine), new[] { typeof(IEnumerator) }), prefix: Hook(nameof(Coroutine)));
        h.Patch(Of(typeof(PacketHelper), nameof(PacketHelper.StartPacket)), postfix: Hook(nameof(PacketStarted)));
        h.Patch(Of(typeof(PacketComponent), "Update"), prefix: Hook(nameof(TaggedBegins)), finalizer: Hook(nameof(TurnEnds)));
        h.Patch(Of(typeof(ShopPartnerGetWindow), "Update"), prefix: Hook(nameof(PlacedBegins)), finalizer: Hook(nameof(TurnEnds)));
        foreach (string cue in new[] { "Bgm", "Jingle", "Se", "SeLoop", "Voice" })
        {
            var type = AccessTools.TypeByName("Process.TimelineSound." + cue + "PlayableBehaviour") ?? throw new TypeLoadException(cue);
            foreach (string step in new[] { "OnBehaviourPlay", "OnBehaviourPause", "PrepareFrame", "OnGraphStop" })
            {
                var method = AccessTools.DeclaredMethod(type, step);
                if (method != null) h.Patch(method, prefix: Hook(nameof(TimelineBegins)), finalizer: Hook(nameof(TurnEnds)));
            }
        }

        h.Patch(Of(typeof(AmManager), "Execute_Run"), postfix: Hook(nameof(ServeB)), transpiler: Hook(nameof(AnyWidth)));
        h.Patch(Of(typeof(Credit), "CheckUpdate"), prefix: Hook(nameof(CreditBefore)), postfix: Hook(nameof(CreditAfter)));
        h.Patch(Of(typeof(Credit), "OnCoinInHook"), postfix: Hook(nameof(CoinForB)));
        h.Patch(Of(typeof(GameManager), nameof(GameManager.UpdateGameTimer)), postfix: Hook(nameof(FreedomClockB)));

        h.Patch(Of(typeof(AimeReaderManager), nameof(AimeReaderManager.EnableRead)),
            prefix: Hook(nameof(BeforeReaderEnableRead)), transpiler: Hook(nameof(OwnReader)));
        h.Patch(Of(typeof(AimeReaderManager), nameof(AimeReaderManager.Execute)),
            prefix: Hook(nameof(BeforeReaderExecute)), transpiler: Hook(nameof(OwnReader)));

        foreach (string name in new[] { "OnStart", "OnRelease", "ForceGC" })
            h.Patch(Of(typeof(GameProcess), name), transpiler: Hook(nameof(PoliteCollection)));
        foreach (var type in new[] { typeof(AdvertiseProcess), typeof(EntryProcess), typeof(CollectionProcess), typeof(PlInformationProcess), typeof(TutorialProcess) })
            h.Patch(Of(type, "OnStart", Type.EmptyTypes), transpiler: Hook(nameof(PoliteCollection)));
        h.Patch(Of(typeof(MAI2System.SystemConfig), "unloadUnusedAndGC", Type.EmptyTypes),
            prefix: Hook(nameof(BeforeUnloadUnusedAndGC)), postfix: Hook(nameof(AfterUnloadUnusedAndGC)));

        h.Patch(Of(typeof(Monitor.CommonMonitor), nameof(Monitor.CommonMonitor.RequestAppealFrame)),
            prefix: Hook(nameof(SuppressAppealWhileBothActive)));
        h.Patch(Of(typeof(FadeProcess), "OnLateUpdate", Type.EmptyTypes), prefix: Hook(nameof(HoldPartFadeUntilBReady)));
        var customMatRemoveAll = AccessTools.Method(AccessTools.TypeByName("CustomMaterial"), "RemoveAll", Type.EmptyTypes);
        if (customMatRemoveAll != null)
            h.Patch(customMatRemoveAll, prefix: Hook(nameof(SkipWhileSplit)));

        var camAvail = AccessTools.PropertyGetter(typeof(CameraManager), nameof(CameraManager.IsAvailableCamera));
        if (camAvail != null)
            h.Patch(camAvail, prefix: Hook(nameof(DisablePhotoCameraWhileSplit)));
        var camErr = AccessTools.PropertyGetter(typeof(CameraManager), nameof(CameraManager.ErrorNo));
        if (camErr != null)
            h.Patch(camErr, prefix: Hook(nameof(BeginCameraErrorCheck)), finalizer: Hook(nameof(EndCameraErrorCheck)));
        var playPhoto = AccessTools.Method(typeof(Monitor.GameMonitor), nameof(Monitor.GameMonitor.PlayPhoto), Type.EmptyTypes);
        if (playPhoto != null)
            h.Patch(playPhoto, prefix: Hook(nameof(SkipWhileSplit)));

        Enabled = true;
        MelonLogger.Msg("[DualSide] Ready");
    }

    internal static bool InSong(int side) => SidePhaseTracker.PhaseOf(side) == SidePhase.Game && _noGc[side];
    internal static bool IsHiddenContainer(Transform t) => t != null && (t == _hiddenA || t == _hiddenB);

    private static bool SkipWhileSplit() => !Seeded;
    private static void BeginCameraErrorCheck() => _checkingCameraError = true;
    private static void EndCameraErrorCheck() => _checkingCameraError = false;

    private static bool DisablePhotoCameraWhileSplit(ref bool __result)
    {
        if (!Seeded || _checkingCameraError) return true;
        __result = false;
        return false;
    }

    // Holds 1P's split curtain from fading in until 2P's staged MusicSelectProcess finishes building behind it.
    private static void HoldPartFadeUntilBReady(FadeProcess __instance)
    {
        if (_partFade == null || !ReferenceEquals(__instance, _partFade)) return;
        if (!Seeded || _flowB == null || !StagedStart.HasActiveJob(_flowB))
        {
            if (_fadeStateField != null && Convert.ToInt32(_fadeStateField.GetValue(__instance)) == 3) _partFade = null;
            return;
        }
        if (_fadeStateField != null && Convert.ToInt32(_fadeStateField.GetValue(__instance)) == 2)
            _fadeCounterField?.SetValue(__instance, 0);
    }

    private static void SuppressAppealWhileBothActive(ref DB.OptionAppealID appealId)
    {
        if (!Seeded || Current is not (0 or 1)) return;
        var other = SidePhaseTracker.PhaseOf(1 - Current);
        if (other != SidePhase.Attract && other != SidePhase.Boot)
            appealId = DB.OptionAppealID.OFF;
    }

    private static void ShowBoth()
    {
        if (Camera.main == null) return;
        int w = Screen.width, h = Screen.height;
        if (w <= 0 || h <= 0) return;
        Camera.main.orthographicSize = Mathf.Max(Camera.main.orthographicSize, 1080f * h / w);
    }

    private static IEnumerator WarmScreensRoutine()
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
        foreach (string path in prefabs)
        {
            while (InSong(0) || InSong(1)) yield return null;
            var req = Resources.LoadAsync<GameObject>(path);
            if (req == null) continue;
            while (!req.isDone) yield return null;
            if (req.asset != null)
            {
                req.asset.hideFlags |= HideFlags.DontUnloadUnusedAsset;
                WarmAssets.Add(req.asset);
                if (req.asset is GameObject go)
                {
                    if (path.EndsWith("MusicSelectProcess", StringComparison.Ordinal)) musicSelectPrefab = go;
                    PreparedGamePool.RegisterMonitorPrefab(go, 4);
                }
            }
            yield return null;
        }
        foreach (string sheet in new[] { "Process/MusicSelect/Sprites/Option", "Process/MusicSelect/Sprites/Sort" })
        {
            while (InSong(0) || InSong(1)) yield return null;
            var sprites = Resources.LoadAll<Sprite>(sheet);
            if (sprites != null)
            {
                foreach (var sp in sprites)
                {
                    if (sp == null) continue;
                    sp.hideFlags |= HideFlags.DontUnloadUnusedAsset;
                    WarmAssets.Add(sp);
                }
            }
            yield return null;
        }
        if (musicSelectPrefab != null) PreparedCards.BeginDualPool(musicSelectPrefab);
        PreparedGamePool.RegisterGameNotes();
        ResourceCache.WarmCommonResultAssets();
        MelonLogger.Msg($"[DualSide] Pinned {WarmAssets.Count} UI assets");
    }

    private static IEnumerable<CodeInstruction> AnyWidth(IEnumerable<CodeInstruction> code)
    {
        foreach (var op in code)
        {
            if (op.opcode == OpCodes.Ldc_R4 && (float)op.operand == 2160f) op.operand = 0f;
            yield return op;
        }
    }

    internal static void Report(SidePhase phase)
    {
        if (!Enabled || phase != SidePhase.Game && phase != SidePhase.Result) return;
        for (int player = 0; player < 2; player++)
        {
            if (Seeded ? player != Current : !Singleton<UserDataManager>.Instance.GetUserData(player).IsEntry) continue;
            var score = Singleton<GamePlayManager>.Instance.GetGameScore(player);
            MelonLogger.Msg($"[DualSide] {player + 1}P {phase}{(Seeded ? " (split)" : "")}: song={GameManager.SelectMusicID[player]} level={GameManager.SelectDifficultyID[player]} track={GameManager.MusicTrackNumber}"
                + (phase == SidePhase.Result && score != null ? $" achievement={score.GetAchivement():0.0000}" : ""));
        }
    }

    internal static int Switch(int to)
    {
        int from = Current;
        if (from == to || !Seeded) return from;
        if (from == 1 || to == 1) _state.Trade();
        SideInput.Switch(from, to);
        Current = to;
        return from;
    }

    private static void TurnBegins(ProcessManager __instance, MethodBase __originalMethod, out int __state)
    {
        bool b = ReferenceEquals(__instance, _flowB);
        if (!b && __originalMethod.Name == nameof(ProcessManager.Update))
        {
            _frameStartTicks = Stopwatch.GetTimestamp();
            StallProbe.OnFrameBoundary();
            // When only 2P is playing a song, run 2P before 1P so 1P UI/page work never shifts 2P's NotesManager.UpdateTimer().
            if (Seeded && _flowB != null && InSong(1) && !InSong(0))
            {
                _ranBFirst = true;
                _flowB.Update();
            }
            else
            {
                _ranBFirst = false;
            }
        }
        __state = Switch(b ? 1 : 0);
    }

    private static void TurnEnds(int __state) => Switch(__state);

    private static void UpdateEnds(ProcessManager __instance, int __state)
    {
        Switch(__state);
        if (_boxA == null || ReferenceEquals(__instance, _flowB)) return;
        bool ranBFirst = _ranBFirst;
        _ranBFirst = false;
        if (Seeded)
        {
            Hitches.Frame(Time.unscaledDeltaTime * 1000f);
            if (!ranBFirst) _flowB.Update();
            if (_failed) Restart();
        }
        Choice();
        if (!InSong(0) && !InSong(1))
        {
            if (!StagedStart.HasAnyActiveJob) FlushPendingCleanup();
            DeferredDestroy.StepCleanup();
            PreparedCards.StepDualPool();
            PreparedGamePool.StepWarmup(inSong: false);
        }
        else if ((Stopwatch.GetTimestamp() - _frameStartTicks) * MsPerTick < 4.0)
        {
            // Only top up note/particle pools after both sides finish judging and only on calm frames (<4ms spent).
            PreparedGamePool.StepWarmup(inSong: true);
        }
    }

    private static void Choice()
    {
        try { SideChoice.Frame(_boxA, _boxB); }
        catch (Exception ex) { MelonLogger.Error($"[DualSide] SideChoice error: {ex}"); }
    }

    private static void LateUpdateEnds(ProcessManager __instance, int __state)
    {
        Switch(__state);
        if (!Seeded || ReferenceEquals(__instance, _flowB)) return;
        _flowB.LateUpdate();
        if (_failed) Restart();
    }

    private static class Hitches
    {
        private sealed class Song { internal int Frames, Over25, Over50, Over100; internal string[] At = new string[8]; internal float[] Ms = new float[8]; }
        private static readonly Song[] Playing = new Song[2];

        internal static void Frame(float ms)
        {
            for (int side = 0; side < 2; side++)
            {
                if (!InSong(side)) { if (Playing[side] != null) Report(side); continue; }
                if (Playing[side] == null) { Playing[side] = new Song(); continue; }
                var song = Playing[side];
                song.Frames++;
                if (ms <= 25f) continue;
                song.Over25++;
                if (ms > 50f) song.Over50++;
                if (ms > 100f) song.Over100++;
                int least = 0;
                for (int i = 1; i < song.Ms.Length; i++) if (song.Ms[i] < song.Ms[least]) least = i;
                if (ms > song.Ms[least]) { song.Ms[least] = ms; song.At[least] = SidePhaseTracker.PhaseOf(1 - side) + "@" + song.Frames; }
            }
        }

        private static void Report(int side)
        {
            var song = Playing[side];
            Playing[side] = null;
            Array.Sort(song.Ms, song.At);
            var worst = new List<string>();
            for (int i = song.Ms.Length - 1; i >= 0 && song.Ms[i] > 0; i--) worst.Add($"{song.Ms[i]:0}ms({song.At[i]})");
            MelonLogger.Msg($"[DualSide] {side + 1}P song: frames={song.Frames} over25={song.Over25} over50={song.Over50} over100={song.Over100} worst={string.Join(" ", worst.ToArray())}");
        }
    }

    private sealed class SideRoutine : IEnumerator
    {
        private readonly IEnumerator _work;
        private readonly int _side, _life;
        internal SideRoutine(IEnumerator work, int side, int life) { _work = work; _side = side; _life = life; }

        public bool MoveNext()
        {
            if (_side == 1 && (!Seeded || _life != _lifeB)) return false;
            int was = Switch(_side);
            try { return _work.MoveNext(); }
            finally { Switch(was); }
        }

        public object Current
        {
            get
            {
                object step = _work.Current;
                return step is IEnumerator nested and not SideRoutine ? new SideRoutine(nested, _side, _life) : step;
            }
        }

        public void Reset() => _work.Reset();
    }

    private static void Coroutine(ref IEnumerator routine)
    {
        if (Current >= 0 && routine != null && routine is not SideRoutine) routine = new SideRoutine(routine, Current, _lifeB);
    }

    private sealed class SideTag : MonoBehaviour { internal int Side; }

    private static void PacketStarted(GameObject __result)
    {
        if (Current >= 0 && __result != null) __result.AddComponent<SideTag>().Side = Current;
    }

    private static void TaggedBegins(PacketComponent __instance, out int __state)
    {
        var tag = Seeded ? __instance.GetComponent<SideTag>() : null;
        __state = Switch(tag != null ? tag.Side : Current);
    }

    private static void PlacedBegins(Component __instance, out int __state) => __state = Switch(SideOf(__instance.transform));

    private static void TimelineBegins(object __instance, Playable playable, MethodBase __originalMethod, out int __state)
    {
        __state = Current;
        if (!Seeded) return;
        var director = playable.GetGraph().GetResolver() as Component;
        int side = director != null ? SideOf(director.transform) : -1;
        if (side < 0) Timelines.TryGetValue(__instance, out side);
        else Timelines[__instance] = side;
        if (__originalMethod.Name == "OnGraphStop") Timelines.Remove(__instance);
        Switch(side);
    }

    private static int SideOf(Transform at)
    {
        for (; at != null; at = at.parent)
        {
            if (at == _left || at == _hiddenA) return 0;
            if (at == _right || at == _hiddenB) return 1;
        }
        return Current;
    }

    private static void Seed(ProcessDataContainer ___container)
    {
        if (Seeded || ReferenceEquals(___container, _boxB)) return;
        try
        {
            _state ??= new SideState();
            _boxA = ___container;
            _left = _boxA.LeftMonitor;
            _right = _boxA.RightMonitor;
            _readerOwner = -1;
            SideChoice.Forget();
            SideSound.Split(false);
            AsyncCueSheet.ResetCache();
            FlushPendingCleanup();
            if (!_warmingStarted && _boxA.monoBehaviour != null)
            {
                _warmingStarted = true;
                _boxA.monoBehaviour.StartCoroutine(WarmScreensRoutine());
            }
            MelonLogger.Msg($"[DualSide] Seeded: {_state.Count} per-side slots, {Aime.UnitCount} reader(s)");
        }
        catch (Exception ex) { MelonLogger.Error($"[DualSide] Seed failed: {ex}"); _boxA = null; }
    }

    internal static void Part(FadeProcess fade, Transform curtain)
    {
        bool moved = false;
        try
        {
            _hiddenA = Hidden(_right, "A");
            _hiddenB = Hidden(_left, "B");
            for (int i = _right.childCount - 1; i >= 0; i--)
                if (_right.GetChild(i) != curtain) _right.GetChild(i).SetParent(_hiddenA, false);
            _boxA.RightMonitor = _hiddenA;
            _partFade = fade;
            _cover = curtain;
            _state.HandOver();
            moved = true;
            SideSound.Split(true);
            if (WebCamManager.IsPlaying()) WebCamManager.Stop();
            _readerOwner = -1;
            Seeded = true;
            _restarts = 0;
            PreparedGamePool.WarmPlayerParticles();
            EmptySeat(1);
            Tell(_boxA, ProcessType.CommonProcess, 20000);
            Tell(_boxA, ProcessType.PleaseWaitProcess, 20006);
            Begin(true);
            AsyncCueSheet.ResetCache();
            SongListCache.OnParted();
            MelonLogger.Msg($"[DualSide] Parted at track {GameManager.MusicTrackNumber}");
        }
        catch (Exception ex)
        {
            MelonLogger.Error($"[DualSide] Part failed: {ex}");
            Switch(-1);
            if (moved) _state.HandBack();
            Seeded = false;
            _partFade = null;
            _flowB = null;
            _readerOwner = -1;
            SideSound.Split(false);
            AsyncCueSheet.ResetCache();
            FlushPendingCleanup();
            Join();
        }
    }

    private static void EmptySeat(int seat)
    {
        var user = Singleton<UserDataManager>.Instance.GetUserData(seat);
        user.SetEntry(false);
        user.Initialize();
        Singleton<UserDataManager>.Instance.SetDefault(seat);
        Singleton<NetDataManager>.Instance.GetNetUserData(seat)?.Clear();
    }

    private static void Tell(ProcessDataContainer box, ProcessType to, int what, params object[] args) =>
        box.processManager.SendMessage(new Message(to, (ushort)what, args));

    private static void Begin(bool credit)
    {
        _failed = false;
        _flowB = new ProcessManager(FailedB);
        _boxB = new ProcessDataContainer
        {
            monoBehaviour = _boxA.monoBehaviour, assetManager = _boxA.assetManager, processManager = _flowB,
            LeftMonitor = _hiddenB, RightMonitor = _right,
        };
        int was = Switch(1);
        try
        {
            if (credit) EmptySeat(0);
            else
            {
                Singleton<NetDataManager>.Instance.Initialize();
                GameManager.Initialize();
            }
            var windows = new GenericProcess(_boxB);
            _flowB.AddProcess(windows, 51);
            _flowB.SetMessageManager(windows);
            _flowB.AddProcess(new CommonProcess(_boxB), 10);
            if (!credit) { _flowB.AddProcess(new AdvertiseProcess(_boxB), 49); return; }
            _flowB.AddProcess(new PleaseWaitProcess(_boxB), 50);
            _flowB.Update();
            Tell(_boxB, ProcessType.CommonProcess, 30001);
            Tell(_boxB, ProcessType.CommonProcess, 60001);
            Tell(_boxB, ProcessType.CommonProcess, 50000);
            Tell(_boxB, ProcessType.CommonProcess, 50002, Monitor.CommonMonitor.SkyDaylight.MorningNow);
            HideBootOverlays();
            _flowB.AddProcess(new MusicSelectProcess(_boxB), 20);
        }
        finally { Switch(was); }
    }

    // Begin(true) runs in FadeProcess.OnLateUpdate after Unity's Animator pass, so snap Out-state notices before render.
    private static void HideBootOverlays()
    {
        if (_right == null) return;
        foreach (var ctrl in _right.GetComponentsInChildren<OperationInformationController>(true))
            SnapAnimators(ctrl.transform);
        foreach (var ctrl in _right.GetComponentsInChildren<MaintenanceInformationController>(true))
            SnapAnimators(ctrl.transform);
        if (_cover != null) _cover.SetAsLastSibling();
    }

    private static void SnapAnimators(Transform root)
    {
        foreach (var anim in root.GetComponentsInChildren<Animator>(true))
            if (anim != null && anim.isActiveAndEnabled) anim.Update(0f);
    }

    private static Transform Hidden(Transform real, string side)
    {
        var spot = new GameObject("SinmaiDualSide.Unseen" + side) { layer = real.gameObject.layer }.transform;
        spot.SetParent(real.parent, false);
        spot.localPosition = real.localPosition;
        spot.localRotation = real.localRotation;
        spot.localScale = Vector3.zero;
        return spot;
    }

    private static void FailedB(Exception ex)
    {
        MelonLogger.Error($"[DualSide] Side B stopped: {ex}");
        _failed = true;
    }

    private static void Restart()
    {
        _failed = false;
        SideChoice.Forget();
        CloseB(true);
        if (++_restarts > MaxRestarts) { MelonLogger.Warning("[DualSide] Side B stays off until restart"); _flowB = new ProcessManager(FailedB); return; }
        Begin(false);
        MelonLogger.Msg($"[DualSide] Side B back on title ({_restarts}/{MaxRestarts})");
    }

    private static void CloseB(bool logout)
    {
        int was = Switch(1);
        try
        {
            if (logout) NetPacketUtil.ForcedUserLogout();
            _state.ReaderB.EnableRead(false);
            _state.ReaderB.Execute();
            _flowB.OnApplicationQuit();
            SoundManager.StopAll();
        }
        catch (Exception ex) { MelonLogger.Warning($"[DualSide] CloseB error: {ex}"); }
        finally
        {
            if (_readerOwner == 1) _readerOwner = -1;
            SidePhaseTracker.ResetSide(1);
            _noGc[1] = false;
            _lifeB++;
            Switch(was);
        }
        for (int i = _right.childCount - 1; i >= 0; i--) if (_right.GetChild(i) != _cover) Object.Destroy(_right.GetChild(i).gameObject);
        for (int i = _hiddenB.childCount - 1; i >= 0; i--) Object.Destroy(_hiddenB.GetChild(i).gameObject);
    }

    private static void FoldWith(ProcessManager __instance)
    {
        if (_boxA == null || !ReferenceEquals(__instance, _boxA.processManager)) return;
        SideChoice.Forget();
        Fold();
    }

    internal static void Unite() => Fold();

    internal static void Rejoin()
    {
        Fold(true);
        Tell(_boxA, ProcessType.CommonProcess, 20000);
        Tell(_boxA, ProcessType.PleaseWaitProcess, 20006);
    }

    private static void OnQuit()
    {
        PreparedCards.ReportStats();
        PreparedGamePool.ReportStats();
        SongListCache.ReportStats();
        StagedStart.ReportStats();
        DeferredDestroy.Shutdown();
        AsyncCueSheet.Shutdown();
        Fold();
    }

    private static void Fold() => Fold(false);

    private static void Fold(bool credit)
    {
        if (!Seeded) return;
        CloseB(!credit);
        Switch(-1);
        if (credit) _state.HandBack();
        Seeded = false;
        _partFade = null;
        _readerOwner = -1;
        _flowB = null;
        _noGc[0] = false;
        Join();
        SideSound.Split(false);
        AsyncCueSheet.ResetCache();
        FlushPendingCleanup();
        MelonLogger.Msg(credit ? "[DualSide] Rejoined" : "[DualSide] United");
    }

    private static void Join()
    {
        if (_boxA != null) _boxA.RightMonitor = _right;
        if (_hiddenA != null) for (int i = _hiddenA.childCount - 1; i >= 0; i--) _hiddenA.GetChild(i).SetParent(_right, false);
        foreach (var spot in new[] { _hiddenA, _hiddenB }) if (spot != null) Object.Destroy(spot.gameObject);
    }

    private static void ServeB()
    {
        if (!Seeded) return;
        int was = Switch(1);
        try
        {
            _state.CreditB.Execute();
            _state.ReaderB.Execute();
        }
        finally { Switch(was); }
    }

    private static void CreditBefore(int ____prevCredit, out int __state) => __state = ____prevCredit;
    private static void CreditAfter(int ____prevCredit, ref bool ____addCoinNow, int __state)
    {
        if (Seeded && ____prevCredit < __state) ____addCoinNow = false;
    }

    private static void CoinForB()
    {
        if (!Seeded) return;
        int was = Switch(1);
        try { _state.CreditB.OnCoinIn?.Invoke(); }
        finally { Switch(was); }
    }

    private static void FreedomClockB()
    {
        if (!Seeded || Current == 1) return;
        int was = Switch(1);
        try
        {
            bool counting = GameManager.IsFreedomCountDown;
            ref long left = ref _freedomTime();
            if (left <= 0) _setFreedomCountDown(false);
            FreedomForTwo.Ends(counting);
            if (GameManager.IsFreedomMode && GameManager.IsFreedomCountDown && !GameManager.IsFreedomTimerPause) left -= GameManager.GetGameMSecAdd();
        }
        finally { Switch(was); }
    }

    private static bool IsSharedSingleReader => Seeded && Current >= 0 && Aime.UnitCount <= 1;

    private static bool BeforeReaderEnableRead(bool flag, ref bool ____enableFlag)
    {
        if (!IsSharedSingleReader) return true;
        int side = Current;
        if (flag)
        {
            bool otherAtEntry = SidePhaseTracker.PhaseOf(1 - side) == SidePhase.Entry;
            if (_readerOwner < 0 || _readerOwner == side || (!otherAtEntry && SidePhaseTracker.PhaseOf(side) == SidePhase.Entry))
            {
                _readerOwner = side;
                return true;
            }
            ____enableFlag = true;
            return false;
        }
        if (_readerOwner == side)
        {
            _readerOwner = -1;
            return true;
        }
        ____enableFlag = false;
        return false;
    }

    private static bool BeforeReaderExecute(bool ____enableFlag)
    {
        if (!IsSharedSingleReader) return true;
        int side = Current;
        if (_readerOwner == side) return true;
        if (_readerOwner < 0 && ____enableFlag)
        {
            _readerOwner = side;
            return true;
        }
        return false;
    }

    private static int ReaderIndex() => Current == 1 && Aime.UnitCount > 1 ? 1 : 0;

    private static IEnumerable<CodeInstruction> OwnReader(IEnumerable<CodeInstruction> code)
    {
        var units = AccessTools.PropertyGetter(typeof(Aime), nameof(Aime.Units));
        bool next = false;
        int found = 0;
        foreach (var op in code)
        {
            if (next)
            {
                if (op.opcode != OpCodes.Ldc_I4_0) throw new NotSupportedException("AimeReaderManager no longer asks for reader 0");
                yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(DualSideRuntime), nameof(ReaderIndex))).MoveLabelsFrom(op);
                next = false;
                found++;
                continue;
            }
            next = op.Calls(units);
            yield return op;
        }
        if (found == 0) throw new NotSupportedException("AimeReaderManager reader not found");
    }

    private static bool BeforeUnloadUnusedAndGC()
    {
        if (!Seeded) return true;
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

    private static void FlushPendingCleanup()
    {
        if (!_pendingCleanup || GarbageCollector.GCMode == GarbageCollector.Mode.Disabled) return;
        if (Seeded)
        {
            if (InSong(0) || InSong(1)) return;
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

    private static void SetGcMode(GarbageCollector.Mode mode)
    {
        int side = Current < 0 ? 0 : Current;
        _noGc[side] = mode == GarbageCollector.Mode.Disabled;
        GarbageCollector.GCMode = _noGc[0] || _noGc[1] ? GarbageCollector.Mode.Disabled : GarbageCollector.Mode.Enabled;
    }

    private static void Collect()
    {
        long heap = GC.GetTotalMemory(false);
        if (Seeded && heap - _heapAfter < HeldGarbageLimit)
        {
            _pendingCleanup = true;
            return;
        }
        bool busy = Current >= 0 && _noGc[1 - Current];
        var mode = GarbageCollector.GCMode;
        if (busy) { GarbageCollector.GCMode = GarbageCollector.Mode.Enabled; MelonLogger.Warning($"[DualSide] Heap {heap >> 20} MB, forcing GC during song"); }
        GC.Collect();
        if (busy) GarbageCollector.GCMode = mode;
        _heapAfter = GC.GetTotalMemory(false);
    }

    private static IEnumerable<CodeInstruction> PoliteCollection(IEnumerable<CodeInstruction> code)
    {
        var setMode = AccessTools.PropertySetter(typeof(GarbageCollector), nameof(GarbageCollector.GCMode));
        var collect = AccessTools.Method(typeof(GC), nameof(GC.Collect), Type.EmptyTypes);
        var tracks = AccessTools.Method(typeof(GameManager), nameof(GameManager.SetMaxTrack));
        foreach (var op in code)
        {
            if (op.Calls(setMode)) op.operand = AccessTools.Method(typeof(DualSideRuntime), nameof(SetGcMode));
            else if (op.Calls(collect)) op.operand = AccessTools.Method(typeof(DualSideRuntime), nameof(Collect));
            else if (op.Calls(tracks)) op.operand = AccessTools.Method(typeof(DualSideRuntime), nameof(LongSongTaken));
            yield return op;
        }
    }

    private static void LongSongTaken(bool useExternalSetting, bool isEntry1P, bool isEntry2P)
    {
        if (Seeded) GameManager.TempMaxTrackCount = GameManager.ThisMaxTrackCount - GameManager.PlayedLongMusicNum;
        else GameManager.SetMaxTrack(useExternalSetting, isEntry1P, isEntry2P);
    }
}