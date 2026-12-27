using System.Text;
using MelonLoader;
using SinmaiDualSide;
using SinmaiDualSide.Bench;

[assembly: MelonInfo(typeof(BenchMod), "SinmaiDualSide.Bench", "1.0.0", "violetc")]
[assembly: MelonGame("sega-interactive", "Sinmai")]
[assembly: MelonOptionalDependencies("SinmaiDualSide")]
[assembly: DualSideSupport(SidecarSupportMode.HostAndSidecar)]
[assembly: HarmonyDontPatchAll]

namespace SinmaiDualSide.Bench;

public sealed class BenchMod : MelonMod
{
    private static string _sidecarProbeValue;

    public override void OnInitializeMelon()
    {
        if (DualSideApi.IsSidecar)
        {
            InstallSidecarApiProbe();
            LoggerInstance.Msg($"[Bench] Sidecar process detected (role={DualSideApi.Role}, owns0={DualSideApi.OwnsSeat(0)}, owns1={DualSideApi.OwnsSeat(1)}); API probe armed");
            return;
        }
        BenchRunner.Install(HarmonyInstance);
        LoggerInstance.Msg($"[Bench] Loaded (role={DualSideApi.Role}, owns0={DualSideApi.OwnsSeat(0)}, owns1={DualSideApi.OwnsSeat(1)})");
    }

    private static void InstallSidecarApiProbe()
    {
        DualSideApi.SidecarReady += () =>
            MelonLogger.Msg($"[Bench][Sidecar] SidecarReady fired (ready={DualSideApi.IsSidecarReady}, ownsAny={DualSideApi.OwnsAnySeat})");

        DualSideApi.SplitEntered += () =>
            MelonLogger.Msg($"[Bench][Sidecar] SplitEntered fired (owns0={DualSideApi.OwnsSeat(0)}, owns1={DualSideApi.OwnsSeat(1)})");

        DualSideApi.SplitExited += reason =>
            MelonLogger.Msg($"[Bench][Sidecar] SplitExited fired (reason={reason}, owns0={DualSideApi.OwnsSeat(0)}, owns1={DualSideApi.OwnsSeat(1)})");

        DualSideApi.RegisterMessageHandler("Bench.Echo", payload =>
        {
            DualSideApi.SendToPeer("Bench.EchoReply", payload);
        });

        DualSideApi.RegisterSeatState(
            "Bench.SeatProbe",
            seat => Encoding.UTF8.GetBytes(_sidecarProbeValue ?? string.Empty),
            (seat, data) =>
            {
                var incoming = Encoding.UTF8.GetString(data ?? []);
                _sidecarProbeValue = incoming + "->sidecar";
                MelonLogger.Msg($"[Bench][Sidecar] SeatProbe restored seat={seat} value='{incoming}' -> '{_sidecarProbeValue}'");
            });
    }
}