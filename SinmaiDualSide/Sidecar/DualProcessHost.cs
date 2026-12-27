using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using AMDaemon;
using HarmonyLib;
using MAI2.Util;
using Manager;
using MelonLoader;
using Process;
using SinmaiDualSide.Audio;
using SinmaiDualSide.Core;
using UnityEngine;
using Object = UnityEngine.Object;

namespace SinmaiDualSide.Sidecar;

// Orchestrates dual-process split/rejoin from the Host process: spawns a standby Sidecar process,
// hands off 2P credit state behind the MusicSelect curtain, isolates 1P audio/input/rendering, and re-merges on Rejoin.
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class DualProcessHost
{
    private static readonly AccessTools.FieldRef<ProcessManager, LinkedList<ProcessManager.ProcessControle>> ProcessList =
        AccessTools.FieldRefAccess<ProcessManager, LinkedList<ProcessManager.ProcessControle>>("_processList");
    private static readonly System.Reflection.FieldInfo MainSeqField = AccessTools.Field(typeof(MusicSelectProcess), "_mainSequence");
    private static readonly System.Reflection.FieldInfo SubSeqField = AccessTools.Field(typeof(MusicSelectProcess), "_currentPlayerSubSequence");

    private static SidecarIpcLink _link;
    private static System.Diagnostics.Process _sidecarProc;
    private static bool _sidecarExitLogged;
    private static ProcessDataContainer _boxA;
    private static Transform _right, _hiddenA, _cover;
    private static FadeProcess _partFade;
    private static bool _sidecarReady;
    private static bool _bootSynced;
    private static bool _splitActive;
    private static bool _partPending;
    private static bool _rejoinPending;
    private static float _nextHeartbeatAt;
    private static float _nextRectSyncAt;
    private static SidecarWindow.Rect _lastRect;

    internal static bool IsSplit => _splitActive;
    internal static bool IsPartPending => _partPending;
    internal static bool IsSidecarReady => _sidecarReady;
    internal static SideSnapshot.HeartbeatPayload PeerState { get; private set; }
    internal static DualSidePeerState PublicPeerState { get; private set; }

    internal static void StartSidecar(ProcessDataContainer boxA)
    {
        if (_link != null) return;
        _boxA = boxA;
        _right = boxA.RightMonitor;
        _link = new SidecarIpcLink(isServer: true, SidecarRole.Port);
        _link.Start();

        try
        {
            var released = SidecarWindow.ReleaseUnitySingleInstanceMutex();
            MelonLogger.Msg($"[DualSide] Released {released} Unity SingleInstanceMutex handle(s)");

            var exePath = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName;
            if (string.IsNullOrEmpty(exePath)) return;
            var workDir = Path.GetDirectoryName(exePath) ?? Environment.CurrentDirectory;
            var optRoot = string.Empty;
            try { optRoot = AppImage.OptionMountRootPath ?? string.Empty; } catch { /* ignore */ }

            SidecarWindow.TryGetRightMonitorScreenRect(out _lastRect);
            var sideW = _lastRect.Width > 0 ? _lastRect.Width : 1080;
            var sideH = _lastRect.Height > 0 ? _lastRect.Height : 1920;
            var baseDir = EnsureSidecarBaseDir(workDir);

            var baseArg = baseDir.IndexOf(' ') >= 0 ? $"\"--melonloader.basedir={baseDir}\"" : $"--melonloader.basedir={baseDir}";
            var args = $"-screen-fullscreen 0 -popupwindow -screen-width {sideW} -screen-height {sideH} -silent-crashes --melonloader.hideconsole --melonloader.disablestartscreen {baseArg} --dual-sidecar --dual-port {SidecarRole.Port} --dual-host-pid {System.Diagnostics.Process.GetCurrentProcess().Id}";
            if (SidecarAmDaemonStub.ActualAudioChannels > 0) args += $" --dual-audio-ch {SidecarAmDaemonStub.ActualAudioChannels}";
            if (!string.IsNullOrEmpty(optRoot)) args += $" --dual-option-root \"{optRoot}\"";
            if (SidecarRole.StartVisible) args += " --dual-visible";

            var pid = SidecarWindow.SpawnHiddenProcess(exePath, args, workDir);
            if (pid > 0)
            {
                try { _sidecarProc = System.Diagnostics.Process.GetProcessById(pid); }
                catch { _sidecarProc = null; }
                if (!SidecarRole.StartVisible)
                    SidecarWindow.HideProcessWindowEarly(pid, () => _splitActive || _sidecarProc == null || _sidecarProc.HasExited);
            }
            MelonLogger.Msg($"[DualSide] Spawned Sidecar PID={pid} ({sideW}x{sideH}, port={SidecarRole.Port})");
        }
        catch (Exception ex)
        {
            MelonLogger.Error($"[DualSide] Failed to spawn Sidecar: {ex}");
        }
    }

    internal static void Part(FadeProcess fade, Transform curtain)
    {
        if (_link == null || !_sidecarReady)
        {
            MelonLogger.Warning("[DualSide] Sidecar not ready yet; cannot split");
            return;
        }

        var sw = Stopwatch.StartNew();
        SidecarWindow.TryGetRightMonitorScreenRect(out _lastRect);
        var seatBytes = SideSnapshot.CaptureSeat(1, _lastRect.Left, _lastRect.Top, _lastRect.Width, _lastRect.Height);

        _hiddenA = MakeHidden(_right);
        for (var i = _right.childCount - 1; i >= 0; i--)
            if (_right.GetChild(i) != curtain) _right.GetChild(i).SetParent(_hiddenA, false);
        _boxA.RightMonitor = _hiddenA;
        _cover = curtain;
        _partFade = fade;
        _partPending = true;
        _splitActive = true;
        SplitGuards.BeginPartFade(fade);

        SideSound.Split(true);
        try { if (WebCamManager.IsPlaying()) WebCamManager.Stop(); }
        catch { /* ignore */ }
        SideInput.SetMaskSeat1(true);

        EmptySeat(1);
        Tell(_boxA, ProcessType.CommonProcess, 20000);
        Tell(_boxA, ProcessType.PleaseWaitProcess, 20006);

        _link.Send(IpcMsgType.PartBegin, seatBytes);
        MelonLogger.Msg($"[DualSide] Parted -> sent SeatPayload ({seatBytes.Length} B in {sw.ElapsedMilliseconds}ms)");
        DualSideApi.RaiseSplitEntered();
    }

    internal static void AbortToSingle()
    {
        if (!_splitActive) return;
        _link?.Send(IpcMsgType.RejoinRequest);
        RestoreHostRightMonitor(withCredit: false, DualSideSplitExitReason.Aborted);
    }

    private static Action _onRejoinApplied;

    internal static void RequestRejoin(Action onApplied = null)
    {
        if (!_splitActive || _rejoinPending || _link == null) return;
        _rejoinPending = true;
        _onRejoinApplied = onApplied;
        _link.Send(IpcMsgType.RejoinRequest);
        MelonLogger.Msg("[DualSide] Requested Rejoin from Sidecar");
    }

    internal static void SendRemoteInput(int kind, int code, int frames = 3)
    {
        if (_link == null || !_splitActive) return;
        var payload = new SideSnapshot.RemoteInputPayload { Kind = kind, Code = code, Frames = frames };
        _link.Send(IpcMsgType.RemoteInput, ObjectGraphCodec.Serialize(payload));
    }

    internal static bool SendModMessage(byte[] frame)
    {
        if (_link == null || !_link.IsConnected) return false;
        _link.Send(IpcMsgType.ModMessage, frame);
        return true;
    }

    internal static void Tick()
    {
        if (_link == null) return;

        while (_link.TryReceive(out var pkt)) HandlePacket(pkt);

        if (_sidecarProc != null && !_sidecarExitLogged && _sidecarProc.HasExited)
        {
            _sidecarExitLogged = true;
            _sidecarReady = false;
            MelonLogger.Error($"[DualSide] Sidecar process exited unexpectedly (exitCode={_sidecarProc.ExitCode})");
            if (_splitActive) RestoreHostRightMonitor(withCredit: false, DualSideSplitExitReason.Aborted);
        }

        if (_sidecarReady && !_bootSynced)
        {
            _bootSynced = true;
            SidecarWindow.TryGetRightMonitorScreenRect(out _lastRect);
            var bootBytes = SideSnapshot.CaptureBootSync(_lastRect.Left, _lastRect.Top, _lastRect.Width, _lastRect.Height);
            _link.Send(IpcMsgType.BootSync, bootBytes);
            MelonLogger.Msg($"[DualSide] Sent BootSync ({bootBytes.Length} B, rightRect={_lastRect.Left},{_lastRect.Top} {_lastRect.Width}x{_lastRect.Height})");
        }

        SidecarWindow.UpdateSchedulingPriority(SidePhaseTracker.PhaseOf(0) == DualSidePhase.Game && UnityEngine.Scripting.GarbageCollector.GCMode == UnityEngine.Scripting.GarbageCollector.Mode.Disabled,
            PeerState?.InSong ?? false);
        var now = Time.unscaledTime;
        if (_splitActive && now >= _nextRectSyncAt)
        {
            _nextRectSyncAt = now + 0.5f;
            if (SidecarWindow.TryGetRightMonitorScreenRect(out var rc)
                && (rc.Left != _lastRect.Left || rc.Top != _lastRect.Top || rc.Width != _lastRect.Width || rc.Height != _lastRect.Height))
            {
                _lastRect = rc;
                var buf = new byte[16];
                Buffer.BlockCopy(BitConverter.GetBytes(rc.Left), 0, buf, 0, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(rc.Top), 0, buf, 4, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(rc.Width), 0, buf, 8, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(rc.Height), 0, buf, 12, 4);
                _link.Send(IpcMsgType.WindowSync, buf);
            }
        }

        if (_splitActive && now >= _nextHeartbeatAt)
        {
            _nextHeartbeatAt = now + 0.1f;
            SendHostHeartbeat();
        }
    }

    internal static void Shutdown()
    {
        if (_link != null)
        {
            _link.Send(IpcMsgType.Shutdown);
            Thread.Sleep(100);
            _link.Dispose();
            _link = null;
        }
        try
        {
            if (_sidecarProc != null && !_sidecarProc.HasExited)
            {
                if (!_sidecarProc.WaitForExit(1500))
                    _sidecarProc.Kill();
            }
        }
        catch { /* ignore */ }
        _sidecarProc = null;
        _splitActive = false;
        _sidecarReady = false;
    }

    private static void HandlePacket(IpcPacket pkt)
    {
        try
        {
            switch (pkt.Type)
            {
                case IpcMsgType.Hello:
                    var wasReady = _sidecarReady;
                    _sidecarReady = true;
                    var pid = pkt.Payload.Length >= 4 ? BitConverter.ToInt32(pkt.Payload, 0) : -1;
                    MelonLogger.Msg($"[DualSide] Sidecar connected & READY (pid={pid})");
                    if (!wasReady) DualSideApi.RaiseSidecarReady();
                    break;

                case IpcMsgType.PartReady:
                    _partPending = false;
                    _partFade = null;
                    SplitGuards.ClearPartFade();
                    MelonLogger.Msg("[DualSide] Sidecar PartReady confirmed (dual-process split active)");
                    break;

                case IpcMsgType.Heartbeat:
                    PeerState = ObjectGraphCodec.Deserialize(pkt.Payload) as SideSnapshot.HeartbeatPayload;
                    PublicPeerState = PeerState != null ? new DualSidePeerState(PeerState) : null;
                    break;

                case IpcMsgType.RejoinRequest:
                    SideChoice.TriggerHostRejoinFromRemote(_boxA);
                    break;

                case IpcMsgType.RejoinPayload:
                    CompleteRejoin(pkt.Payload);
                    break;

                case IpcMsgType.SideEnded:
                    MelonLogger.Msg("[DualSide] Sidecar reported 2P credit ended");
                    RestoreHostRightMonitor(withCredit: false, DualSideSplitExitReason.SideEnded);
                    break;

                case IpcMsgType.ModMessage:
                    DualSideApi.DispatchModMessage(pkt.Payload);
                    break;
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Error($"[DualSide] HandlePacket({pkt.Type}) failed: {ex}");
        }
    }

    private static void CompleteRejoin(byte[] seatBytes)
    {
        SideSnapshot.ApplySeat(seatBytes, seat: 1, overwriteScalars: false);
        RestoreHostRightMonitor(withCredit: true, DualSideSplitExitReason.Rejoined);
        Tell(_boxA, ProcessType.CommonProcess, 20000);
        Tell(_boxA, ProcessType.PleaseWaitProcess, 20006);
        MelonLogger.Msg("[DualSide] Rejoined 2P credit back into Host");
        var cb = _onRejoinApplied;
        _onRejoinApplied = null;
        cb?.Invoke();
    }

    private static void RestoreHostRightMonitor(bool withCredit, DualSideSplitExitReason reason)
    {
        var wasSplit = _splitActive;
        _splitActive = false;
        _partPending = false;
        _rejoinPending = false;
        PeerState = null;
        PublicPeerState = null;
        SplitGuards.ClearPartFade();

        SideInput.SetMaskSeat1(false);
        SideSound.Split(false);

        if (_boxA != null && _right != null)
        {
            _boxA.RightMonitor = _right;
            if (_hiddenA != null)
            {
                for (var i = _hiddenA.childCount - 1; i >= 0; i--)
                    _hiddenA.GetChild(i).SetParent(_right, false);
                Object.Destroy(_hiddenA.gameObject);
            }
        }
        _hiddenA = null;
        _cover = null;
        _partFade = null;
        if (!withCredit) EmptySeat(1);
        if (wasSplit) DualSideApi.RaiseSplitExited(reason);
    }

    private static void SendHostHeartbeat()
    {
        var choosing = false;
        if (_boxA?.processManager != null)
        {
            foreach (var ctrl in ProcessList(_boxA.processManager))
            {
                if (ctrl.State == ProcessManager.ProcessState.Update && ctrl.Process is MusicSelectProcess msp
                    && MainSeqField?.GetValue(msp)?.ToString() == "Update")
                {
                    var pages = (MusicSelectProcess.SubSequence[])SubSeqField.GetValue(msp);
                    choosing = pages[0] is MusicSelectProcess.SubSequence.Music or MusicSelectProcess.SubSequence.Genre && !msp.IsInputLocking(0);
                    break;
                }
            }
        }
        var am = SingletonStateMachine<AmManager, AmManager.EState>.Instance;
        var op = Singleton<OperationManager>.Instance;
        var hb = new SideSnapshot.HeartbeatPayload
        {
            Phase = (int)SidePhaseTracker.PhaseOf(0),
            TrackNumber = GameManager.MusicTrackNumber,
            ScoreListCount = Singleton<GamePlayManager>.Instance.GetScoreListCount(),
            MaxTrackCount = GameManager.GetMaxTrackCount(),
            FreedomMs = GameManager.IsFreedomMode ? GameManager.GetFreedomModeMSec() : 0L,
            InSong = SidePhaseTracker.PhaseOf(0) == DualSidePhase.Game && UnityEngine.Scripting.GarbageCollector.GCMode == UnityEngine.Scripting.GarbageCollector.Mode.Disabled,
            ChoosingMusic = choosing,
            IsEntry = Singleton<UserDataManager>.Instance.GetUserData(0)?.IsEntry ?? false,
            IsOnline = op != null && op.IsAliveServer,
            CreditNow = am?.Credit?.NowCredit ?? 0,
            CreditRemain = am?.Credit?.Remain ?? 0,
            CoinToCredit = am?.Credit?.CoinToCredit ?? 1,
            CreditFreePlay = am?.Credit?.IsFreePlay() ?? false
        };
        _link?.Send(IpcMsgType.Heartbeat, ObjectGraphCodec.Serialize(hb));
    }

    private static string EnsureSidecarBaseDir(string pkgRoot)
    {
        var baseDir = Path.Combine(pkgRoot, "UserData", "SinmaiDualSide", "SidecarBase");
        var mlDir = Path.Combine(baseDir, "MelonLoader");
        Directory.CreateDirectory(mlDir);
        Directory.CreateDirectory(Path.Combine(mlDir, "Logs"));

        foreach (var sub in new[] { "UserLibs", "UserData" })
            EnsureJunction(Path.Combine(baseDir, sub), Path.Combine(pkgRoot, sub));
        foreach (var sub in new[] { "Dependencies", "Managed", "net35", "net6" })
            EnsureJunction(Path.Combine(mlDir, sub), Path.Combine(pkgRoot, "MelonLoader", sub));

        SyncWhitelistedModsAndPlugins(pkgRoot, baseDir);
        return baseDir;
    }

    private static void SyncWhitelistedModsAndPlugins(string pkgRoot, string baseDir)
    {
        var hostModsDir = Path.GetFullPath(Path.Combine(pkgRoot, "Mods"));
        var hostPluginsDir = Path.GetFullPath(Path.Combine(pkgRoot, "Plugins"));
        var sidecarModsDir = Path.Combine(baseDir, "Mods");
        var sidecarPluginsDir = Path.Combine(baseDir, "Plugins");

        var allowedMods = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var allowedPlugins = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var selfAsm = typeof(SinmaiDualSideMod).Assembly;
        if (!string.IsNullOrEmpty(selfAsm.Location) && TryGetRelativePath(hostModsDir, selfAsm.Location, out var selfRel))
            allowedMods[selfRel] = Path.GetFullPath(selfAsm.Location);

        foreach (var ma in MelonAssembly.LoadedAssemblies)
        {
            if (ma?.Assembly == null || string.IsNullOrEmpty(ma.Location) || ma.Assembly == selfAsm) continue;
            var fullLoc = Path.GetFullPath(ma.Location);
            Dictionary<string, string> targetMap = null;
            string rel = null;
            if (TryGetRelativePath(hostModsDir, fullLoc, out rel)) targetMap = allowedMods;
            else if (TryGetRelativePath(hostPluginsDir, fullLoc, out rel)) targetMap = allowedPlugins;
            if (targetMap == null || string.IsNullOrEmpty(rel)) continue;

            var support = ma.Assembly.GetCustomAttribute<DualSideSupportAttribute>();
            if (support is { Mode: SidecarSupportMode.HostAndSidecar })
            {
                targetMap[rel] = fullLoc;
                MelonLogger.Msg($"[DualSide] Sidecar whitelist ALLOW: {rel} (HostAndSidecar)");
            }
            else if (support != null)
            {
                MelonLogger.Msg($"[DualSide] Sidecar whitelist SKIP: {rel} (declared HostOnly)");
            }
            else
            {
                MelonLogger.Msg($"[DualSide] Sidecar whitelist SKIP: {rel} (no [DualSideSupport])");
            }
        }

        SyncDirectoryFiles(sidecarModsDir, allowedMods);
        SyncDirectoryFiles(sidecarPluginsDir, allowedPlugins);
    }

    private static void SyncDirectoryFiles(string targetDir, Dictionary<string, string> allowedRelToSrc)
    {
        if (!EnsureRealDirectory(targetDir)) return;

        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rel in allowedRelToSrc.Keys)
            expected.Add(Path.GetFullPath(Path.Combine(targetDir, rel)));

        foreach (var existing in Directory.GetFiles(targetDir, "*", SearchOption.AllDirectories))
        {
            var full = Path.GetFullPath(existing);
            if (!expected.Contains(full))
            {
                try { File.Delete(full); }
                catch (Exception ex) { MelonLogger.Warning($"[DualSide] Failed to clean stale sidecar file {full}: {ex.Message}"); }
            }
        }

        foreach (var dir in Directory.GetDirectories(targetDir, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length))
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(dir).Any())
                    Directory.Delete(dir, recursive: false);
            }
            catch { /* ignore */ }
        }

        foreach (var kv in allowedRelToSrc)
        {
            var dst = Path.Combine(targetDir, kv.Key);
            var parent = Path.GetDirectoryName(dst);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            try
            {
                var srcInfo = new FileInfo(kv.Value);
                if (File.Exists(dst))
                {
                    var dstInfo = new FileInfo(dst);
                    if (dstInfo.Length == srcInfo.Length && dstInfo.LastWriteTimeUtc == srcInfo.LastWriteTimeUtc)
                        continue;
                }
                File.Copy(kv.Value, dst, overwrite: true);
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[DualSide] Failed to stage sidecar file {kv.Key}: {ex.Message}");
            }
        }
    }

    private static bool EnsureRealDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                var attrs = File.GetAttributes(dir);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    // Remove only the old junction reparse point itself via Win32 RemoveDirectoryW
                    // (Unity 2018.4's Mono Directory.Delete throws UnauthorizedAccessException on junctions).
                    if (!SidecarWindow.TryRemoveEmptyOrJunctionDir(dir))
                        Directory.Delete(dir, recursive: false);
                    MelonLogger.Msg($"[DualSide] Replaced legacy junction with isolated whitelist dir: {dir}");
                }
            }
            Directory.CreateDirectory(dir);
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
            {
                MelonLogger.Error($"[DualSide] Refusing to modify reparse point directory: {dir}");
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            MelonLogger.Error($"[DualSide] EnsureRealDirectory failed for {dir}: {ex.Message}");
            return false;
        }
    }

    private static bool TryGetRelativePath(string rootDir, string filePath, out string relativePath)
    {
        relativePath = null;
        var normRoot = rootDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var normFile = Path.GetFullPath(filePath);
        if (!normFile.StartsWith(normRoot, StringComparison.OrdinalIgnoreCase)) return false;
        relativePath = normFile.Substring(normRoot.Length);
        return relativePath.Length > 0;
    }

    private static void EnsureJunction(string linkPath, string targetPath)
    {
        if (Directory.Exists(linkPath) || !Directory.Exists(targetPath)) return;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var p = System.Diagnostics.Process.Start(psi);
            p?.WaitForExit(3000);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[DualSide] Junction failed {linkPath} -> {targetPath}: {ex.Message}");
        }
    }

    private static Transform MakeHidden(Transform real)
    {
        var spot = new GameObject("SinmaiDualSide.UnseenA") { layer = real.gameObject.layer }.transform;
        spot.SetParent(real.parent, false);
        spot.localPosition = real.localPosition;
        spot.localRotation = real.localRotation;
        spot.localScale = Vector3.zero;
        return spot;
    }

    private static void EmptySeat(int seat)
    {
        var user = Singleton<UserDataManager>.Instance.GetUserData(seat);
        if (user == null) return;
        user.SetEntry(false);
        user.Initialize();
        Singleton<UserDataManager>.Instance.SetDefault(seat);
        Singleton<NetDataManager>.Instance.GetNetUserData(seat)?.Clear();
    }

    private static void Tell(ProcessDataContainer box, ProcessType to, int what, params object[] args) =>
        box.processManager.SendMessage(new Message(to, (ushort)what, args));
}