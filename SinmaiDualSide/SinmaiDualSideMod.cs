using MelonLoader;
using SinmaiDualSide;

[assembly: MelonInfo(typeof(SinmaiDualSideMod), "SinmaiDualSide", "1.0.0", "violetc")]
[assembly: MelonGame("sega-interactive", "Sinmai")]
[assembly: HarmonyDontPatchAll]

namespace SinmaiDualSide;

public sealed class SinmaiDualSideMod : MelonMod
{
    public override void OnInitializeMelon()
    {
        DualSide.Install(HarmonyInstance);
        LoggerInstance.Msg("SinmaiDualSide Initialized.");
    }
}