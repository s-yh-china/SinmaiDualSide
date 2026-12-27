using System.Reflection;
using HarmonyLib;
using MAI2.Util;
using Manager;
using Process;
using SinmaiDualSide.Sidecar;
using UnityEngine.Scripting;

namespace SinmaiDualSide.Core;

// Shared reflection handles, seat cleanup, and cross-module state helpers used by both Host and Sidecar.
internal static class GameHandles
{
    internal static readonly AccessTools.FieldRef<ProcessManager, LinkedList<ProcessManager.ProcessControle>> ProcessList =
        AccessTools.FieldRefAccess<ProcessManager, LinkedList<ProcessManager.ProcessControle>>("_processList");

    internal static readonly FieldInfo MusicMainSeq =
        AccessTools.Field(typeof(MusicSelectProcess), "_mainSequence") ?? throw new MissingFieldException(nameof(MusicSelectProcess), "_mainSequence");

    internal static readonly FieldInfo MusicSubSeq =
        AccessTools.Field(typeof(MusicSelectProcess), "_currentPlayerSubSequence") ?? throw new MissingFieldException(nameof(MusicSelectProcess), "_currentPlayerSubSequence");

    internal static readonly FieldInfo GameSeq =
        AccessTools.Field(typeof(GameProcess), "_sequence");

    internal static readonly string[] LedBoardMethods =
    [
        "SetColor", "SetColorFet", "SetColorMultiFet", "SetColorFetAutoFade", "SetColorMulti", "SetColorMultiFade",
        "SetColorMultiAutoFade", "SetColorSwitch", "ButtonLedReset", "SetColorButton", "SetColorButtonPressed",
        "SetColorUpdate", "SetLedAllOff"
    ];

    internal static bool IsInSong(int side)
    {
        if (SidecarRole.IsSidecar)
            return side == 1 && SidePhaseTracker.PhaseOf(1) == DualSidePhase.Game && GarbageCollector.GCMode == GarbageCollector.Mode.Disabled;
        return side == 0 && DualProcessHost.IsSplit && SidePhaseTracker.PhaseOf(0) == DualSidePhase.Game && GarbageCollector.GCMode == GarbageCollector.Mode.Disabled;
    }

    internal static void EmptySeat(int seat)
    {
        var user = Singleton<UserDataManager>.Instance.GetUserData(seat);
        if (user == null) return;
        user.SetEntry(false);
        user.Initialize();
        Singleton<UserDataManager>.Instance.SetDefault(seat);
        Singleton<NetDataManager>.Instance.GetNetUserData(seat)?.Clear();
    }
}