using MelonLoader;
using MelonLoader.Utils;

namespace SinmaiDualSide.Sidecar;

// Lazily parses process role flags (Host vs Sidecar) so external mods can query DualSideApi at any init order,
// and provides dedicated sidecar file logging.
internal static class SidecarRole
{
    private static readonly object LogLock = new();
    private static bool _parsed;
    private static bool _isSidecar;
    private static bool _startVisible;
    private static int _port = 42920;
    private static int _hostPid = -1;
    private static int _audioChannelsOverride;
    private static string _optionRootOverride;
    private static string _logPath;

    internal static bool IsSidecar { get { EnsureParsed(); return _isSidecar; } }
    internal static bool StartVisible { get { EnsureParsed(); return _startVisible; } }
    internal static int Port { get { EnsureParsed(); return _port; } }
    internal static int HostPid { get { EnsureParsed(); return _hostPid; } }
    internal static int AudioChannelsOverride { get { EnsureParsed(); return _audioChannelsOverride; } }
    internal static string OptionRootOverride { get { EnsureParsed(); return _optionRootOverride; } }

    internal static void EnsureParsed()
    {
        if (_parsed) return;
        _parsed = true;
        var args = Environment.GetCommandLineArgs();
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (string.Equals(a, "--dual-sidecar", StringComparison.OrdinalIgnoreCase)) _isSidecar = true;
            else if (string.Equals(a, "--dual-visible", StringComparison.OrdinalIgnoreCase)) _startVisible = true;
            else if (string.Equals(a, "--dual-port", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length && int.TryParse(args[i + 1], out var port))
            {
                _port = port;
                i++;
            }
            else if (string.Equals(a, "--dual-host-pid", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length && int.TryParse(args[i + 1], out var pid))
            {
                _hostPid = pid;
                i++;
            }
            else if (string.Equals(a, "--dual-option-root", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                _optionRootOverride = args[++i];
            }
            else if (string.Equals(a, "--dual-audio-ch", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length && int.TryParse(args[i + 1], out var ch))
            {
                _audioChannelsOverride = ch;
                i++;
            }
        }
    }

    internal static void InitLogging()
    {
        EnsureParsed();
        if (!_isSidecar || !string.IsNullOrEmpty(_logPath)) return;

        var dir = Path.Combine(MelonEnvironment.UserDataDirectory, "SinmaiDualSide");
        Directory.CreateDirectory(dir);
        _logPath = Path.Combine(dir, "sidecar.log");
        try { File.WriteAllText(_logPath, string.Empty); }
        catch { /* ignore */ }
        Log($"Sidecar process booted pid={System.Diagnostics.Process.GetCurrentProcess().Id} port={_port} hostPid={_hostPid}");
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