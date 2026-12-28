namespace SinmaiDualSide.Sidecar;

// Entry point for Sidecar process role and Host-side shared-audio compatibility hook.
internal static class SidecarRuntime
{
    internal static void InstallSidecar(HarmonyLib.Harmony h)
    {
        SidecarWindow.InstallSidecarGuards(h);
        SidecarAmDaemonStub.Install(h);
        EntrySplitGuard.Install(h);
        SidecarServiceProxy.InstallSidecar(h);
        SidecarSession.Install(h);
        SidecarBootstrap.Install(h);
        SidecarRole.Log("SidecarRuntime installed");
    }

    internal static void InstallHostCompat(HarmonyLib.Harmony h)
    {
        SidecarAmDaemonStub.InstallSharedAudioPatch(h);
    }
}