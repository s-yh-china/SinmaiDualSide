using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using AMDaemon;
using MAI2.Util;
using Manager;
using MelonLoader;
using Process;
using Process.AdvertiseCommercial;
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
    private static SidecarIpcLink _link;
    private static System.Diagnostics.Process _sidecarProc;
    private static bool _sidecarExitLogged;
    private static ProcessDataContainer _boxA;
    private static Transform _right, _hiddenA;
    private static bool _bootSynced;
    private static bool _rejoinPending;
    private static bool _pendingSideEndedRestore;
    private static float _nextHeartbeatAt;
    private static float _nextRectSyncAt;
    private static SidecarWindow.Rect _lastRect;

    internal static ProcessDataContainer HostBox => _boxA;
    internal static bool IsSplit { get; private set; }
    internal static bool IsPartPending { get; private set; }
    internal static bool IsSidecarReady { get; private set; }
    internal static SideSnapshot.HeartbeatPayload PeerState { get; private set; }
    internal static DualSidePeerState PublicPeerState { get; private set; }

    internal static void StartSidecar(ProcessDataContainer boxA)
    {
        if (_link != null) return;
        _boxA = boxA;
        _right = boxA.RightMonitor;
        SidecarInputBridge.InitHost();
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
            if (!string.IsNullOrEmpty(optRoot)) args += $" --dual-option-root \"{optRoot}\"";
            if (SidecarRole.StartVisible) args += " --dual-visible";

            var pid = SidecarWindow.SpawnHiddenProcess(exePath, args, workDir);
            if (pid > 0)
            {
                try { _sidecarProc = System.Diagnostics.Process.GetProcessById(pid); }
                catch { _sidecarProc = null; }
                if (!SidecarRole.StartVisible)
                    SidecarWindow.HideProcessWindowEarly(pid, () => IsSplit || _sidecarProc == null || _sidecarProc.HasExited);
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
        if (_link == null || !IsSidecarReady)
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
        IsPartPending = true;
        IsSplit = true;
        SplitGuards.BeginPartFade(fade);

        SideSound.Split(true);
        try { if (WebCamManager.IsPlaying()) WebCamManager.Stop(); }
        catch { /* ignore */ }
        SideInput.SetMaskSeat1(true);

        GameHandles.EmptySeat(1);
        Tell(_boxA, ProcessType.CommonProcess, 20000);
        Tell(_boxA, ProcessType.PleaseWaitProcess, 20006);

        _link.Send(IpcMsgType.PartBegin, seatBytes);
        MelonLogger.Msg($"[DualSide] Parted -> sent SeatPayload ({seatBytes.Length} B in {sw.ElapsedMilliseconds}ms)");
        DualSideApi.RaiseSplitEntered();
    }

    // Wakes Sidecar into 2P Advertise while Host's 1P keeps playing uninterrupted (used by 1P-solo idle right plate).
    internal static void OpenSidecarStandalone()
    {
        if (_link == null || !IsSidecarReady || IsSplit)
        {
            MelonLogger.Warning("[DualSide] Cannot open standalone Sidecar (not ready or already split)");
            return;
        }

        SidecarWindow.TryGetRightMonitorScreenRect(out _lastRect);
        _hiddenA = MakeHidden(_right);
        for (var i = _right.childCount - 1; i >= 0; i--)
            _right.GetChild(i).SetParent(_hiddenA, false);
        _boxA.RightMonitor = _hiddenA;
        IsPartPending = true;
        IsSplit = true;

        SideSound.Split(true);
        try { if (WebCamManager.IsPlaying()) WebCamManager.Stop(); }
        catch { /* ignore */ }
        SideInput.SetMaskSeat1(true);

        var rectBuf = new byte[16];
        Buffer.BlockCopy(BitConverter.GetBytes(_lastRect.Left), 0, rectBuf, 0, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(_lastRect.Top), 0, rectBuf, 4, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(_lastRect.Width), 0, rectBuf, 8, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(_lastRect.Height), 0, rectBuf, 12, 4);
        _link.Send(IpcMsgType.StandaloneOpen, rectBuf);
        MelonLogger.Msg("[DualSide] Opened Sidecar into standalone 2P Advertise");
        DualSideApi.RaiseSplitEntered();
    }

    // Moves 2P's solo session into Sidecar while Host transitions to Advertise for 1P independent entry.
    internal static void PartToHostAdvertise(FadeProcess fade, Transform curtain)
    {
        if (_link == null || !IsSidecarReady || IsSplit)
        {
            MelonLogger.Warning("[DualSide] Sidecar not ready yet; cannot split 2P solo");
            return;
        }

        var sw = Stopwatch.StartNew();
        SidecarWindow.TryGetRightMonitorScreenRect(out _lastRect);
        var seatBytes = SideSnapshot.CaptureSeat(1, _lastRect.Left, _lastRect.Top, _lastRect.Width, _lastRect.Height);

        _hiddenA = MakeHidden(_right);
        for (var i = _right.childCount - 1; i >= 0; i--)
            if (_right.GetChild(i) != curtain) _right.GetChild(i).SetParent(_hiddenA, false);
        _boxA.RightMonitor = _hiddenA;
        IsPartPending = true;
        IsSplit = true;
        SplitGuards.BeginPartFade(fade);

        SideSound.Split(true);
        try { if (WebCamManager.IsPlaying()) WebCamManager.Stop(); }
        catch { /* ignore */ }
        SideInput.SetMaskSeat1(true);

        GameHandles.EmptySeat(1);
        Tell(_boxA, ProcessType.PleaseWaitProcess, 20000);

        _link.Send(IpcMsgType.PartBegin, seatBytes);
        MelonLogger.Msg($"[DualSide] Parted 2P solo to Sidecar (Host -> Advertise, {seatBytes.Length} B in {sw.ElapsedMilliseconds}ms)");
        DualSideApi.RaiseSplitEntered();
    }

    internal static void AbortToSingle()
    {
        if (!IsSplit) return;
        _link?.Send(IpcMsgType.RejoinRequest);
        RestoreHostRightMonitor(withCredit: false, DualSideSplitExitReason.Aborted);
    }

    private static Action _onRejoinApplied;

    internal static void RequestRejoin(Action onApplied = null)
    {
        if (!IsSplit || _rejoinPending || _link == null) return;
        _rejoinPending = true;
        _onRejoinApplied = onApplied;
        _link.Send(IpcMsgType.RejoinRequest);
        MelonLogger.Msg("[DualSide] Requested Rejoin from Sidecar");
    }

    internal static void SendRemoteInput(int kind, int code, int frames = 3)
    {
        if (_link == null || !IsSplit) return;
        var payload = new SideSnapshot.RemoteInputPayload { Kind = kind, Code = code, Frames = frames };
        _link.Send(IpcMsgType.RemoteInput, ObjectGraphCodec.Serialize(payload));
    }

    internal static bool SendModMessage(byte[] frame)
    {
        if (_link is not { IsConnected: true }) return false;
        _link.Send(IpcMsgType.ModMessage, frame);
        return true;
    }

    internal static void SendHeartbeatNow()
    {
        if (!IsSplit || _link == null) return;
        _nextHeartbeatAt = Time.unscaledTime + 0.1f;
        SendHostHeartbeat();
    }

    internal static void Tick()
    {
        if (_link == null) return;

        while (_link.TryReceive(out var pkt)) HandlePacket(pkt);

        if (_sidecarProc != null && !_sidecarExitLogged && _sidecarProc.HasExited)
        {
            _sidecarExitLogged = true;
            IsSidecarReady = false;
            MelonLogger.Error($"[DualSide] Sidecar process exited unexpectedly (exitCode={_sidecarProc.ExitCode})");
            if (IsSplit) RestoreHostRightMonitor(withCredit: false, DualSideSplitExitReason.Aborted);
        }

        if (IsSidecarReady && !_bootSynced)
        {
            _bootSynced = true;
            SidecarWindow.TryGetRightMonitorScreenRect(out _lastRect);
            var bootBytes = SideSnapshot.CaptureBootSync(_lastRect.Left, _lastRect.Top, _lastRect.Width, _lastRect.Height);
            _link.Send(IpcMsgType.BootSync, bootBytes);
            MelonLogger.Msg($"[DualSide] Sent BootSync ({bootBytes.Length} B, rightRect={_lastRect.Left},{_lastRect.Top} {_lastRect.Width}x{_lastRect.Height})");
        }

        SidecarWindow.UpdateSchedulingPriority(GameHandles.IsInSong(0), PeerState?.InSong ?? false);
        SidecarServiceProxy.HostTick(_boxA, _link);

        if (_pendingSideEndedRestore && !GameHandles.IsInSong(0))
        {
            _pendingSideEndedRestore = false;
            RestoreHostRightMonitor(withCredit: false, DualSideSplitExitReason.SideEnded);
        }

        var now = Time.unscaledTime;
        if (IsSplit && now >= _nextRectSyncAt)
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

        if (IsSplit && now >= _nextHeartbeatAt)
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
            if (_sidecarProc is { HasExited: false })
            {
                if (!_sidecarProc.WaitForExit(1500))
                    _sidecarProc.Kill();
            }
        }
        catch { /* ignore */ }
        _sidecarProc = null;
        IsSplit = false;
        IsSidecarReady = false;
        SidecarInputBridge.Dispose();
    }

    private static void HandlePacket(IpcPacket pkt)
    {
        try
        {
            switch (pkt.Type)
            {
                case IpcMsgType.Hello:
                    var wasReady = IsSidecarReady;
                    IsSidecarReady = true;
                    var pid = pkt.Payload.Length >= 4 ? BitConverter.ToInt32(pkt.Payload, 0) : -1;
                    MelonLogger.Msg($"[DualSide] Sidecar connected & READY (pid={pid})");
                    if (!wasReady) DualSideApi.RaiseSidecarReady();
                    break;

                case IpcMsgType.PartReady:
                    IsPartPending = false;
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
                    MelonLogger.Msg("[DualSide] Sidecar reported 2P session ended");
                    if (GameHandles.IsInSong(0)) _pendingSideEndedRestore = true;
                    else RestoreHostRightMonitor(withCredit: false, DualSideSplitExitReason.SideEnded);
                    break;

                case IpcMsgType.AimeControl:
                    SidecarServiceProxy.HostHandleAimeControl(pkt.Payload, _boxA, _link);
                    break;

                case IpcMsgType.CreditPayRequest:
                    SidecarServiceProxy.HostHandleCreditPay(pkt.Payload, _link);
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
        if (!IsSplit || !_rejoinPending) return;
        var cb = _onRejoinApplied;
        _onRejoinApplied = null;
        SideSnapshot.ApplySeat(seatBytes, seat: 1, overwriteScalars: false);
        RestoreHostRightMonitor(withCredit: true, DualSideSplitExitReason.Rejoined);
        Tell(_boxA, ProcessType.CommonProcess, 20000);
        Tell(_boxA, ProcessType.PleaseWaitProcess, 20006);
        MelonLogger.Msg("[DualSide] Rejoined 2P credit back into Host");
        cb?.Invoke();
    }

    private static void RestoreHostRightMonitor(bool withCredit, DualSideSplitExitReason reason)
    {
        var wasSplit = IsSplit;
        IsSplit = false;
        IsPartPending = false;
        _rejoinPending = false;
        _pendingSideEndedRestore = false;
        _onRejoinApplied = null;
        PeerState = null;
        PublicPeerState = null;
        SplitGuards.ClearPartFade();
        SidecarServiceProxy.HostReset();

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
        if (!withCredit) GameHandles.EmptySeat(1);
        if (wasSplit) DualSideApi.RaiseSplitExited(reason);
    }

    private static void SendHostHeartbeat()
    {
        var choosing = false;
        var atTitle = false;
        var busyTitle = false;
        if (_boxA?.processManager != null)
        {
            var list = GameHandles.ProcessList(_boxA.processManager);
            atTitle = list.Count == 0;
            foreach (var ctrl in list)
            {
                if (ctrl.State == ProcessManager.ProcessState.Released) continue;
                if (ctrl.State == ProcessManager.ProcessState.Update && ctrl.Process is MusicSelectProcess msp
                    && GameHandles.MusicMainSeq.GetValue(msp)?.ToString() == "Update")
                {
                    var pages = (MusicSelectProcess.SubSequence[])GameHandles.MusicSubSeq.GetValue(msp);
                    choosing = pages[0] is MusicSelectProcess.SubSequence.Music or MusicSelectProcess.SubSequence.Genre && !msp.IsInputLocking(0);
                }
                if (ctrl.Process is FadeProcess) busyTitle = true;
                if (ctrl.Process is AdvertiseProcess or AdvDemoProcess or AdvertiseCommercialProcess) atTitle = true;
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
            InSong = GameHandles.IsInSong(0),
            ChoosingMusic = choosing,
            AtTitle = atTitle,
            BusyTitle = busyTitle,
            IsEntry = Singleton<UserDataManager>.Instance.GetUserData(0)?.IsEntry ?? false,
            IsFreedomMode = GameManager.IsFreedomMode,
            ActiveUserId = SidecarServiceProxy.GetLocalActiveUserId(_boxA, 0),
            IsOnline = op is { IsAliveServer: true },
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

        SyncSidecarModsAndPlugins(pkgRoot, baseDir);
        return baseDir;
    }

    // Stages all Host Mods/Plugins into SidecarBase so visual/content mods stay synchronized between 1P and 2P,
    // excluding only assemblies that explicitly declare [assembly: DualSideSupport(SidecarSupportMode.HostOnly)].
    private static void SyncSidecarModsAndPlugins(string pkgRoot, string baseDir)
    {
        var hostModsDir = Path.GetFullPath(Path.Combine(pkgRoot, "Mods"));
        var hostPluginsDir = Path.GetFullPath(Path.Combine(pkgRoot, "Plugins"));
        var sidecarModsDir = Path.Combine(baseDir, "Mods");
        var sidecarPluginsDir = Path.Combine(baseDir, "Plugins");

        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var selfAsm = typeof(SinmaiDualSideMod).Assembly;
        foreach (var ma in MelonAssembly.LoadedAssemblies)
        {
            if (ma?.Assembly == null || string.IsNullOrEmpty(ma.Location) || ma.Assembly == selfAsm) continue;
            var fullLoc = Path.GetFullPath(ma.Location);
            switch (ma.Assembly.GetCustomAttribute<DualSideSupportAttribute>()?.Mode)
            {
                case SidecarSupportMode.HostOnly:
                    excluded.Add(fullLoc);
                    MelonLogger.Msg($"[DualSide] Sidecar skipping HostOnly mod: {Path.GetFileName(fullLoc)}");
                    break;
                case SidecarSupportMode.HostAndSidecar:
                    MelonLogger.Msg($"[DualSide] Sidecar-aware mod detected: {Path.GetFileName(fullLoc)} (HostAndSidecar)");
                    break;
            }
        }

        SyncFolderExceptExcluded(hostModsDir, sidecarModsDir, excluded);
        SyncFolderExceptExcluded(hostPluginsDir, sidecarPluginsDir, excluded);
    }

    private static void SyncFolderExceptExcluded(string srcDir, string dstDir, HashSet<string> excludedFiles)
    {
        if (!EnsureRealDirectory(dstDir)) return;
        if (!Directory.Exists(srcDir)) return;

        // Junction subdirectories (e.g. Mods/CreatorMode) so companion asset folders stay shared.
        var expectedSubDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sub in Directory.GetDirectories(srcDir))
        {
            var name = Path.GetFileName(sub);
            var dstSub = Path.Combine(dstDir, name);
            expectedSubDirs.Add(Path.GetFullPath(dstSub));
            EnsureJunction(dstSub, sub);
        }

        // Remove stale subdirectories/junctions no longer present in srcDir.
        foreach (var existingSub in Directory.GetDirectories(dstDir))
        {
            if (expectedSubDirs.Contains(Path.GetFullPath(existingSub))) continue;
            try
            {
                if (!SidecarWindow.TryRemoveEmptyOrJunctionDir(existingSub))
                    Directory.Delete(existingSub, recursive: true);
            }
            catch { /* ignore */ }
        }

        var expectedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var srcFile in Directory.GetFiles(srcDir))
        {
            var fullSrc = Path.GetFullPath(srcFile);
            if (excludedFiles.Contains(fullSrc)) continue;
            var dstFile = Path.Combine(dstDir, Path.GetFileName(srcFile));
            expectedFiles.Add(Path.GetFullPath(dstFile));
            try
            {
                var srcInfo = new FileInfo(fullSrc);
                if (File.Exists(dstFile))
                {
                    var dstInfo = new FileInfo(dstFile);
                    if (dstInfo.Length == srcInfo.Length && dstInfo.LastWriteTimeUtc == srcInfo.LastWriteTimeUtc)
                        continue;
                }
                File.Copy(fullSrc, dstFile, overwrite: true);
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[DualSide] Failed to stage sidecar file {Path.GetFileName(srcFile)}: {ex.Message}");
            }
        }

        foreach (var existingFile in Directory.GetFiles(dstDir))
        {
            if (expectedFiles.Contains(Path.GetFullPath(existingFile))) continue;
            try { File.Delete(existingFile); }
            catch (Exception ex) { MelonLogger.Warning($"[DualSide] Failed to clean stale sidecar file {existingFile}: {ex.Message}"); }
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
                    MelonLogger.Msg($"[DualSide] Replaced legacy junction with isolated dir: {dir}");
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

    private static void Tell(ProcessDataContainer box, ProcessType to, int what, params object[] args) =>
        box.processManager.SendMessage(new Message(to, (ushort)what, args));
}