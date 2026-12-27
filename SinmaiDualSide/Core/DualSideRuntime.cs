using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Emit;
using AMDaemon;
using HarmonyLib;
using MAI2.Util;
using Main;
using Manager;
using MelonLoader;
using Net;
using Process;
using SinmaiDualSide.Audio;
using SinmaiDualSide.Diagnostics;
using SinmaiDualSide.Perf;
using UnityEngine;
using Credit = Manager.Credit;
using Object = UnityEngine.Object;
using Type = System.Type;

namespace SinmaiDualSide.Core;

// Orchestrates dual ProcessManagers on the same frame when split, swapping per-side state between turns.
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class DualSideRuntime
{
    private const int MaxRestarts = 3;

    internal static bool Enabled { get; private set; }
    internal static bool Seeded { get; private set; }
    internal static int Current { get; private set; } = -1;
    internal static int LifeB { get; private set; }
    internal static bool HasActiveStagedJobB => _flowB != null && StagedStart.HasActiveJob(_flowB);

    private static SideState _state;
    private static ProcessDataContainer _boxA, _boxB;
    private static ProcessManager _flowB;
    private static Transform _left, _right, _hiddenA, _hiddenB, _cover;
    private static int _restarts;
    private static bool _failed, _ranBFirst;

    internal static void Install(HarmonyLib.Harmony h)
    {
        SidePhaseTracker.Install(h);
        StallProbe.Install(h);
        GameDiagnostics.Install(h);
        SideContext.Install(h);
        SideReader.Install(h);
        SplitGuards.Install(h);
        SideInput.Install(h);
        SideSound.Install(h);
        AsyncCueSheet.Install(h);
        MusicClock.Install(h);
        MemoryPolicy.Install(h);
        AssetWarmup.Install(h);
        SongListCache.Install(h);
        PreparedCards.Install(h);
        PreparedGamePool.Install(h);
        StagedGameCtrl.Install(h);
        MusicSelectFastInit.Install(h);
        StagedStart.Install(h);
        DeferredDestroy.Install(h);
        SideChoice.Install(h);
        FreedomForTwo.Install(h);

        h.Patch(Of(typeof(GameMainObject), "Start"), postfix: Hook(nameof(ShowBoth)));
        h.Patch(Of(typeof(WarningProcess), "EndWarning"), prefix: Hook(nameof(Seed)));
        h.Patch(Of(typeof(ProcessManager), nameof(ProcessManager.OnGotoTestMode)), prefix: Hook(nameof(FoldWith)));
        h.Patch(Of(typeof(ProcessManager), nameof(ProcessManager.OnGotoErrorMode)), prefix: Hook(nameof(FoldWith)));
        h.Patch(Of(typeof(GameMain), nameof(GameMain.OnApplicationQuit)), prefix: Hook(nameof(OnQuit)));

        foreach (var step in new[] { nameof(ProcessManager.Update), nameof(ProcessManager.LateUpdate) })
            h.Patch(Of(typeof(ProcessManager), step), prefix: Hook(nameof(TurnBegins)),
                finalizer: Hook(step == nameof(ProcessManager.Update) ? nameof(UpdateEnds) : nameof(LateUpdateEnds)));

        h.Patch(Of(typeof(AmManager), "Execute_Run"), postfix: Hook(nameof(ServeB)), transpiler: Hook(nameof(AnyWidth)));
        h.Patch(Of(typeof(Credit), "CheckUpdate"), prefix: Hook(nameof(CreditBefore)), postfix: Hook(nameof(CreditAfter)));
        h.Patch(Of(typeof(Credit), "OnCoinInHook"), postfix: Hook(nameof(CoinForB)));

        Enabled = true;
        MelonLogger.Msg("[DualSide] Ready");
        return;

        HarmonyMethod Hook(string name) => new(typeof(DualSideRuntime), name);
        MethodInfo Of(Type type, string name, Type[] args = null) =>
            AccessTools.Method(type, name, args) ?? throw new MissingMethodException(type.Name, name);
    }

    internal static bool InSong(int side) => SidePhaseTracker.PhaseOf(side) == SidePhase.Game && MemoryPolicy.IsGcDisabled(side);
    internal static bool IsHiddenContainer(Transform t) => t != null && (t == _hiddenA || t == _hiddenB);

    internal static int SideOf(Transform at)
    {
        for (; at != null; at = at.parent)
        {
            if (at == _left || at == _hiddenA) return 0;
            if (at == _right || at == _hiddenB) return 1;
        }
        return Current;
    }

    internal static int Switch(int to)
    {
        var from = Current;
        if (from == to || !Seeded) return from;
        if (from == 1 || to == 1) _state.Trade();
        SideInput.Switch(from, to);
        Current = to;
        return from;
    }

    private static void ShowBoth()
    {
        if (Camera.main == null) return;
        int w = Screen.width, h = Screen.height;
        if (w <= 0 || h <= 0) return;
        Camera.main.orthographicSize = Mathf.Max(Camera.main.orthographicSize, 1080f * h / w);
    }

    private static IEnumerable<CodeInstruction> AnyWidth(IEnumerable<CodeInstruction> code)
    {
        foreach (var op in code)
        {
            if (op.opcode == OpCodes.Ldc_R4 && op.operand is 2160f) op.operand = 0f;
            yield return op;
        }
    }

    private static void TurnBegins(ProcessManager __instance, MethodBase __originalMethod, out int __state)
    {
        var b = ReferenceEquals(__instance, _flowB);
        var isUpdate = __originalMethod.Name == nameof(ProcessManager.Update);
        if (!b && isUpdate)
        {
            FrameBudget.BeginFrame();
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
        if (isUpdate) StagedStart.Step(__instance);
    }

    private static void UpdateEnds(ProcessManager __instance, int __state)
    {
        Switch(__state);
        if (_boxA == null || ReferenceEquals(__instance, _flowB)) return;
        var ranBFirst = _ranBFirst;
        _ranBFirst = false;
        if (Seeded)
        {
            GameDiagnostics.RecordFrame(Time.unscaledDeltaTime * 1000f);
            if (!ranBFirst) _flowB.Update();
            if (_failed) Restart();
        }
        Choice();
        if (!FrameBudget.InSong)
        {
            if (!StagedStart.HasAnyActiveJob) MemoryPolicy.FlushPendingCleanup();
            DeferredDestroy.StepCleanup();
            // Alternate pool priority on idle frames so PreparedCards never starves PreparedGamePool monitors.
            if ((Time.frameCount & 1) == 0)
            {
                PreparedGamePool.StepWarmup(inSong: false);
                PreparedCards.StepDualPool();
            }
            else
            {
                PreparedCards.StepDualPool();
                PreparedGamePool.StepWarmup(inSong: false);
            }
        }
        else if (FrameBudget.CanRunBackground())
        {
            // Keep retired-monitor queue bounded during back-to-back songs, then top up note/particle pools on calm frames.
            if (DeferredDestroy.ShouldDrainDuringSong) DeferredDestroy.StepCleanup();
            else PreparedGamePool.StepWarmup(inSong: true);
        }
    }

    private static void LateUpdateEnds(ProcessManager __instance, int __state)
    {
        Switch(__state);
        if (!Seeded || ReferenceEquals(__instance, _flowB)) return;
        _flowB.LateUpdate();
        if (_failed) Restart();
    }

    private static void Choice()
    {
        try { SideChoice.Frame(_boxA, _boxB); }
        catch (Exception ex) { MelonLogger.Error($"[DualSide] SideChoice error: {ex}"); }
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
            SideReader.Reset();
            SideChoice.Forget();
            SideSound.Split(false);
            AsyncCueSheet.ResetCache();
            MemoryPolicy.FlushPendingCleanup();
            AssetWarmup.Begin(_boxA.monoBehaviour);
            MelonLogger.Msg($"[DualSide] Seeded: {_state.Count} per-side slots, {Aime.UnitCount} reader(s)");
        }
        catch (Exception ex) { MelonLogger.Error($"[DualSide] Seed failed: {ex}"); _boxA = null; }
    }

    internal static void Part(FadeProcess fade, Transform curtain)
    {
        var moved = false;
        try
        {
            _hiddenA = Hidden(_right, "A");
            _hiddenB = Hidden(_left, "B");
            for (var i = _right.childCount - 1; i >= 0; i--)
                if (_right.GetChild(i) != curtain) _right.GetChild(i).SetParent(_hiddenA, false);
            _boxA.RightMonitor = _hiddenA;
            _cover = curtain;
            SplitGuards.BeginPartFade(fade);
            _state.HandOver();
            moved = true;
            SideSound.Split(true);
            try { if (WebCamManager.IsPlaying()) WebCamManager.Stop(); }
            catch (Exception ex) { MelonLogger.Warning($"[DualSide] Stop webcam skipped: {ex.Message}"); }
            SideReader.Reset();
            Seeded = true;
            _restarts = 0;
            PreparedGamePool.WarmPlayerAssets();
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
            SplitGuards.ClearPartFade();
            _flowB = null;
            SideReader.Reset();
            SideSound.Split(false);
            AsyncCueSheet.ResetCache();
            MemoryPolicy.FlushPendingCleanup();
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
            LeftMonitor = _hiddenB, RightMonitor = _right
        };
        var was = Switch(1);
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
            _flowB.AddProcess(new PleaseWaitProcess(_boxB));
            _flowB.Update();
            Tell(_boxB, ProcessType.CommonProcess, 30001);
            Tell(_boxB, ProcessType.CommonProcess, 60001);
            Tell(_boxB, ProcessType.CommonProcess, 50000);
            Tell(_boxB, ProcessType.CommonProcess, 50002, Monitor.CommonMonitor.SkyDaylight.MorningNow);
            SplitGuards.HideBootOverlays(_right, _cover);
            _flowB.AddProcess(new MusicSelectProcess(_boxB), 20);
        }
        finally { Switch(was); }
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
        StagedStart.ClearManager(_flowB);
        var was = Switch(1);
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
            SideReader.ReleaseSide(1);
            SidePhaseTracker.ResetSide(1);
            MemoryPolicy.ResetSide(1);
            LifeB++;
            Switch(was);
        }
        for (var i = _right.childCount - 1; i >= 0; i--) if (_right.GetChild(i) != _cover) Object.Destroy(_right.GetChild(i).gameObject);
        for (var i = _hiddenB.childCount - 1; i >= 0; i--) Object.Destroy(_hiddenB.GetChild(i).gameObject);
    }

    private static void FoldWith(ProcessManager __instance)
    {
        if (_boxA == null || !ReferenceEquals(__instance, _boxA.processManager)) return;
        SideChoice.Forget();
        Fold(false);
    }

    internal static void Unite() => Fold(false);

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
        FrameBudget.ReportStats();
        DeferredDestroy.Shutdown();
        AsyncCueSheet.Shutdown();
        Fold(false);
    }

    private static void Fold(bool credit)
    {
        if (!Seeded) return;
        CloseB(!credit);
        Switch(-1);
        if (credit) _state.HandBack();
        Seeded = false;
        StagedStart.ClearAll();
        SplitGuards.ClearPartFade();
        SideReader.Reset();
        _flowB = null;
        MemoryPolicy.ResetSide(0);
        Join();
        SideSound.Split(false);
        AsyncCueSheet.ResetCache();
        MemoryPolicy.FlushPendingCleanup();
        MelonLogger.Msg(credit ? "[DualSide] Rejoined" : "[DualSide] United");
    }

    private static void Join()
    {
        _boxA?.RightMonitor = _right;
        if (_hiddenA != null) for (var i = _hiddenA.childCount - 1; i >= 0; i--) _hiddenA.GetChild(i).SetParent(_right, false);
        foreach (var spot in new[] { _hiddenA, _hiddenB }) if (spot != null) Object.Destroy(spot.gameObject);
        _hiddenA = _hiddenB = _cover = null;
    }

    private static void ServeB()
    {
        if (!Seeded) return;
        var was = Switch(1);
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
        var was = Switch(1);
        try { _state.CreditB.OnCoinIn?.Invoke(); }
        finally { Switch(was); }
    }
}