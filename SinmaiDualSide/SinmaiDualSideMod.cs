using System.Runtime.CompilerServices;
using MelonLoader;
using SinmaiDualSide;
using SinmaiDualSide.Core;
using SinmaiDualSide.Sidecar;

[assembly: MelonInfo(typeof(SinmaiDualSideMod), "SinmaiDualSide", "0.1.0-alpha", "violetc & toto")]
[assembly: MelonGame("sega-interactive", "Sinmai")]
[assembly: MelonPriority(-1000)]
[assembly: HarmonyDontPatchAll]
[assembly: DualSideSupport(SidecarSupportMode.HostAndSidecar)]
[assembly: InternalsVisibleTo("SinmaiDualSide.Bench")]

namespace SinmaiDualSide;

public sealed class SinmaiDualSideMod : MelonMod
{
    public override void OnInitializeMelon()
    {
        SidecarRole.InitLogging();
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