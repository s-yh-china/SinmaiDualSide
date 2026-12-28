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
using SinmaiDualSide.Sidecar;
using UnityEngine;
using Type = System.Type;

namespace SinmaiDualSide.Diagnostics;

// Tracks per-song frame hitches, phase transitions, and GameSequence.Init stalls for both Host (1P) and Sidecar (2P).
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class GameDiagnostics
{
    private sealed class SongHitches
    {
        internal int Frames, Over25, Over50, Over100;
        internal bool HasAudioCounters;
        internal ulong StartAudioUnder, StartAudioOver;
        internal readonly string[] At = new string[8];
        internal readonly float[] Ms = new float[8];
    }

    private static readonly SongHitches[] Playing = new SongHitches[2];
    private static readonly Dictionary<GameProcess, (float Since, bool Logged)> InitWatch = new();
    private static FieldInfo _gameSeqField, _gameMovieField, _gameMonitorsField;

    internal static void Install(HarmonyLib.Harmony h)
    {
        _gameSeqField = AccessTools.Field(typeof(GameProcess), "_sequence");
        _gameMovieField = AccessTools.Field(typeof(GameProcess), "_gameMovie");
        _gameMonitorsField = AccessTools.Field(typeof(GameProcess), "_monitors");

        h.Patch(AccessTools.Method(typeof(GameProcess), "OnUpdate", Type.EmptyTypes),
            postfix: new HarmonyMethod(typeof(GameDiagnostics), nameof(WatchGameInitStuck)));
        h.Patch(AccessTools.Method(typeof(GameProcess), "OnRelease", Type.EmptyTypes),
            postfix: new HarmonyMethod(typeof(GameDiagnostics), nameof(ClearGameInitWatch)));
    }

    internal static void ReportPhase(DualSidePhase phase)
    {
        if (!DualSideRuntime.Enabled && !SidecarRole.IsSidecar || phase != DualSidePhase.Game && phase != DualSidePhase.Result) return;
        for (var player = 0; player < 2; player++)
        {
            if (SidecarRole.IsSidecar ? player != 1 : DualProcessHost.IsSplit ? player != 0 : !Singleton<UserDataManager>.Instance.GetUserData(player).IsEntry) continue;
            var score = Singleton<GamePlayManager>.Instance.GetGameScore(player);
            var tag = SidecarRole.IsSidecar ? " (sidecar)" : DualProcessHost.IsSplit ? " (host)" : "";
            var line = $"[DualSide] {player + 1}P {phase}{tag}: song={GameManager.SelectMusicID[player]} level={GameManager.SelectDifficultyID[player]} track={GameManager.MusicTrackNumber}"
                + (phase == DualSidePhase.Result && score != null ? $" achievement={score.GetAchivement():0.0000}" : "");
            if (SidecarRole.IsSidecar) SidecarRole.Log(line);
            else MelonLogger.Msg(line);
        }
    }

    internal static void RecordFrame(float ms)
    {
        var side = SidecarRole.IsSidecar ? 1 : 0;
        if (!DualSideRuntime.InSong(side))
        {
            if (Playing[side] != null) FlushSong(side);
            return;
        }
        if (Playing[side] == null)
        {
            var s = new SongHitches();
            s.HasAudioCounters = NativeAudioBridge.TryGetCounters(out s.StartAudioUnder, out s.StartAudioOver);
            Playing[side] = s;
            return;
        }
        var song = Playing[side];
        song.Frames++;
        if (ms <= 25f) return;
        song.Over25++;
        if (ms > 50f) song.Over50++;
        if (ms > 100f) song.Over100++;
        var least = 0;
        for (var i = 1; i < song.Ms.Length; i++) if (song.Ms[i] < song.Ms[least]) least = i;
        if (ms > song.Ms[least])
        {
            var peerPhase = SidecarRole.IsSidecar ? (DualSidePhase)(SidecarSession.PeerState?.Phase ?? (int)DualSidePhase.Other)
                : (DualSidePhase)(DualProcessHost.PeerState?.Phase ?? (int)DualSidePhase.Other);
            song.Ms[least] = ms;
            song.At[least] = peerPhase + "@" + song.Frames;
        }
    }

    private static void FlushSong(int side)
    {
        var song = Playing[side];
        Playing[side] = null;
        Array.Sort(song.Ms, song.At);
        var worst = new List<string>();
        for (var i = song.Ms.Length - 1; i >= 0 && song.Ms[i] > 0; i--) worst.Add($"{song.Ms[i]:0}ms({song.At[i]})");
        var audioSuffix = string.Empty;
        if (song.HasAudioCounters && NativeAudioBridge.TryGetCounters(out var endUnder, out var endOver))
        {
            var dUnder = endUnder >= song.StartAudioUnder ? endUnder - song.StartAudioUnder : 0;
            var dOver = endOver >= song.StartAudioOver ? endOver - song.StartAudioOver : 0;
            if (dUnder > 0 || dOver > 0) audioSuffix = $" audioUnder={dUnder} audioOver={dOver}";
        }
        var line = $"[DualSide] {side + 1}P song: frames={song.Frames} over25={song.Over25} over50={song.Over50} over100={song.Over100} worst={string.Join(" ", [.. worst])}{audioSuffix}";
        if (SidecarRole.IsSidecar) SidecarRole.Log(line);
        else MelonLogger.Msg(line);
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
        var side = SidecarRole.IsSidecar ? 1 : 0;
        var song = GameManager.SelectMusicID[side];
        var msg = $"[DualSide] GameProcess Init stuck >3s: side={side + 1}P song={song} musicPrep={musicPrep} moviePrep={moviePrep} mon0Ready={m0} mon1Ready={m1}";
        if (SidecarRole.IsSidecar) SidecarRole.Warn(msg);
        else MelonLogger.Warning(msg);
    }

    private static void ClearGameInitWatch(GameProcess __instance)
    {
        if (__instance != null) InitWatch.Remove(__instance);
    }
}