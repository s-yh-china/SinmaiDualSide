using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using HarmonyLib;
using Main;
using Manager;
using MelonLoader;
using SinmaiDualSide.Sidecar;
using UnityEngine;

namespace SinmaiDualSide.Audio;

// Loads the embedded native x64 WASAPI bridge DLL so Host keeps native WASAPI Exclusive (0ms added latency)
// while Sidecar renders into a phase-locked virtual WASAPI device mixed directly on Host's native Pro Audio thread.
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class NativeAudioBridge
{
    private const string ResourceName = "SinmaiDualSide.AudioBridge.dll";

    [StructLayout(LayoutKind.Sequential)]
    internal struct Status
    {
        internal int Initialized;
        internal int HookInstalled;
        internal int HostReady;
        internal int IsExclusive;
        internal uint Channels;
        internal uint SampleRate;
        internal uint BitsPerSample;
        internal uint Encoding;
        internal uint BufferFrames;
        internal uint PeriodFrames;
        internal uint HostStreamFlags;
        internal uint SidecarChannels;
        internal uint SidecarSampleRate;
        internal uint SidecarBitsPerSample;
        internal uint SidecarEncoding;
        internal uint SharedMinPeriodFrames;
        internal ulong HostFrameClock;
        internal ulong SidecarFrameClock;
        internal ulong HostCallbacks;
        internal ulong SidecarCallbacks;
        internal ulong MixUnderruns;
        internal ulong MixOverruns;
        internal uint HostDefPeriodFrames;
        internal uint HostMinPeriodFrames;
        internal uint HostPollTuned;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int InitFn(int isHost, int port);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SetMixEnabledFn(int enabled);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int GetStatusFn(out Status status);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ShutdownFn();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryW(string path);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string procName);

    private static IntPtr _module;
    private static InitFn _init;
    private static SetMixEnabledFn _setMixEnabled;
    private static GetStatusFn _getStatus;
    private static ShutdownFn _shutdown;
    private static bool _active;
    private static bool _mixEnabled;

    internal static bool IsActive => _active;

    // Raises CRI Atom's internal server tick rate from 120 Hz (0-8.3ms cue wait) to 480 Hz (0-2.1ms cue wait).
    internal static void InstallCriServerBoost(HarmonyLib.Harmony h)
    {
        var initAtom = AccessTools.Method(typeof(CriWareInitializer), nameof(CriWareInitializer.InitializeAtom), [typeof(CriAtomConfig)]);
        if (initAtom != null)
            h.Patch(initAtom, prefix: new HarmonyMethod(typeof(NativeAudioBridge), nameof(BeforeInitializeAtom)));
    }

    private static void BeforeInitializeAtom(CriAtomConfig __0)
    {
        if (__0 == null) return;
        const float targetHz = 480f;
        var prev = __0.serverFrequency;
        if (prev < targetHz)
        {
            __0.serverFrequency = targetHz;
            Log($"CRI server frequency: {prev:0} -> {targetHz:0} Hz");
        }
    }

    // Extracts and loads the embedded native DLL and arms the WasapiExclusive.Intialize postfix hook.
    // Returns true if the native bridge is ready (Host stays on native Exclusive; fallback Shared patch is not needed).
    internal static bool TryInstall(HarmonyLib.Harmony h)
    {
        if (Environment.GetEnvironmentVariable("SINMAI_DUALSIDE_NO_AUDIO_BRIDGE") == "1")
        {
            Log("NativeAudioBridge disabled by SINMAI_DUALSIDE_NO_AUDIO_BRIDGE=1");
            return false;
        }

        if (!EnsureLoaded()) return false;

        var wasapiInit = AccessTools.Method(typeof(WasapiExclusive), nameof(WasapiExclusive.Intialize));
        if (wasapiInit == null)
        {
            Warn("WasapiExclusive.Intialize not found; falling back to Shared audio");
            return false;
        }

        // Run after both native WasapiExclusive.Intialize and any prefix-replacing sound mod (e.g. AquaMai.Sound).
        h.Patch(wasapiInit, postfix: new HarmonyMethod(typeof(NativeAudioBridge), nameof(AfterWasapiInit)) { priority = Priority.Last });

        var awake = AccessTools.Method(typeof(GameMainObject), "Awake");
        if (awake != null)
            h.Patch(awake, postfix: new HarmonyMethod(typeof(NativeAudioBridge), nameof(AfterGameMainAwake)));

        _active = true;
        return true;
    }

    internal static void SetMixEnabled(bool enabled)
    {
        if (!_active || _setMixEnabled == null || _mixEnabled == enabled) return;
        _mixEnabled = enabled;
        try
        {
            if (!enabled) LogStatus("mixEnd");
            _setMixEnabled(enabled ? 1 : 0);
        }
        catch { /* ignore */ }
    }

    internal static bool TryGetCounters(out ulong underruns, out ulong overruns)
    {
        underruns = overruns = 0;
        if (!_active || _getStatus == null) return false;
        try
        {
            if (_getStatus(out var st) == 0) return false;
            underruns = st.MixUnderruns;
            overruns = st.MixOverruns;
            return true;
        }
        catch { return false; }
    }

    internal static void Shutdown()
    {
        if (_shutdown == null) return;
        _active = false;
        _mixEnabled = false;
        try { _shutdown(); }
        catch { /* ignore */ }
    }

    private static void AfterWasapiInit()
    {
        if (_init == null) return;
        var rc = _init(SidecarRole.IsSidecar ? 0 : 1, SidecarRole.Port);
        if (rc == 1)
        {
            Log($"NativeAudioBridge armed (role={(SidecarRole.IsSidecar ? "Sidecar/Virtual" : "Host/Exclusive")}, port={SidecarRole.Port})");
            return;
        }
        _active = false;
        Warn($"NativeAudioBridge_Init failed (rc={rc})");
    }

    private static void AfterGameMainAwake() => LogStatus("awake");

    private static void LogStatus(string tag)
    {
        if (_getStatus == null || _getStatus(out var st) == 0) return;
        static string Enc(uint e) => e switch { 1 => "Float32", 2 => "Int32", 3 => "Int16", _ => $"Enc{e}" };
        var mode = st.IsExclusive != 0 ? "Exclusive" : "Shared";
        var hAvg = st.HostCallbacks > 0 ? st.HostFrameClock / st.HostCallbacks : 0;
        var sAvg = st.SidecarCallbacks > 0 ? st.SidecarFrameClock / st.SidecarCallbacks : 0;
        Log($"NativeAudioBridge[{tag}]: hostReady={st.HostReady} mode={mode} flags=0x{st.HostStreamFlags:X} host={st.Channels}ch/{st.SampleRate}Hz/{st.BitsPerSample}b({Enc(st.Encoding)}) sc={st.SidecarChannels}ch/{st.SidecarSampleRate}Hz/{st.SidecarBitsPerSample}b({Enc(st.SidecarEncoding)}) buf={st.BufferFrames} period={st.PeriodFrames} shMin={st.SharedMinPeriodFrames} defP={st.HostDefPeriodFrames} minP={st.HostMinPeriodFrames} tuned={st.HostPollTuned} hAvg={hAvg} sAvg={sAvg} hFrm={st.HostFrameClock} sFrm={st.SidecarFrameClock} hostCb={st.HostCallbacks} scCb={st.SidecarCallbacks} under={st.MixUnderruns} over={st.MixOverruns}");
    }

    private static bool EnsureLoaded()
    {
        if (_module != IntPtr.Zero) return true;
        try
        {
            var dllPath = ExtractEmbeddedDll();
            if (string.IsNullOrEmpty(dllPath)) return false;

            _module = LoadLibraryW(dllPath);
            if (_module == IntPtr.Zero)
            {
                Warn($"LoadLibraryW failed for {dllPath} (err={Marshal.GetLastWin32Error()})");
                return false;
            }

            _init = Bind<InitFn>("AudioBridge_Init");
            _setMixEnabled = Bind<SetMixEnabledFn>("AudioBridge_SetMixEnabled");
            _getStatus = Bind<GetStatusFn>("AudioBridge_GetStatus");
            _shutdown = Bind<ShutdownFn>("AudioBridge_Shutdown");
            if (_init == null || _setMixEnabled == null || _getStatus == null || _shutdown == null)
            {
                Warn("Missing expected exports in SinmaiDualSide.AudioBridge.dll");
                _module = IntPtr.Zero;
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            Warn($"NativeAudioBridge load failed: {ex.Message}");
            return false;
        }
    }

    private static T Bind<T>(string name) where T : Delegate
    {
        var p = GetProcAddress(_module, name);
        return p != IntPtr.Zero ? Marshal.GetDelegateForFunctionPointer<T>(p) : null;
    }

    private static string ExtractEmbeddedDll()
    {
        using var stream = typeof(NativeAudioBridge).Assembly.GetManifestResourceStream(ResourceName);
        if (stream == null)
        {
            Warn($"Embedded resource {ResourceName} not found");
            return null;
        }

        var bytes = new byte[stream.Length];
        for (var off = 0; off < bytes.Length;)
        {
            var n = stream.Read(bytes, off, bytes.Length - off);
            if (n <= 0) break;
            off += n;
        }

        var pkgRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
        var dir = Path.Combine(pkgRoot, "UserData", "SinmaiDualSide");
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, ResourceName);

        if (File.Exists(target))
        {
            try
            {
                var existing = File.ReadAllBytes(target);
                if (existing.Length == bytes.Length && BytesEqual(existing, bytes))
                    return target;
            }
            catch { /* try overwrite or fallback path */ }
        }

        try
        {
            File.WriteAllBytes(target, bytes);
            return target;
        }
        catch
        {
            // If locked by an already-running peer process, reuse it directly if present.
            if (File.Exists(target)) return target;
            throw;
        }
    }

    private static bool BytesEqual(byte[] a, byte[] b)
    {
        for (var i = 0; i < a.Length; i++)
            if (a[i] != b[i]) return false;
        return true;
    }

    private static void Log(string msg)
    {
        if (SidecarRole.IsSidecar) SidecarRole.Log(msg);
        else MelonLogger.Msg($"[DualSide] {msg}");
    }

    private static void Warn(string msg)
    {
        if (SidecarRole.IsSidecar) SidecarRole.Warn(msg);
        else MelonLogger.Warning($"[DualSide] {msg}");
    }
}