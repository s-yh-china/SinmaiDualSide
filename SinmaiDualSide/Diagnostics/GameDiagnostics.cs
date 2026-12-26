using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using HarmonyLib;
using MAI2.Util;
using Manager;
using MelonLoader;
using Monitor;
using Process;
using SinmaiDualSide.Audio;
using SinmaiDualSide.Core;
using UnityEngine;
using Type = System.Type;

namespace SinmaiDualSide.Diagnostics;

// Tracks per-song frame hitches, phase transitions, and GameSequence.Init stalls with automatic MusicPrepare recovery.
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class GameDiagnostics
{
    private sealed class SongHitches
    {
        internal int Frames, Over25, Over50, Over100;
        internal readonly string[] At = new string[8];
        internal readonly float[] Ms = new float[8];
    }

    private static readonly SongHitches[] Playing = new SongHitches[2];
    private static readonly Dictionary<GameProcess, (float Since, bool Logged)> InitWatch = new();
    private static FieldInfo _gameSeqField, _gameMovieField, _gameMonitorsField, _soundPlayersField, _soundAcbsField;

    internal static void Install(HarmonyLib.Harmony h)
    {
        _gameSeqField = AccessTools.Field(typeof(GameProcess), "_sequence");
        _gameMovieField = AccessTools.Field(typeof(GameProcess), "_gameMovie");
        _gameMonitorsField = AccessTools.Field(typeof(GameProcess), "_monitors");
        _soundPlayersField = AccessTools.Field(typeof(SoundCtrl), "_players");
        _soundAcbsField = AccessTools.Field(typeof(SoundCtrl), "_acbs");

        h.Patch(AccessTools.Method(typeof(GameProcess), "OnUpdate", Type.EmptyTypes),
            postfix: new HarmonyMethod(typeof(GameDiagnostics), nameof(WatchGameInitStuck)));
        h.Patch(AccessTools.Method(typeof(GameProcess), "OnRelease", Type.EmptyTypes),
            postfix: new HarmonyMethod(typeof(GameDiagnostics), nameof(ClearGameInitWatch)));
    }

    internal static void ReportPhase(SidePhase phase)
    {
        if (!DualSideRuntime.Enabled || phase != SidePhase.Game && phase != SidePhase.Result) return;
        for (var player = 0; player < 2; player++)
        {
            if (DualSideRuntime.Seeded ? player != DualSideRuntime.Current : !Singleton<UserDataManager>.Instance.GetUserData(player).IsEntry) continue;
            var score = Singleton<GamePlayManager>.Instance.GetGameScore(player);
            MelonLogger.Msg($"[DualSide] {player + 1}P {phase}{(DualSideRuntime.Seeded ? " (split)" : "")}: song={GameManager.SelectMusicID[player]} level={GameManager.SelectDifficultyID[player]} track={GameManager.MusicTrackNumber}"
                + (phase == SidePhase.Result && score != null ? $" achievement={score.GetAchivement():0.0000}" : ""));
        }
    }

    internal static void RecordFrame(float ms)
    {
        for (var side = 0; side < 2; side++)
        {
            if (!DualSideRuntime.InSong(side)) { if (Playing[side] != null) FlushSong(side); continue; }
            if (Playing[side] == null) { Playing[side] = new SongHitches(); continue; }
            var song = Playing[side];
            song.Frames++;
            if (ms <= 25f) continue;
            song.Over25++;
            if (ms > 50f) song.Over50++;
            if (ms > 100f) song.Over100++;
            var least = 0;
            for (var i = 1; i < song.Ms.Length; i++) if (song.Ms[i] < song.Ms[least]) least = i;
            if (ms > song.Ms[least]) { song.Ms[least] = ms; song.At[least] = SidePhaseTracker.PhaseOf(1 - side) + "@" + song.Frames; }
        }
    }

    private static void FlushSong(int side)
    {
        var song = Playing[side];
        Playing[side] = null;
        Array.Sort(song.Ms, song.At);
        var worst = new List<string>();
        for (var i = song.Ms.Length - 1; i >= 0 && song.Ms[i] > 0; i--) worst.Add($"{song.Ms[i]:0}ms({song.At[i]})");
        MelonLogger.Msg($"[DualSide] {side + 1}P song: frames={song.Frames} over25={song.Over25} over50={song.Over50} over100={song.Over100} worst={string.Join(" ", [.. worst])}");
    }

    private static void WatchGameInitStuck(GameProcess __instance)
    {
        if (__instance == null || _gameSeqField == null) return;
        if (Convert.ToInt32(_gameSeqField.GetValue(__instance)) != 0) { InitWatch.Remove(__instance); return; }

        var now = Time.realtimeSinceStartup;
        if (!InitWatch.TryGetValue(__instance, out var st)) { InitWatch[__instance] = (now, false); return; }
        if (st.Logged || now - st.Since < 3.0f) return;

        InitWatch[__instance] = (st.Since, true);
        var musicPrep = SoundManager.IsMusicPrepare();
        var movie = _gameMovieField?.GetValue(__instance) as MovieController;
        var moviePrep = movie != null && movie.IsMoviePrepare(0);
        var mons = _gameMonitorsField?.GetValue(__instance) as GameMonitor[];
        var m0 = mons is { Length: > 0 } && mons[0] != null && mons[0].IsReady();
        var m1 = mons is { Length: > 1 } && mons[1] != null && mons[1].IsReady();
        var side = DualSideRuntime.Current;
        var song = side is 0 or 1 ? GameManager.SelectMusicID[side] : GameManager.SelectMusicID[0];
        MelonLogger.Warning($"[DualSide] GameProcess Init stuck >3s: side={side + 1}P song={song} musicPrep={musicPrep} moviePrep={moviePrep} mon0Ready={m0} mon1Ready={m1} {DescribeSoundState(side)}");

        if (!musicPrep && moviePrep && song > 0)
        {
            var music = Singleton<DataManager>.Instance.GetMusic(song);
            if (music != null)
            {
                var acbId = side == 1 ? (int)SoundManager.AcbID.Max : (int)SoundManager.AcbID.Music;
                AsyncCueSheet.InvalidateSlot(Singleton<SoundCtrl>.Instance, acbId);
                MelonLogger.Warning($"[DualSide] Retrying SoundManager.MusicPrepare({music.cueName.id}) for {side + 1}P");
                SoundManager.MusicPrepare(music.cueName.id);
            }
        }
    }

    private static void ClearGameInitWatch(GameProcess __instance)
    {
        if (__instance != null) InitWatch.Remove(__instance);
    }

    private static string DescribeSoundState(int side)
    {
        try
        {
            var ctrl = Singleton<SoundCtrl>.Instance;
            var playerId = side == 1 ? (int)SoundManager.PlayerID.SystemEnd : (int)SoundManager.PlayerID.Music;
            var acbId = side == 1 ? (int)SoundManager.AcbID.Max : (int)SoundManager.AcbID.Music;
            var players = _soundPlayersField?.GetValue(ctrl) as IDictionary;
            var acbs = _soundAcbsField?.GetValue(ctrl) as IDictionary;
            var pStatus = "missing";
            if (players != null && players.Contains(playerId))
            {
                var pObj = players[playerId];
                pStatus = AccessTools.Field(pObj.GetType(), "Player")?.GetValue(pObj) is CriAtomExPlayer cri
                    ? cri.GetStatus().ToString()
                    : "nullCri";
            }
            var hasAcb = acbs != null && acbs.Contains(acbId);
            return $"pid={playerId} pStatus={pStatus} acbId={acbId} hasAcb={hasAcb} slot=[{AsyncCueSheet.DescribeSlot(acbId)}]";
        }
        catch (Exception ex) { return $"diagErr={ex.Message}"; }
    }
}