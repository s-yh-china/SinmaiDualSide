using System.Diagnostics;
using MelonLoader;
using SinmaiDualSide.Core;

namespace SinmaiDualSide.Perf;

// Single per-frame time/heavy-op gatekeeper shared by StagedStart, DeferredDestroy, PreparedCards, and PreparedGamePool.
internal static class FrameBudget
{
    private const double StrictCpuMs = 2.5;
    private const double UrgentStrictCpuMs = 4.0;
    private const double IdleCpuMs = 7.0;
    private const double CooldownTriggerMs = 19.0;
    private const int MaxConsecutiveCooldowns = 2;

    private static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;

    private static long _frameStartTicks;
    private static int _heavyUsed;
    private static int _consecutiveCooldowns;
    private static int _cooldownFrames;

    internal static double LastFrameMs { get; private set; }
    internal static bool InSong { get; private set; }
    internal static bool IsCoolingDown { get; private set; }
    internal static double ElapsedMs => _frameStartTicks == 0 ? 0.0 : (Stopwatch.GetTimestamp() - _frameStartTicks) * MsPerTick;

    // Must be called once at the start of each Unity frame (before either ProcessManager runs).
    internal static void BeginFrame()
    {
        var now = Stopwatch.GetTimestamp();
        LastFrameMs = _frameStartTicks == 0 ? 0.0 : (now - _frameStartTicks) * MsPerTick;
        _frameStartTicks = now;
        _heavyUsed = 0;
        InSong = DualSideRuntime.InSong(0) || DualSideRuntime.InSong(1);

        if (InSong && LastFrameMs > CooldownTriggerMs)
        {
            IsCoolingDown = true;
            _consecutiveCooldowns++;
            _cooldownFrames++;
        }
        else
        {
            IsCoolingDown = false;
            _consecutiveCooldowns = 0;
        }
    }

    internal static bool HasCpuBudget(bool urgent = false)
    {
        if (IsCoolingDown && (!urgent || _consecutiveCooldowns <= MaxConsecutiveCooldowns)) return false;
        var limit = InSong ? urgent ? UrgentStrictCpuMs : StrictCpuMs : IdleCpuMs;
        return ElapsedMs < limit;
    }

    internal static bool CanRunBackground() => !IsCoolingDown && HasCpuBudget(urgent: false);

    internal static bool CanStartHeavyOp(bool urgent = false)
    {
        var allowBypass = urgent && _consecutiveCooldowns > MaxConsecutiveCooldowns;
        if (IsCoolingDown && !allowBypass) return false;
        var limit = InSong ? 1 : 2;
        return _heavyUsed < limit && (allowBypass || HasCpuBudget(urgent));
    }

    internal static void RecordHeavyOp(bool urgent = false)
    {
        _heavyUsed++;
        if (urgent && _consecutiveCooldowns > MaxConsecutiveCooldowns) _consecutiveCooldowns = 0;
    }

    // Limits Unity-heavy ops (Instantiate, SetActive, Destroy) so two heavy spikes never stack in one frame.
    internal static bool TryConsumeHeavyOp(bool urgent = false)
    {
        if (!CanStartHeavyOp(urgent)) return false;
        RecordHeavyOp(urgent);
        return true;
    }

    internal static void ReportStats()
    {
        if (_cooldownFrames > 0)
            MelonLogger.Msg($"[DualSide] FrameBudget stats: cooldownFrames={_cooldownFrames}");
    }
}