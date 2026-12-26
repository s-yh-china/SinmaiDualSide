using MelonLoader;
using SinmaiDualSide.Core;

[assembly: MelonInfo(typeof(SinmaiDualSide.SinmaiDualSideMod), "SinmaiDualSide", "0.1.0-alpha", "violetc & toto")]
[assembly: MelonGame("sega-interactive", "Sinmai")]
[assembly: HarmonyDontPatchAll]

namespace SinmaiDualSide;

public sealed class SinmaiDualSideMod : MelonMod
{
    public override void OnInitializeMelon()
    {
        DualSideRuntime.Install(HarmonyInstance);
        MelonLogger.Msg("SinmaiDualSide Initialized.");
    }
}