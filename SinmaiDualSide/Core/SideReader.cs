using System.Diagnostics.CodeAnalysis;
using System.Reflection.Emit;
using AMDaemon;
using HarmonyLib;
using Manager;

namespace SinmaiDualSide.Core;

// Arbitrates Aime reader ownership when AMDaemon exposes only a single unit, or maps Side B to reader 1 when two exist.
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class SideReader
{
    private static int _owner = -1;

    internal static void Install(HarmonyLib.Harmony h)
    {
        var ownReader = new HarmonyMethod(typeof(SideReader), nameof(OwnReader));
        h.Patch(AccessTools.Method(typeof(AimeReaderManager), nameof(AimeReaderManager.EnableRead)),
            prefix: new HarmonyMethod(typeof(SideReader), nameof(BeforeEnableRead)), transpiler: ownReader);
        h.Patch(AccessTools.Method(typeof(AimeReaderManager), nameof(AimeReaderManager.Execute)),
            prefix: new HarmonyMethod(typeof(SideReader), nameof(BeforeExecute)), transpiler: ownReader);
    }

    internal static void Reset() => _owner = -1;
    internal static void ReleaseSide(int side) { if (_owner == side) _owner = -1; }

    private static bool IsSharedSingleReader => DualSideRuntime.Seeded && DualSideRuntime.Current >= 0 && Aime.UnitCount <= 1;

    private static bool BeforeEnableRead(bool flag, ref bool ____enableFlag)
    {
        if (!IsSharedSingleReader) return true;
        var side = DualSideRuntime.Current;
        if (flag)
        {
            var otherAtEntry = SidePhaseTracker.PhaseOf(1 - side) == SidePhase.Entry;
            if (_owner < 0 || _owner == side || !otherAtEntry && SidePhaseTracker.PhaseOf(side) == SidePhase.Entry)
            {
                _owner = side;
                return true;
            }
            ____enableFlag = true;
            return false;
        }
        if (_owner == side)
        {
            _owner = -1;
            return true;
        }
        ____enableFlag = false;
        return false;
    }

    private static bool BeforeExecute(bool ____enableFlag)
    {
        if (!IsSharedSingleReader) return true;
        var side = DualSideRuntime.Current;
        if (_owner == side) return true;
        if (_owner < 0 && ____enableFlag)
        {
            _owner = side;
            return true;
        }
        return false;
    }

    private static int ReaderIndex() => DualSideRuntime.Current == 1 && Aime.UnitCount > 1 ? 1 : 0;

    private static IEnumerable<CodeInstruction> OwnReader(IEnumerable<CodeInstruction> code)
    {
        var units = AccessTools.PropertyGetter(typeof(Aime), nameof(Aime.Units));
        var next = false;
        var found = 0;
        foreach (var op in code)
        {
            if (next)
            {
                if (op.opcode != OpCodes.Ldc_I4_0) throw new NotSupportedException("AimeReaderManager no longer asks for reader 0");
                yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(SideReader), nameof(ReaderIndex))).MoveLabelsFrom(op);
                next = false;
                found++;
                continue;
            }
            next = op.Calls(units);
            yield return op;
        }
        if (found == 0) throw new NotSupportedException("AimeReaderManager reader not found");
    }
}