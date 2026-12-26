using System.Diagnostics.CodeAnalysis;
using HarmonyLib;
using MAI2.Util;
using Manager;
using Monitor;
using Monitor.ModeSelect;
using Process;
using Type = System.Type;

namespace SinmaiDualSide.Core;

// Unlocks FREEDOM mode for two players, drives Side B's independent countdown while split, and keeps time-up animations working.
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class FreedomForTwo
{
    private static readonly AccessTools.FieldRef<GenericProcess, GenericMonitor[]> Timers = AccessTools.FieldRefAccess<GenericProcess, GenericMonitor[]>("_monitors");
    private static readonly AccessTools.FieldRef<NextTrackProcess, NextTrackMonitor[]> Tracks = AccessTools.FieldRefAccess<NextTrackProcess, NextTrackMonitor[]>("_monitors");
    private static readonly AccessTools.FieldRef<NextTrackProcess, NextTrackProcess.NextTrackMode> Next = AccessTools.FieldRefAccess<NextTrackProcess, NextTrackProcess.NextTrackMode>("_mode");

    private static AccessTools.FieldRef<long> _freedomTime;
    private static Action<bool> _setFreedomCountDown;

    internal static void Install(HarmonyLib.Harmony h)
    {
        _freedomTime = AccessTools.StaticFieldRefAccess<long>(AccessTools.Field(typeof(GameManager), "_freedomTime"));
        _setFreedomCountDown = (Action<bool>)Delegate.CreateDelegate(typeof(Action<bool>), AccessTools.PropertySetter(typeof(GameManager), "IsFreedomCountDown"));

        Patch(typeof(ModeSelectMonitor), nameof(ModeSelectMonitor.SetModeSelectTypeDisable), nameof(Offered));
        Patch(typeof(GenericProcess), nameof(GenericProcess.SetVisibleTimer), nameof(TimerForBoth), args: [typeof(int), typeof(bool)]);
        Patch(typeof(GameManager), nameof(GameManager.UpdateGameTimer), nameof(Counting), nameof(AfterUpdateGameTimer));
        Patch(typeof(NextTrackProcess), nameof(NextTrackProcess.ProcessingProcess), nameof(BeforeTimeUp), nameof(TimeUpForBoth));
        Patch(typeof(PleaseWaitProcess), "FreedomModeAimeReaderUpdate", nameof(CardEndsIt));
        return;

        void Patch(Type type, string name, string before, string after = null, Type[] args = null) =>
            h.Patch(AccessTools.DeclaredMethod(type, name, args) ?? throw new MissingMethodException(type.Name, name),
                before == null ? null : new HarmonyMethod(typeof(FreedomForTwo), before),
                after == null ? null : new HarmonyMethod(typeof(FreedomForTwo), after));
    }

    private static bool Two
    {
        get
        {
            var users = Singleton<UserDataManager>.Instance;
            return users.GetUserData(0).IsEntry && users.GetUserData(1).IsEntry;
        }
    }

    private static bool Offered(int id)
    {
        if (id != (int)ModeSelectMonitor.ModeSelectType.ModeSelectTypeFreedom || !Two || GameManager.IsEventMode) return true;
        for (var player = 0; player < 2; player++)
            if (Singleton<UserDataManager>.Instance.GetUserData(player).UserType == UserData.UserIDType.New) return true;
        return false;
    }

    private static bool TimerForBoth(GenericProcess __instance, int monitorId, bool isVisible)
    {
        if (!GameManager.IsFreedomMode || !Two) return true;
        Timers(__instance)[monitorId].SetVisibleTimer(isVisible);
        return false;
    }

    private static void Counting(out bool __state) => __state = GameManager.IsFreedomCountDown;

    private static void Ends(bool wasCounting)
    {
        if (wasCounting && !GameManager.IsFreedomCountDown && GameManager.IsFreedomMode)
            GameManager.IsFreedomTimeUp = true;
    }

    private static void AfterUpdateGameTimer(bool __state)
    {
        Ends(__state);
        if (!DualSideRuntime.Seeded || DualSideRuntime.Current == 1) return;
        var was = DualSideRuntime.Switch(1);
        try
        {
            var counting = GameManager.IsFreedomCountDown;
            ref var left = ref _freedomTime();
            if (left <= 0) _setFreedomCountDown(false);
            Ends(counting);
            if (GameManager.IsFreedomMode && GameManager.IsFreedomCountDown && !GameManager.IsFreedomTimerPause)
                left -= GameManager.GetGameMSecAdd();
        }
        finally { DualSideRuntime.Switch(was); }
    }

    private static void BeforeTimeUp(bool ___isAddAnim, out bool __state) => __state = ___isAddAnim;

    private static void TimeUpForBoth(NextTrackProcess __instance, bool ___isAddAnim, bool __state)
    {
        if (!__state && ___isAddAnim && Next(__instance) == NextTrackProcess.NextTrackMode.FreedomTimeup && Two)
            Tracks(__instance)[1].PlayAnimIn();
    }

    private static bool CardEndsIt() => !DualSideRuntime.Seeded;
}