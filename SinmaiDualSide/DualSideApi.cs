using SinmaiDualSide.Sidecar;

namespace SinmaiDualSide;

[AttributeUsage(AttributeTargets.Field)]
public sealed class PerSideAttribute : Attribute
{
    public bool Credit { get; set; }
}

public static class DualSideApi
{
    public static bool IsSidecar => SidecarRole.IsSidecar;
    public static bool IsDualProcess => !SidecarRole.IsSidecar;
    public static bool IsSidecarReady => DualProcessHost.IsSidecarReady;
    public static bool IsSplit => DualProcessHost.IsSplit || SidecarSession.IsSessionActive;
    public static int CurrentSide => SidecarRole.IsSidecar ? 1 : 0;
    public static bool PeerInSong => SidecarRole.IsSidecar ? (SidecarSession.PeerState?.InSong ?? false) : (DualProcessHost.PeerState?.InSong ?? false);
    public static bool PeerChoosingMusic => SidecarRole.IsSidecar ? (SidecarSession.PeerState?.ChoosingMusic ?? false) : (DualProcessHost.PeerState?.ChoosingMusic ?? false);
    public static int PeerPhase => SidecarRole.IsSidecar ? (SidecarSession.PeerState?.Phase ?? -1) : (DualProcessHost.PeerState?.Phase ?? -1);

    public static void SendSidecarInput(int kind, int code, int frames = 3) =>
        DualProcessHost.SendRemoteInput(kind, code, frames);
}