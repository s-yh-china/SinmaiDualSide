using MelonLoader;
using MelonLoader.Utils;

namespace SinmaiDualSide.Sidecar;

// Parses process role flags (Host vs Sidecar) and provides dedicated sidecar file logging.
internal static class SidecarRole
{
    private static readonly object LogLock = new();
    private static string _logPath;

    internal static bool IsSidecar { get; private set; }
    internal static bool StartVisible { get; private set; }
    internal static int Port { get; private set; } = 42920;
    internal static int HostPid { get; private set; } = -1;
    internal static string OptionRootOverride { get; private set; }

    internal static void Parse()
    {
        var args = Environment.GetCommandLineArgs();
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (string.Equals(a, "--dual-sidecar", StringComparison.OrdinalIgnoreCase)) IsSidecar = true;
            else if (string.Equals(a, "--dual-visible", StringComparison.OrdinalIgnoreCase)) StartVisible = true;
            else if (string.Equals(a, "--dual-port", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length && int.TryParse(args[i + 1], out var port))
            {
                Port = port;
                i++;
            }
            else if (string.Equals(a, "--dual-host-pid", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length && int.TryParse(args[i + 1], out var pid))
            {
                HostPid = pid;
                i++;
            }
            else if (string.Equals(a, "--dual-option-root", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                OptionRootOverride = args[++i];
            }
        }

        if (!IsSidecar) return;

        var dir = Path.Combine(MelonEnvironment.UserDataDirectory, "SinmaiDualSide");
        Directory.CreateDirectory(dir);
        _logPath = Path.Combine(dir, "sidecar.log");
        try { File.WriteAllText(_logPath, string.Empty); }
        catch { /* ignore */ }
        Log($"Sidecar process booted pid={System.Diagnostics.Process.GetCurrentProcess().Id} port={Port} hostPid={HostPid}");
    }

    internal static void Log(string msg)
    {
        var line = $"[{DateTime.Now:HH:mm:ss.fff}] [Sidecar] {msg}";
        MelonLogger.Msg("[Sidecar] " + msg);
        WriteFileLine(line);
    }

    internal static void Warn(string msg)
    {
        var line = $"[{DateTime.Now:HH:mm:ss.fff}] [Sidecar][WARN] {msg}";
        MelonLogger.Warning("[Sidecar] " + msg);
        WriteFileLine(line);
    }

    internal static void Error(string msg)
    {
        var line = $"[{DateTime.Now:HH:mm:ss.fff}] [Sidecar][ERR] {msg}";
        MelonLogger.Error("[Sidecar] " + msg);
        WriteFileLine(line);
    }

    private static void WriteFileLine(string line)
    {
        if (string.IsNullOrEmpty(_logPath)) return;
        lock (LogLock)
        {
            try { File.AppendAllText(_logPath, line + Environment.NewLine); }
            catch { /* ignore */ }
        }
    }
}