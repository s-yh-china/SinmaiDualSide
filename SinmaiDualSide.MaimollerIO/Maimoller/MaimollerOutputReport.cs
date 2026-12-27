// Derived from AquaMai MaimollerIO (Copyright 2024 MuNET Team, Apache-2.0);
// modified by violetc (2026).

namespace SinmaiDualSide.MaimollerIO;

internal sealed class MaimollerOutputReport
{
    internal readonly byte[] BillboardColor = new byte[3];
    internal readonly byte[] ButtonColors = new byte[24];
    internal byte BodyBrightness = 255;
    internal byte CircleBrightness = 255;
    internal byte Indicators { get; set; }
    internal byte SideBrightness = 255;
}