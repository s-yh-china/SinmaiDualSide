using System.Text;
using MelonLoader;
using SinmaiDualSide.Core;
using SinmaiDualSide.Sidecar;

namespace SinmaiDualSide;

public enum DualSideRole
{
    Host = 0,
    Sidecar = 1
}

public enum SidecarSupportMode
{
    HostOnly = 0,
    HostAndSidecar = 1
}

public enum DualSidePhase
{
    Unknown = -1,
    Boot = 0,
    Attract = 1,
    Entry = 2,
    MusicSelect = 3,
    TrackStart = 4,
    Game = 5,
    Result = 6,
    Logout = 7,
    Other = 8
}

public enum DualSideSplitExitReason
{
    Rejoined = 0,
    SideEnded = 1,
    Aborted = 2
}

[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = false)]
public sealed class DualSideSupportAttribute : Attribute
{
    public SidecarSupportMode Mode { get; }

    public DualSideSupportAttribute(SidecarSupportMode mode = SidecarSupportMode.HostAndSidecar)
    {
        Mode = mode;
    }
}

public sealed class DualSidePeerState
{
    public DualSidePhase Phase { get; }
    public uint TrackNumber { get; }
    public int ScoreListCount { get; }
    public uint MaxTrackCount { get; }
    public long FreedomRemainingMs { get; }
    public bool InSong { get; }
    public bool ChoosingMusic { get; }
    public bool AtTitle { get; }
    public bool IsEntry { get; }

    internal DualSidePeerState(SideSnapshot.HeartbeatPayload hb)
    {
        Phase = Enum.IsDefined(typeof(DualSidePhase), hb.Phase) ? (DualSidePhase)hb.Phase : DualSidePhase.Other;
        TrackNumber = hb.TrackNumber;
        ScoreListCount = hb.ScoreListCount;
        MaxTrackCount = hb.MaxTrackCount;
        FreedomRemainingMs = hb.FreedomMs;
        InSong = hb.InSong;
        ChoosingMusic = hb.ChoosingMusic;
        AtTitle = hb.AtTitle;
        IsEntry = hb.IsEntry;
    }
}

public static class DualSideApi
{
    private readonly struct SeatStateCodec(Func<int, byte[]> capture, Action<int, byte[]> restore)
    {
        internal readonly Func<int, byte[]> Capture = capture;
        internal readonly Action<int, byte[]> Restore = restore;
    }

    private static readonly object RegistryLock = new();
    private static readonly Dictionary<string, SeatStateCodec> SeatStateCodecs = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, List<Action<byte[]>>> MessageHandlers = new(StringComparer.Ordinal);

    public static DualSideRole Role => SidecarRole.IsSidecar ? DualSideRole.Sidecar : DualSideRole.Host;
    public static bool IsHost => !SidecarRole.IsSidecar;
    public static bool IsSidecar => SidecarRole.IsSidecar;
    public static bool IsSidecarReady => SidecarRole.IsSidecar ? SidecarSession.IsReady : DualProcessHost.IsSidecarReady;
    public static bool IsSplit => SidecarRole.IsSidecar ? SidecarSession.IsSessionActive : DualProcessHost.IsSplit;
    public static int PrimarySeat => SidecarRole.IsSidecar ? 1 : 0;

    public static bool OwnsSeat(int playerIndex)
    {
        if (playerIndex is not (0 or 1)) return false;
        if (SidecarRole.IsSidecar) return SidecarSession.IsSessionActive && playerIndex == 1;
        return playerIndex == 0 || !DualProcessHost.IsSplit;
    }

    public static bool OwnsAnySeat => !SidecarRole.IsSidecar || SidecarSession.IsSessionActive;

    public static DualSidePhase GetLocalPhase(int playerIndex)
    {
        if (!OwnsSeat(playerIndex)) return DualSidePhase.Unknown;
        return SidePhaseTracker.PhaseOf(SidecarRole.IsSidecar ? 1 : 0);
    }

    public static DualSidePeerState PeerState => SidecarRole.IsSidecar ? SidecarSession.PublicPeerState : DualProcessHost.PublicPeerState;
    public static DualSidePhase PeerPhase => PeerState?.Phase ?? DualSidePhase.Unknown;
    public static bool PeerInSong => PeerState?.InSong ?? false;
    public static bool PeerChoosingMusic => PeerState?.ChoosingMusic ?? false;

    public static event Action SidecarReady;
    public static event Action SplitEntered;
    public static event Action<DualSideSplitExitReason> SplitExited;

    public static void RegisterSeatState(string key, Func<int, byte[]> capture, Action<int, byte[]> restore)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("State key must be non-empty.", nameof(key));
        if (capture == null) throw new ArgumentNullException(nameof(capture));
        if (restore == null) throw new ArgumentNullException(nameof(restore));

        lock (RegistryLock)
        {
            if (SeatStateCodecs.ContainsKey(key))
                LogWarn($"RegisterSeatState overwriting existing key '{key}'");
            SeatStateCodecs[key] = new SeatStateCodec(capture, restore);
        }
    }

    public static bool UnregisterSeatState(string key)
    {
        if (string.IsNullOrEmpty(key)) return false;
        lock (RegistryLock) return SeatStateCodecs.Remove(key);
    }

    public static bool SendToPeer(string channel, byte[] payload)
    {
        if (string.IsNullOrWhiteSpace(channel)) return false;
        var frame = EncodeModMessage(channel, payload);
        return SidecarRole.IsSidecar ? SidecarSession.SendModMessage(frame) : DualProcessHost.SendModMessage(frame);
    }

    public static void RegisterMessageHandler(string channel, Action<byte[]> handler)
    {
        if (string.IsNullOrWhiteSpace(channel)) throw new ArgumentException("Channel must be non-empty.", nameof(channel));
        if (handler == null) throw new ArgumentNullException(nameof(handler));

        lock (RegistryLock)
        {
            if (!MessageHandlers.TryGetValue(channel, out var list))
            {
                list = [];
                MessageHandlers[channel] = list;
            }
            if (!list.Contains(handler)) list.Add(handler);
        }
    }

    public static bool UnregisterMessageHandler(string channel, Action<byte[]> handler)
    {
        if (string.IsNullOrEmpty(channel) || handler == null) return false;
        lock (RegistryLock)
        {
            if (!MessageHandlers.TryGetValue(channel, out var list)) return false;
            var removed = list.Remove(handler);
            if (list.Count == 0) MessageHandlers.Remove(channel);
            return removed;
        }
    }

    internal static void RaiseSidecarReady() => InvokeSafely(SidecarReady, nameof(SidecarReady));
    internal static void RaiseSplitEntered() => InvokeSafely(SplitEntered, nameof(SplitEntered));
    internal static void RaiseSplitExited(DualSideSplitExitReason reason) => InvokeSafely(SplitExited, reason, nameof(SplitExited));

    internal static Dictionary<string, byte[]> CaptureModStates(int seat)
    {
        KeyValuePair<string, SeatStateCodec>[] snapshot;
        lock (RegistryLock)
        {
            if (SeatStateCodecs.Count == 0) return null;
            snapshot = new KeyValuePair<string, SeatStateCodec>[SeatStateCodecs.Count];
            ((ICollection<KeyValuePair<string, SeatStateCodec>>)SeatStateCodecs).CopyTo(snapshot, 0);
        }

        Dictionary<string, byte[]> result = null;
        foreach (var kv in snapshot)
        {
            try
            {
                var data = kv.Value.Capture(seat);
                if (data == null) continue;
                result ??= new Dictionary<string, byte[]>(snapshot.Length, StringComparer.Ordinal);
                result[kv.Key] = data;
            }
            catch (Exception ex)
            {
                LogError($"SeatState capture failed for '{kv.Key}': {ex}");
            }
        }
        return result;
    }

    internal static void RestoreModStates(int seat, Dictionary<string, byte[]> states)
    {
        if (states == null || states.Count == 0) return;

        foreach (var kv in states)
        {
            SeatStateCodec codec;
            bool found;
            lock (RegistryLock) found = SeatStateCodecs.TryGetValue(kv.Key, out codec);
            if (!found) continue;
            try
            {
                codec.Restore(seat, kv.Value);
            }
            catch (Exception ex)
            {
                LogError($"SeatState restore failed for '{kv.Key}': {ex}");
            }
        }
    }

    internal static void DispatchModMessage(byte[] frame)
    {
        if (frame == null || frame.Length < 4) return;
        var chanLen = BitConverter.ToInt32(frame, 0);
        if (chanLen <= 0 || 4 + chanLen > frame.Length) return;

        var channel = Encoding.UTF8.GetString(frame, 4, chanLen);
        var payloadLen = frame.Length - 4 - chanLen;
        var payload = payloadLen == 0 ? [] : new byte[payloadLen];
        if (payloadLen > 0) Buffer.BlockCopy(frame, 4 + chanLen, payload, 0, payloadLen);

        Action<byte[]>[] handlers;
        lock (RegistryLock)
        {
            if (!MessageHandlers.TryGetValue(channel, out var list) || list.Count == 0) return;
            handlers = [.. list];
        }

        foreach (var h in handlers)
        {
            try { h(payload); }
            catch (Exception ex) { LogError($"MessageHandler '{channel}' threw: {ex}"); }
        }
    }

    private static byte[] EncodeModMessage(string channel, byte[] payload)
    {
        var chanBytes = Encoding.UTF8.GetBytes(channel);
        var data = payload ?? [];
        var frame = new byte[4 + chanBytes.Length + data.Length];
        Buffer.BlockCopy(BitConverter.GetBytes(chanBytes.Length), 0, frame, 0, 4);
        Buffer.BlockCopy(chanBytes, 0, frame, 4, chanBytes.Length);
        if (data.Length > 0) Buffer.BlockCopy(data, 0, frame, 4 + chanBytes.Length, data.Length);
        return frame;
    }

    private static void InvokeSafely(Action evt, string name)
    {
        if (evt == null) return;
        foreach (var d in evt.GetInvocationList())
        {
            try { ((Action)d)(); }
            catch (Exception ex) { LogError($"Event '{name}' handler threw: {ex}"); }
        }
    }

    private static void InvokeSafely<T>(Action<T> evt, T arg, string name)
    {
        if (evt == null) return;
        foreach (var d in evt.GetInvocationList())
        {
            try { ((Action<T>)d)(arg); }
            catch (Exception ex) { LogError($"Event '{name}' handler threw: {ex}"); }
        }
    }

    private static void LogWarn(string msg)
    {
        if (SidecarRole.IsSidecar) SidecarRole.Warn(msg);
        else MelonLogger.Warning("[DualSide][API] " + msg);
    }

    private static void LogError(string msg)
    {
        if (SidecarRole.IsSidecar) SidecarRole.Error(msg);
        else MelonLogger.Error("[DualSide][API] " + msg);
    }
}