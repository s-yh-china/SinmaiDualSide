using System;

namespace SinmaiDualSide;

[AttributeUsage(AttributeTargets.Field)]
public sealed class PerSideAttribute : Attribute
{
    public bool Credit;
}

public static class DualSideApi
{
    public static bool IsSplit => DualSide.Seeded;

    // 0 = 1P (Side A), 1 = 2P (Side B), -1 = unsplit / machine context (rests on Side A).
    public static int CurrentSide => DualSide.Current;
}