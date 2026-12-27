using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using HarmonyLib;
using Process;
using Process.Information;
using Process.ModeSelect;
using Process.MusicSelectInfo;
using SinmaiDualSide.Diagnostics;
using SinmaiDualSide.Sidecar;

namespace SinmaiDualSide.Core;

[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class SidePhaseTracker
{
    private static readonly Dictionary<Type, DualSidePhase> Tracked = new()
    {
        [typeof(PowerOnProcess)] = DualSidePhase.Boot,
        [typeof(StartupProcess)] = DualSidePhase.Boot,
        [typeof(ModeSelectProcess)] = DualSidePhase.Other,
        [typeof(PlInformationProcess)] = DualSidePhase.Other,
        [typeof(InformationProcess)] = DualSidePhase.Other,
        [typeof(GetMusicProcess)] = DualSidePhase.Other,
        [typeof(MapResultProcess)] = DualSidePhase.Other,
        [typeof(PhotoEditProcess)] = DualSidePhase.Other,
        [typeof(UnlockMusicProcess)] = DualSidePhase.Other,
        [typeof(DataSaveProcess)] = DualSidePhase.Other,
        [typeof(GameOverProcess)] = DualSidePhase.Other,
        [typeof(ContinueProcess)] = DualSidePhase.Other,
        [typeof(PhotoShootProcess)] = DualSidePhase.Other,
        [typeof(TutorialSelectProces)] = DualSidePhase.Other,
        [typeof(AdvertiseProcess)] = DualSidePhase.Attract,
        [typeof(EntryProcess)] = DualSidePhase.Entry,
        [typeof(MusicSelectInfoProcess)] = DualSidePhase.Other,
        [typeof(MusicSelectProcess)] = DualSidePhase.MusicSelect,
        [typeof(TrackStartProcess)] = DualSidePhase.TrackStart,
        [typeof(GameProcess)] = DualSidePhase.Game,
        [typeof(ResultProcess)] = DualSidePhase.Result,
        [typeof(UserDataULProcess)] = DualSidePhase.Logout,
        [typeof(CollectionProcess)] = DualSidePhase.Other
    };

    private static readonly DualSidePhase[] CurrentPhase = [DualSidePhase.Boot, DualSidePhase.Other];
    private static readonly object[] CurrentOwner = new object[2];

    internal static DualSidePhase PhaseOf(int side) => side is 0 or 1 ? CurrentPhase[side] : DualSidePhase.Other;

    internal static void ResetSide(int side)
    {
        if (side is not (0 or 1)) return;
        CurrentPhase[side] = DualSidePhase.Other;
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

    private static int ActiveSide => SidecarRole.IsSidecar ? 1 : 0;

    private static void OnProcessStart(object __instance)
    {
        if (__instance == null || !Tracked.TryGetValue(__instance.GetType(), out var phase)) return;
        var side = ActiveSide;
        CurrentPhase[side] = phase;
        CurrentOwner[side] = __instance;
        GameDiagnostics.ReportPhase(phase);
    }

    private static void OnProcessRelease(object __instance)
    {
        if (__instance == null || !Tracked.TryGetValue(__instance.GetType(), out _)) return;
        var side = ActiveSide;
        if (ReferenceEquals(CurrentOwner[side], __instance))
        {
            CurrentOwner[side] = null;
            CurrentPhase[side] = DualSidePhase.Other;
        }
    }
}