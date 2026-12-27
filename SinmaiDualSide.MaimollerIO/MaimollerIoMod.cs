// Derived from AquaMai (Copyright 2024 MuNET Team, Apache-2.0);
// modified by violetc (2026) as a standalone SDEZ mod with SinmaiDualSide seat isolation.

using MelonLoader;
using SinmaiDualSide;
using SinmaiDualSide.MaimollerIO;

[assembly: MelonInfo(typeof(MaimollerIoMod), "SinmaiDualSide.MaimollerIO", "0.1.0-alpha", "violetc & MuNET Team")]
[assembly: MelonGame("sega-interactive", "Sinmai")]
[assembly: MelonAdditionalDependencies("SinmaiDualSide")]
[assembly: DualSideSupport(SidecarSupportMode.HostAndSidecar)]

namespace SinmaiDualSide.MaimollerIO;

public sealed class MaimollerIoMod : MelonMod
{
    public override void OnInitializeMelon()
    {
        WarnConflictingMods();
        MaimollerIOHook.Initialize();
    }

    public override void OnApplicationQuit()
    {
        MaimollerIOHook.Shutdown();
    }

    private void WarnConflictingMods()
    {
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            var name = asm.GetName().Name;
            if (string.Equals(name, "ADXHIDIOMod", StringComparison.OrdinalIgnoreCase))
            {
                LoggerInstance.Warning("Detected ADXHIDIOMod.dll: remove it when using SinmaiDualSide.MaimollerIO to avoid HID conflicts.");
            }
        }
    }
}