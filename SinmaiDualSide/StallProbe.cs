using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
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
using UI.DaisyChainList;
using Type = System.Type;

namespace SinmaiDualSide;

// Measures per-frame Inclusive/Self timings on heavy page-transition methods (active only with Bench DLL or SINMAI_DUALSIDE_PROBE=1).
internal static class StallProbe
{
    private const double ReportThresholdMs = 16.0;
    private const double ItemMinMs = 0.5;
    private static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;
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

    private static readonly List<string> Names = new();
    private static readonly Dictionary<MethodBase, int> MethodIds = new();
    private static Bucket[] _buckets = Array.Empty<Bucket>();
    private static readonly StackFrame[] Stack = new StackFrame[64];
    private static int _depth;
    private static long _rootTrackedTicks;
    private static long _frameStartTicks;
    private static int _frameGc0;
    private static int _frameGc2;
    private static int _frameSideA;
    private static int _frameSideB;
    private static int _lastTriggerSide = -1;

    internal static void Install(HarmonyLib.Harmony h)
    {
        bool benchPresent = File.Exists(Path.Combine(MelonEnvironment.ModsDirectory, "SinmaiDualSide.Bench.dll"));
        bool flagPresent = File.Exists(Path.Combine(MelonEnvironment.UserDataDirectory, "SinmaiDualSide", "probe.enable"));
        bool envEnabled = string.Equals(Environment.GetEnvironmentVariable("SINMAI_DUALSIDE_PROBE"), "1", StringComparison.Ordinal);
        if (!benchPresent && !flagPresent && !envEnabled) return;
        _active = true;

        var pre = new HarmonyMethod(typeof(StallProbe), nameof(Enter)) { priority = Priority.First };
        var fin = new HarmonyMethod(typeof(StallProbe), nameof(Exit)) { priority = Priority.Last };

        void Watch(Type type, string name, Type[] args = null, string label = null)
        {
            if (type == null) return;
            MethodInfo m = args != null ? AccessTools.Method(type, name, args) : AccessTools.Method(type, name);
            if (m == null) return;
            WatchMethod(m, label ?? (type.Name + "." + name));
        }

        void WatchAll(Type type, string name, string label = null)
        {
            if (type == null) return;
            foreach (var m in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                if (m.Name != name || m.IsAbstract) continue;
                WatchMethod(m, label ?? (type.Name + "." + name));
            }
        }

        void WatchMethod(MethodBase m, string label)
        {
            if (MethodIds.ContainsKey(m)) return;
            int id = Names.IndexOf(label);
            if (id < 0)
            {
                id = Names.Count;
                Names.Add(label);
            }
            MethodIds[m] = id;
            h.Patch(m, prefix: pre, finalizer: fin);
        }

        Watch(typeof(FadeProcess), nameof(FadeProcess.ProcessingProcess));
        Watch(typeof(ProcessBase), "CreateInstanceAndSetParent");

        Watch(typeof(MusicSelectProcess), "OnStart");
        Watch(typeof(MusicSelectProcess), "OnRelease");
        Watch(typeof(MusicSelectProcess), "OnSortChange");
        Watch(typeof(MusicSelectProcess), "CategoryTabSort");
        Watch(typeof(MusicSelectProcess), "InputGenreSelectData");
        Watch(typeof(MusicSelectProcess), "UpdateRivalName");
        Watch(typeof(MusicSelectMonitor), "SetData");
        Watch(typeof(MusicSelectMonitor), "SetOptionSummary");
        Watch(typeof(MusicSelectMonitor), "SetTicketData");
        Watch(typeof(MusicSelectMonitor), "SetSeasonPointRankingInfo");
        Watch(typeof(NotesListManager), "CreateScore");
        Watch(typeof(MusicSelectMonitor), "Initialize");
        Watch(typeof(MusicSelectMonitor), "OnStartMusicSelect");
        WatchAll(typeof(MusicSelectMonitor), "SetUpperMusicInfo");
        WatchAll(AccessTools.Field(typeof(MusicSelectMonitor), "_genreTabController")?.FieldType, "SortType2Genre");
        Watch(typeof(DaisyChainList), "Initialize", Type.EmptyTypes);
        Watch(typeof(MusicSelectChainList), "DeployMusicList");
        Watch(typeof(GenreSelectChainList), "DeployGenreList");
        Watch(typeof(MenuChainList), "Deploy");
        Watch(typeof(ProgressiveDeploy), "StepPending");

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
        Watch(typeof(NotesReader), "Load");
        Watch(typeof(SoundManager), "MusicPrepare");
        Watch(typeof(SoundManager), "PlayExecute");
        Watch(typeof(SoundCtrl), "LoadCueSheet");
        Watch(typeof(SoundCtrl), "Play", new[] { typeof(SoundCtrl.PlaySetting) });
        Watch(typeof(SoundCtrl), "Execute");
        Watch(typeof(SoundCtrl), "InitalizeAnalyzer");
        Watch(typeof(SoundCtrl), "AttachAnalyzerToExPlayer");
        WatchAll(AccessTools.Field(typeof(MusicSelectMonitor), "_genreTabController")?.FieldType, "Initialize", "GenreTab.Initialize");
        WatchAll(AccessTools.Field(typeof(MusicSelectMonitor), "_connectMatchingController")?.FieldType, "Initialize", "ConnectMatching.Initialize");
        Watch(typeof(MovieController), "CreateMoviePlayer");
        Watch(typeof(MovieController), "SetMusicMovie");
        Watch(typeof(MovieController), "SetMovieFile");
        Watch(typeof(MovieController), "Play");
        Watch(typeof(WebCamManager), "PlayOnly");
        Watch(typeof(SpecialEffectManager), "Initialize");
        Watch(typeof(SpecialEffectManager), "InitializeEffect");

        Watch(typeof(ResultProcess), "OnStart");
        Watch(typeof(ResultProcess), "OnRelease");
        Watch(typeof(ResultProcess), "SetPlayResultParam");
        Watch(typeof(ResultMonitor), "Initialize");
        Watch(typeof(ResultMonitor), "SetStartData");
        Watch(typeof(ResultMonitor), "SetScoreData");
        Watch(typeof(ResultMonitor), "SetRivalScore");
        Watch(typeof(ResultMonitor), "TimelineInterpretation");
        Watch(typeof(ResultTimelineManager), "Initialize");
        Watch(typeof(UserData), "UpdateUserRate");

        Watch(typeof(NextTrackProcess), "OnStart");
        Watch(typeof(NextTrackProcess), "OnRelease");

        WatchAll(typeof(AssetManager), "GetJacketTexture2D", "AssetManager.GetJacket");
        WatchAll(typeof(AssetManager), "GetJacketThumbTexture2D", "AssetManager.GetJacketThumb");
        WatchAll(typeof(AssetManager), "GetCharacterTexture2D", "AssetManager.GetCharacter");
        WatchAll(typeof(AssetManager), "GetIconTexture2D", "AssetManager.GetIcon");
        WatchAll(typeof(AssetManager), "GetTabTitleSprite", "AssetManager.GetTabTitle");
        WatchAll(typeof(AssetManager), "GetPlateTexture2D", "AssetManager.GetPlate");

        _buckets = new Bucket[Names.Count];
        MelonLogger.Msg($"[Probe] Armed {MethodIds.Count} methods in {Names.Count} buckets");
    }

    internal static void OnFrameBoundary()
    {
        if (!_active) return;
        long now = Stopwatch.GetTimestamp();
        int gc0 = GC.CollectionCount(0);
        int gc2 = GC.CollectionCount(2);

        if (_frameStartTicks != 0 && DualSide.Seeded)
        {
            double frameMs = (now - _frameStartTicks) * MsPerTick;
            double rootMs = _rootTrackedTicks * MsPerTick;
            if (frameMs >= ReportThresholdMs && (DualSide.InSong(0) || DualSide.InSong(1) || rootMs >= ReportThresholdMs))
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
        if (!DualSide.Seeded || !MethodIds.TryGetValue(__originalMethod, out int id) || _depth >= Stack.Length)
        {
            __state = -1;
            return;
        }
        if (DualSide.Current >= 0) _lastTriggerSide = DualSide.Current;
        __state = _depth;
        Stack[_depth++] = new StackFrame { Id = id, StartTicks = Stopwatch.GetTimestamp(), ChildTicks = 0 };
    }

    private static void Exit(int __state)
    {
        if (__state < 0 || _depth <= __state) return;
        long now = Stopwatch.GetTimestamp();
        var frame = Stack[--_depth];
        long elapsed = now - frame.StartTicks;
        if (elapsed < 0) elapsed = 0;
        long self = elapsed - frame.ChildTicks;
        if (self < 0) self = 0;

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
        for (int i = 0; i < _buckets.Length; i++)
        {
            if (_buckets[i].Calls > 0 && _buckets[i].TotalTicks * MsPerTick >= ItemMinMs) items.Add(i);
        }
        items.Sort((a, b) => _buckets[b].TotalTicks.CompareTo(_buckets[a].TotalTicks));

        double otherMs = Math.Max(0.0, frameMs - rootMs);
        var sb = new StringBuilder();
        string sideTag = _lastTriggerSide == 0 ? "1P" : _lastTriggerSide == 1 ? "2P" : "-";
        sb.Append($"[Probe] frame={frameMs:0.0}ms tracked={rootMs:0.0}ms unity/other={otherMs:0.0}ms gc=+{dGc0}/+{dGc2} active={sideTag} 1P={(SidePhase)_frameSideA} 2P={(SidePhase)_frameSideB}");
        int shown = 0;
        foreach (int id in items)
        {
            var b = _buckets[id];
            double tot = b.TotalTicks * MsPerTick;
            double self = b.SelfTicks * MsPerTick;
            sb.Append($"\n  {Names[id]}: {tot:0.0}ms (self {self:0.0}ms) x{b.Calls}");
            if (++shown >= 18) break;
        }
        MelonLogger.Msg(sb.ToString());
    }
}