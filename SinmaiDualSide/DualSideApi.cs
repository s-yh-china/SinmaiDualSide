using System;
using SinmaiDualSide.Core;

namespace SinmaiDualSide;

[AttributeUsage(AttributeTargets.Field)]
public sealed class PerSideAttribute : Attribute
{
    public bool Credit { get; set; }
}

public static class DualSideApi
{
    public static bool IsSplit => DualSideRuntime.Seeded;
    public static int CurrentSide => DualSideRuntime.Current;
}