// Derived from AquaMai MaimollerIO (Copyright 2024 MuNET Team, Apache-2.0);
// modified by violetc (2026).

namespace SinmaiDualSide.MaimollerIO;

internal sealed class MaimollerInputLatch
{
    private ulong _accumulated;
    private ulong _current;

    internal void Update(ulong state)
    {
        _accumulated |= state & ~_current;
        _current = state;
    }

    internal bool ReadBit(int index)
    {
        var mask = 1UL << index;
        var result = (_current & mask) != 0 || (_accumulated & mask) != 0;
        _accumulated &= ~mask;
        return result;
    }

    internal ulong ReadBits(ulong mask)
    {
        var result = (_current | _accumulated) & mask;
        _accumulated &= ~mask;
        return result;
    }

    internal void Clear()
    {
        _current = 0;
        _accumulated = 0;
    }
}