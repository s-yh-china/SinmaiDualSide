using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text;
using HarmonyLib;
using Manager;
using MelonLoader;
using MelonLoader.Utils;
using Monitor;
using Monitor.Game;
using Monitor.MusicSelect.ChainList;
using Process;
using SinmaiDualSide.Core;
using UI.DaisyChainList;
using Type = System.Type;

namespace SinmaiDualSide.Diagnostics;

// Opt-in per-frame stall profiler (active only with Bench DLL, UserData/SinmaiDualSide/probe.enable, or SINMAI_DUALSIDE_PROBE=1).
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class StallProbe
{
    private const double ItemMinMs = 0.5;
    private static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;
    private static double _reportThresholdMs = 25.0;
    private static bool _active;

    private struct Bucket
    {
        internal int Calls;
        internal long TotalTicks;
        internal long SelfTicks;
    }

    private struct StackFrame
    {
        internal int Id;
        internal long StartTicks;
        internal long ChildTicks;
    }

    private static readonly List<string> Names = [];
    private static readonly Dictionary<MethodBase, int> MethodIds = new();
    private static Bucket[] _buckets = [];
    private static readonly StackFrame[] Stack = new StackFrame[64];
    private static int _depth;
    private static long _rootTrackedTicks, _frameStartTicks;
    private static int _frameGc0, _frameGc2, _frameSideA, _frameSideB;
    private static int _lastTriggerSide = -1;

    internal static void Install(HarmonyLib.Harmony h)
    {
        var benchPresent = File.Exists(Path.Combine(MelonEnvironment.ModsDirectory, "SinmaiDualSide.Bench.dll"));
        var flagPresent = File.Exists(Path.Combine(MelonEnvironment.UserDataDirectory, "SinmaiDualSide", "probe.enable"));
        var envEnabled = string.Equals(Environment.GetEnvironmentVariable("SINMAI_DUALSIDE_PROBE"), "1", StringComparison.Ordinal);
        if (!benchPresent && !flagPresent && !envEnabled) return;
        _active = true;
        // Keep 16ms visibility for local Bench runs, but use 25ms on real cabinets so normal 60Hz frames never spam log I/O.
        _reportThresholdMs = benchPresent ? 16.0 : 25.0;

        var pre = new HarmonyMethod(typeof(StallProbe), nameof(Enter)) { priority = Priority.First };
        var fin = new HarmonyMethod(typeof(StallProbe), nameof(Exit)) { priority = Priority.Last };

        Watch(typeof(FadeProcess), nameof(FadeProcess.ProcessingProcess));
        Watch(typeof(ProcessBase), "CreateInstanceAndSetParent");

        Watch(typeof(MusicSelectProcess), "OnStart");
        Watch(typeof(MusicSelectProcess), "OnRelease");
        Watch(typeof(MusicSelectProcess), "OnSortChange");
        Watch(typeof(MusicSelectProcess), "CategoryTabSort");
        Watch(typeof(MusicSelectProcess), "InputGenreSelectData");
        Watch(typeof(MusicSelectMonitor), "SetData");
        Watch(typeof(MusicSelectMonitor), "Initialize");
        Watch(typeof(MusicSelectMonitor), "OnStartMusicSelect");
        Watch(typeof(NotesListManager), "CreateScore");
        Watch(typeof(DaisyChainList), "Initialize", Type.EmptyTypes);
        Watch(typeof(MusicSelectChainList), "DeployMusicList");
        Watch(typeof(GenreSelectChainList), "DeployGenreList");
        Watch(typeof(MenuChainList), "Deploy");

        Watch(typeof(TrackStartProcess), "OnStart");
        Watch(typeof(TrackStartProcess), "OnRelease");
        Watch(typeof(TrackStartMonitor), "Initialize");

        Watch(typeof(GameProcess), "OnStart");
        Watch(typeof(GameProcess), "OnUpdate");
        Watch(typeof(GameProcess), "OnRelease");
        Watch(typeof(GameMonitor), "Initialize");
        Watch(typeof(GameSpritePreLoader), "Awake");
        Watch(typeof(GameCtrl), "Initialize");
        Watch(typeof(GameCtrl), "CreateNotePool");
        Watch(typeof(GameCtrl), "CreateNoteLuncher");
        Watch(typeof(SoundManager), "MusicPrepare");
        Watch(typeof(SoundCtrl), "LoadCueSheet");
        Watch(typeof(MovieController), "CreateMoviePlayer");
        Watch(typeof(MovieController), "SetMusicMovie");
        Watch(typeof(WebCamManager), "PlayOnly");

        Watch(typeof(ResultProcess), "OnStart");
        Watch(typeof(ResultProcess), "OnRelease");
        Watch(typeof(ResultMonitor), "Initialize");
        Watch(typeof(ResultMonitor), "SetStartData");
        Watch(typeof(NextTrackProcess), "OnStart");
        Watch(typeof(NextTrackProcess), "OnRelease");

        WatchAll(typeof(AssetManager), "GetJacketThumbTexture2D", "AssetManager.GetJacketThumb");
        WatchAll(typeof(AssetManager), "GetTabTitleSprite", "AssetManager.GetTabTitle");

        _buckets = new Bucket[Names.Count];
        MelonLogger.Msg($"[Probe] Armed {MethodIds.Count} methods in {Names.Count} buckets");
        return;

        void Watch(Type type, string name, Type[] args = null, string label = null)
        {
            if (type == null) return;
            var m = args != null ? AccessTools.Method(type, name, args) : AccessTools.Method(type, name);
            if (m != null) WatchMethod(m, label ?? type.Name + "." + name);
        }

        void WatchAll(Type type, string name, string label = null)
        {
            if (type == null) return;
            foreach (var m in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                if (m.Name == name && !m.IsAbstract) WatchMethod(m, label ?? type.Name + "." + name);
        }

        void WatchMethod(MethodBase m, string label)
        {
            if (MethodIds.ContainsKey(m)) return;
            var id = Names.IndexOf(label);
            if (id < 0) { id = Names.Count; Names.Add(label); }
            MethodIds[m] = id;
            h.Patch(m, prefix: pre, finalizer: fin);
        }
    }

    internal static void OnFrameBoundary()
    {
        if (!_active) return;
        var now = Stopwatch.GetTimestamp();
        int gc0 = GC.CollectionCount(0), gc2 = GC.CollectionCount(2);

        if (_frameStartTicks != 0 && DualSideRuntime.Seeded)
        {
            var frameMs = (now - _frameStartTicks) * MsPerTick;
            var rootMs = _rootTrackedTicks * MsPerTick;
            if (frameMs >= _reportThresholdMs && (DualSideRuntime.InSong(0) || DualSideRuntime.InSong(1) || rootMs >= _reportThresholdMs))
                FlushReport(frameMs, rootMs, gc0 - _frameGc0, gc2 - _frameGc2);
        }

        Array.Clear(_buckets, 0, _buckets.Length);
        _depth = 0;
        _rootTrackedTicks = 0;
        _lastTriggerSide = -1;
        _frameStartTicks = now;
        _frameGc0 = gc0;
        _frameGc2 = gc2;
        _frameSideA = (int)SidePhaseTracker.PhaseOf(0);
        _frameSideB = (int)SidePhaseTracker.PhaseOf(1);
    }

    private static void Enter(MethodBase __originalMethod, out int __state)
    {
        if (!DualSideRuntime.Seeded || !MethodIds.TryGetValue(__originalMethod, out var id) || _depth >= Stack.Length)
        {
            __state = -1;
            return;
        }
        if (DualSideRuntime.Current >= 0) _lastTriggerSide = DualSideRuntime.Current;
        __state = _depth;
        Stack[_depth++] = new StackFrame { Id = id, StartTicks = Stopwatch.GetTimestamp(), ChildTicks = 0 };
    }

    private static void Exit(int __state)
    {
        if (__state < 0 || _depth <= __state) return;
        var now = Stopwatch.GetTimestamp();
        var frame = Stack[--_depth];
        var elapsed = Math.Max(0, now - frame.StartTicks);
        var self = Math.Max(0, elapsed - frame.ChildTicks);

        ref var bucket = ref _buckets[frame.Id];
        bucket.Calls++;
        bucket.TotalTicks += elapsed;
        bucket.SelfTicks += self;

        if (_depth > 0) Stack[_depth - 1].ChildTicks += elapsed;
        else _rootTrackedTicks += elapsed;
    }

    private static void FlushReport(double frameMs, double rootMs, int dGc0, int dGc2)
    {
        var items = new List<int>();
        for (var i = 0; i < _buckets.Length; i++)
            if (_buckets[i].Calls > 0 && _buckets[i].TotalTicks * MsPerTick >= ItemMinMs) items.Add(i);
        items.Sort((a, b) => _buckets[b].TotalTicks.CompareTo(_buckets[a].TotalTicks));

        var otherMs = Math.Max(0.0, frameMs - rootMs);
        var sb = new StringBuilder();
        var sideTag = _lastTriggerSide switch { 0 => "1P", 1 => "2P", _ => "-" };
        sb.Append($"[Probe] frame={frameMs:0.0}ms tracked={rootMs:0.0}ms unity/other={otherMs:0.0}ms gc=+{dGc0}/+{dGc2} active={sideTag} 1P={(SidePhase)_frameSideA} 2P={(SidePhase)_frameSideB}");
        var shown = 0;
        foreach (var id in items)
        {
            var b = _buckets[id];
            sb.Append($"\n  {Names[id]}: {b.TotalTicks * MsPerTick:0.0}ms (self {b.SelfTicks * MsPerTick:0.0}ms) x{b.Calls}");
            if (++shown >= 14) break;
        }
        MelonLogger.Msg(sb.ToString());
    }
}