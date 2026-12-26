using System.Collections;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Text;
using HarmonyLib;
using MAI2.Util;
using Manager;
using MelonLoader;
using MelonLoader.Utils;
using NotesManager = Manager.NotesManager;
using Type = System.Type;

namespace SinmaiDualSide.Audio;

// Locks each side's note clock to its CRI audio-synced timer so cross-side page stalls do not leave audio/chart drifted.
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class MusicClock
{
    private const int Recent = 15;
    private const double Deadband = 2.0, SlewPerFrame = 0.25, StepAbove = 15.0, GiveUpAbove = 150.0;
    private const double MinStart = 40.0, MaxStart = 250.0;
    private static readonly double Ms = 1000.0 / Stopwatch.Frequency;

    private static FieldInfo _players, _lastPlayBack, _isPlaying, _startGap, _curMsec;
    private static bool _canHold;
    private static readonly double[] Scratch = new double[Recent];

    [PerSide] private static CriAtomExPlayback _playback;
    [PerSide] private static bool _armed, _songHold, _holding;
    [PerSide] private static long _armQpc;
    [PerSide] private static double _target, _natural, _slewed;
    [PerSide] private static int _steps, _recentCount;
    [PerSide] private static string _holdNote;
    [SuppressMessage("ReSharper", "FieldCanBeMadeReadOnly.Local")]
    [PerSide] private static double[] _recentOffsets = new double[Recent];
    private static MusicStartStore _store;

    internal static void Install(HarmonyLib.Harmony h)
    {
        _players = AccessTools.Field(typeof(SoundCtrl), "_players");
        var playerObj = typeof(SoundCtrl).GetNestedType("PlayerObj", BindingFlags.NonPublic);
        _lastPlayBack = playerObj == null ? null : AccessTools.Field(playerObj, "LastPlayBack");
        _isPlaying = AccessTools.Field(typeof(NotesManager), "_isPlaying");
        _startGap = AccessTools.Field(typeof(NotesManager), "_msecStartGap");
        _curMsec = AccessTools.Field(typeof(NotesManager), "_curMSec");
        if (_players == null || _lastPlayBack == null || _isPlaying == null || _startGap == null || _curMsec == null)
        {
            MelonLogger.Warning("[DualSide] MusicClock fields missing; audio sync disabled");
            return;
        }

        h.Patch(AccessTools.Method(typeof(SoundCtrl), "Initialize"),
            prefix: new HarmonyMethod(typeof(MusicClock), nameof(UseAudioSyncedTimer)));
        h.Patch(AccessTools.Method(typeof(SoundManager), nameof(SoundManager.StartMusic)),
            postfix: new HarmonyMethod(typeof(MusicClock), nameof(Arm)));
        h.Patch(AccessTools.DeclaredMethod(typeof(NotesManager), nameof(NotesManager.UpdateTimer), Type.EmptyTypes),
            postfix: new HarmonyMethod(typeof(MusicClock), nameof(Sample)) { priority = Priority.First });

        var storePath = Path.Combine(MelonEnvironment.UserDataDirectory, "SinmaiDualSide", "music-sync.txt");
        _store = new MusicStartStore(storePath);
        MelonLogger.Msg($"[DualSide] MusicClock active ({_store.Describe()})");
    }

    private static void UseAudioSyncedTimer(object __0)
    {
        try
        {
            var add = AccessTools.Method(__0.GetType(), "AddUseSyncTimerPlayerID");
            foreach (var voice in SideSound.MusicVoices) add.Invoke(__0, [voice]);
            _canHold = true;
        }
        catch (Exception ex) { MelonLogger.Warning($"[DualSide] Audio-synced timer unavailable: {ex.Message}"); }
    }

    internal static void Begin()
    {
        _armed = _holding = false;
        _steps = _recentCount = 0;
        _slewed = 0;
        _holdNote = null;
    }

    private static void Arm()
    {
        try
        {
            if (!(bool)_isPlaying.GetValue(null)) return;
            var players = _players.GetValue(Singleton<SoundCtrl>.Instance) as IDictionary;
            var voice = SideSound.MusicVoice;
            var player = players != null && players.Contains(voice) ? players[voice] : null;
            if (player == null) return;
            _playback = (CriAtomExPlayback)_lastPlayBack.GetValue(player);
            _armQpc = Stopwatch.GetTimestamp();
            _armed = true;
            _holding = false;
            _songHold = _canHold;
            _recentCount = 0;
        }
        catch (Exception ex) { _armed = false; MelonLogger.Warning($"[DualSide] MusicClock arm failed: {ex.Message}"); }
    }

    private static void Sample()
    {
        if (!_armed || !_songHold) return;
        try { Hold(_playback.GetTimeSyncedWithAudio()); }
        catch (Exception ex) { _armed = false; MelonLogger.Warning($"[DualSide] MusicClock sample failed: {ex.Message}"); }
    }

    private static void Hold(long audio)
    {
        if (Singleton<GamePlayManager>.Instance.IsPauseGame() || NotesManager.GetAddMSec() <= 0f) return;
        if (audio <= 0)
        {
            if (!_holding && (Stopwatch.GetTimestamp() - _armQpc) * Ms > 3000)
            {
                _canHold = _songHold = false;
                MelonLogger.Warning("[DualSide] MusicClock saw no synced audio time after 3s; disabled for session");
            }
            return;
        }

        double offset = NotesManager.GetCurrentMsec() - audio;
        if (!_holding)
        {
            if (offset is < MinStart or > MaxStart) { StopHold($"start offset {offset:0.0} ms outside {MinStart}-{MaxStart}"); return; }
            _holding = true;
            _natural = offset;
            _target = _store.Songs == 0 ? _natural : _store.Mean;
            Shift(offset - _target);
            _holdNote = $"start {offset:0.0} -> {_target:0.0} ms";
            return;
        }

        _recentOffsets[_recentCount++ % Recent] = offset;
        if (_recentCount < Recent) return;
        Array.Copy(_recentOffsets, Scratch, Recent);
        Array.Sort(Scratch);
        double error = Scratch[Recent / 2] - _target, size = Math.Abs(error);
        if (size > GiveUpAbove) { StopHold($"drift {error:0} ms at {audio / 1000.0:0.0} s"); return; }
        if (size > StepAbove)
        {
            Shift(error);
            _steps++;
            MelonLogger.Msg($"[DualSide] MusicClock stepped {-error:+0.0;-0.0} ms at {audio / 1000.0:0.0} s");
            return;
        }
        if (size <= Deadband) return;
        var step = Math.Sign(error) * Math.Min(size, SlewPerFrame);
        Shift(step);
        _slewed += Math.Abs(step);
    }

    private static void Shift(double delta)
    {
        if (delta == 0) return;
        _startGap.SetValue(null, (float)_startGap.GetValue(null) - (float)delta);
        _curMsec.SetValue(null, NotesManager.GetCurrentMsec() - (float)delta);
        for (var i = 0; i < Recent; i++) _recentOffsets[i] -= delta;
    }

    private static void StopHold(string why)
    {
        _songHold = false;
        MelonLogger.Warning($"[DualSide] MusicClock hold off: {why}");
    }

    internal static void End()
    {
        if (!_armed) return;
        _armed = false;
        if (_holding)
        {
            _store.Add(_natural);
            MelonLogger.Msg($"[DualSide] MusicClock: {_holdNote}, steps={_steps}, slewed={_slewed:0.0}ms; {_store.Describe()}");
        }
    }

    private sealed class MusicStartStore
    {
        private const int Window = 30;
        private readonly string _path;
        internal int Songs { get; private set; }
        internal double Mean { get; private set; }

        internal MusicStartStore(string path)
        {
            _path = path;
            try
            {
                if (!File.Exists(path)) return;
                foreach (var line in File.ReadAllLines(path, Encoding.UTF8))
                {
                    if (line.StartsWith("songs=", StringComparison.Ordinal)
                        && int.TryParse(line.Substring(6), NumberStyles.Integer, CultureInfo.InvariantCulture, out var songs))
                        Songs = songs;
                    else if (line.StartsWith("mean=", StringComparison.Ordinal)
                        && double.TryParse(line.Substring(5), NumberStyles.Float, CultureInfo.InvariantCulture, out var mean))
                        Mean = mean;
                }
            }
            catch { Songs = 0; Mean = 0; }
        }

        internal string Describe() => Songs == 0 ? "first song sets offset" : $"offset {Mean:0.0}ms from {Songs} song(s)";

        internal void Add(double natural)
        {
            Songs++;
            Mean += (natural - Mean) / Math.Min(Songs, Window);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path));
                File.WriteAllText(_path, $"songs={Songs}\nmean={Mean.ToString("0.000", CultureInfo.InvariantCulture)}", new UTF8Encoding(false));
            }
            catch (Exception ex) { MelonLogger.Warning($"[DualSide] MusicClock save failed: {ex.Message}"); }
        }
    }
}