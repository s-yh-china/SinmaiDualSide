using MelonLoader;
using SinmaiDualSide.Bench;

[assembly: MelonInfo(typeof(BenchMod), "SinmaiDualSide.Bench", "1.0.0", "violetc")]
[assembly: MelonGame("sega-interactive", "Sinmai")]
[assembly: HarmonyDontPatchAll]

namespace SinmaiDualSide.Bench;

public sealed class BenchMod : MelonMod
{
    public override void OnInitializeMelon()
    {
        if (DualSideApi.IsSidecar)
        {
            LoggerInstance.Msg("[Bench] Sidecar process detected; BenchRunner skipped");
            return;
        }
        BenchRunner.Install(HarmonyInstance);
        LoggerInstance.Msg("[Bench] Loaded");
    }
}