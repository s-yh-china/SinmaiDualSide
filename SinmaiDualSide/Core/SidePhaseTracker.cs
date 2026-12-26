using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using HarmonyLib;
using Process;
using Process.Information;
using Process.ModeSelect;
using Process.MusicSelectInfo;
using SinmaiDualSide.Audio;
using SinmaiDualSide.Diagnostics;

namespace SinmaiDualSide.Core;

internal enum SidePhase
{
    Boot,
    Attract,
    Entry,
    MusicSelect,
    TrackStart,
    Game,
    Result,
    Logout,
    Other
}

[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class SidePhaseTracker
{
    private static readonly Dictionary<Type, SidePhase> Tracked = new()
    {
        [typeof(PowerOnProcess)] = SidePhase.Boot,
        [typeof(StartupProcess)] = SidePhase.Boot,
        [typeof(ModeSelectProcess)] = SidePhase.Other,
        [typeof(PlInformationProcess)] = SidePhase.Other,
        [typeof(InformationProcess)] = SidePhase.Other,
        [typeof(GetMusicProcess)] = SidePhase.Other,
        [typeof(MapResultProcess)] = SidePhase.Other,
        [typeof(PhotoEditProcess)] = SidePhase.Other,
        [typeof(UnlockMusicProcess)] = SidePhase.Other,
        [typeof(DataSaveProcess)] = SidePhase.Other,
        [typeof(GameOverProcess)] = SidePhase.Other,
        [typeof(ContinueProcess)] = SidePhase.Other,
        [typeof(PhotoShootProcess)] = SidePhase.Other,
        [typeof(TutorialSelectProces)] = SidePhase.Other,
        [typeof(AdvertiseProcess)] = SidePhase.Attract,
        [typeof(EntryProcess)] = SidePhase.Entry,
        [typeof(MusicSelectInfoProcess)] = SidePhase.Other,
        [typeof(MusicSelectProcess)] = SidePhase.MusicSelect,
        [typeof(TrackStartProcess)] = SidePhase.TrackStart,
        [typeof(GameProcess)] = SidePhase.Game,
        [typeof(ResultProcess)] = SidePhase.Result,
        [typeof(UserDataULProcess)] = SidePhase.Logout,
        [typeof(CollectionProcess)] = SidePhase.Other
    };

    private static readonly SidePhase[] CurrentPhase = [SidePhase.Boot, SidePhase.Other];
    private static readonly object[] CurrentOwner = new object[2];

    internal static SidePhase PhaseOf(int side) => side is 0 or 1 ? CurrentPhase[side] : SidePhase.Other;

    internal static void ResetSide(int side)
    {
        if (side is not (0 or 1)) return;
        CurrentPhase[side] = SidePhase.Other;
        CurrentOwner[side] = null;
    }

    internal static void Install(HarmonyLib.Harmony h)
    {
        var starts = new HashSet<MethodInfo>();
        var exits = new HashSet<MethodInfo>();

        foreach (var type in Tracked.Keys)
        {
            var enter = AccessTools.Method(type, "OnStart", Type.EmptyTypes);
            var exit = AccessTools.Method(type, "OnRelease", Type.EmptyTypes);
            if (enter == null || exit == null) continue;
            if (starts.Add(enter)) h.Patch(enter, postfix: Hook(nameof(OnProcessStart)));
            if (exits.Add(exit)) h.Patch(exit, finalizer: Hook(nameof(OnProcessRelease)));
        }
        return;

        HarmonyMethod Hook(string name) => new(typeof(SidePhaseTracker), name);
    }

    private static int ActiveSide => DualSideRuntime.Current == 1 ? 1 : 0;

    private static void OnProcessStart(object __instance)
    {
        if (__instance == null || !Tracked.TryGetValue(__instance.GetType(), out var phase)) return;
        var side = ActiveSide;
        CurrentPhase[side] = phase;
        CurrentOwner[side] = __instance;
        if (phase == SidePhase.Game) MusicClock.Begin();
        GameDiagnostics.ReportPhase(phase);
    }

    private static void OnProcessRelease(object __instance)
    {
        if (__instance == null || !Tracked.TryGetValue(__instance.GetType(), out var phase)) return;
        var side = ActiveSide;
        if (phase == SidePhase.Game) MusicClock.End();
        if (ReferenceEquals(CurrentOwner[side], __instance))
        {
            CurrentOwner[side] = null;
            CurrentPhase[side] = SidePhase.Other;
        }
    }
}