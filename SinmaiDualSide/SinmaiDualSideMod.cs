using MelonLoader;
using SinmaiDualSide.Core;
using SinmaiDualSide.Sidecar;

[assembly: MelonInfo(typeof(SinmaiDualSide.SinmaiDualSideMod), "SinmaiDualSide", "0.1.0-alpha", "violetc & toto")]
[assembly: MelonGame("sega-interactive", "Sinmai")]
[assembly: HarmonyDontPatchAll]

namespace SinmaiDualSide;

public sealed class SinmaiDualSideMod : MelonMod
{
    public override void OnInitializeMelon()
    {
        SidecarRole.Parse();
        if (SidecarRole.IsSidecar)
        {
            SidecarRuntime.InstallSidecar(HarmonyInstance);
            MelonLogger.Msg("SinmaiDualSide Sidecar Initialized.");
            return;
        }
        SidecarRuntime.InstallHostCompat(HarmonyInstance);
        DualSideRuntime.Install(HarmonyInstance);
        MelonLogger.Msg("SinmaiDualSide Initialized.");
    }
}