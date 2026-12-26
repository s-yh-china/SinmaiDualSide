using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using MAI2.Util;
using Manager;
using MelonLoader;
using Monitor;
using Process;
using SinmaiDualSide.Core;
using UnityEngine;
using Type = System.Type;

namespace SinmaiDualSide.Audio;

// Expands CRI binder/stream pools and loads cue sheets asynchronously via CriAtomExAcbLoader so song scrolling never stalls.
internal static class AsyncCueSheet
{
    private sealed class SlotState
    {
        internal string LoadedPath;
        internal bool Loading;
        internal CriAtomExAcbLoader Loader;
        internal string LoadingPath;
        internal bool HasPendingPlay;
        internal SoundCtrl.PlaySetting PendingPlay;
        internal int PendingSide;
    }

    private struct DelayedDispose
    {
        internal CriAtomExAcb Target;
        internal int ReadyFrame;
    }

    private static readonly Dictionary<int, SlotState> Slots = new();
    private static readonly List<CriAtomExAcbLoader> AbandonedLoaders = new();
    private static readonly List<DelayedDispose> DelayedDisposes = new();
    private static readonly Dictionary<GameProcess, (float Since, bool Logged)> InitWatch = new();

    private static FieldInfo _acbsField, _playersField, _acbField, _gameSeqField, _gameMovieField, _gameMonitorsField;
    private static Type _acbObjType;
    private static MethodInfo _loadMethod, _playMethod;
    private static bool _replaying, _syncFallback;
    private static int _asyncComplete, _asyncError, _cacheHits, _deferredPlays;

    internal static void Install(HarmonyLib.Harmony h)
    {
        _acbsField = AccessTools.Field(typeof(SoundCtrl), "_acbs");
        _playersField = AccessTools.Field(typeof(SoundCtrl), "_players");
        _acbObjType = typeof(SoundCtrl).GetNestedType("AcbObj", BindingFlags.NonPublic);
        _acbField = _acbObjType == null ? null : AccessTools.Field(_acbObjType, "Acb");
        _loadMethod = AccessTools.Method(typeof(SoundCtrl), "LoadCueSheet", new[] { typeof(int), typeof(string) });
        _playMethod = AccessTools.Method(typeof(SoundCtrl), "Play", new[] { typeof(SoundCtrl.PlaySetting) });
        _gameSeqField = AccessTools.Field(typeof(GameProcess), "_sequence");
        _gameMovieField = AccessTools.Field(typeof(GameProcess), "_gameMovie");
        _gameMonitorsField = AccessTools.Field(typeof(GameProcess), "_monitors");
        if (_acbsField == null || _acbObjType == null || _acbField == null || _loadMethod == null || _playMethod == null)
        {
            MelonLogger.Warning("[DualSide] AsyncCueSheet fields missing; disabled");
            return;
        }

        h.Patch(AccessTools.Method(typeof(CriWareInitializer), nameof(CriWareInitializer.InitializeFileSystem), new[] { typeof(CriFsConfig) }),
            prefix: new HarmonyMethod(typeof(AsyncCueSheet), nameof(ExpandCriFsConfig)));
        h.Patch(AccessTools.Method(typeof(CriWareInitializer), nameof(CriWareInitializer.InitializeAtom), new[] { typeof(CriAtomConfig) }),
            prefix: new HarmonyMethod(typeof(AsyncCueSheet), nameof(ExpandCriAtomConfig)));

        // Priority.Low so SideSound remaps AcbID / PlayerID before we inspect them.
        h.Patch(_loadMethod, prefix: new HarmonyMethod(typeof(AsyncCueSheet), nameof(BeforeLoad)) { priority = Priority.Low });
        h.Patch(AccessTools.Method(typeof(SoundCtrl), "UnloadCueSheet", new[] { typeof(int) }),
            prefix: new HarmonyMethod(typeof(AsyncCueSheet), nameof(BeforeUnload)) { priority = Priority.Low });
        h.Patch(_playMethod, prefix: new HarmonyMethod(typeof(AsyncCueSheet), nameof(BeforePlay)) { priority = Priority.Low });
        h.Patch(AccessTools.Method(typeof(SoundCtrl), "Stop", new[] { typeof(int), typeof(bool) }),
            prefix: new HarmonyMethod(typeof(AsyncCueSheet), nameof(BeforeStop)) { priority = Priority.Low });
        h.Patch(AccessTools.Method(typeof(SoundCtrl), "Execute"), prefix: new HarmonyMethod(typeof(AsyncCueSheet), nameof(PollLoaders)));

        h.Patch(AccessTools.Method(typeof(GameProcess), "OnUpdate", Type.EmptyTypes),
            postfix: new HarmonyMethod(typeof(AsyncCueSheet), nameof(WatchGameInitStuck)));
        h.Patch(AccessTools.Method(typeof(GameProcess), "OnRelease", Type.EmptyTypes),
            postfix: new HarmonyMethod(typeof(AsyncCueSheet), nameof(ClearGameInitWatch)));

        MelonLogger.Msg("[DualSide] AsyncCueSheet active (CriAtomExAcbLoader)");
    }

    private static void ExpandCriFsConfig(CriFsConfig config)
    {
        if (config == null) return;
        int oldBinders = config.numberOfBinders, oldLoaders = config.numberOfLoaders;
        if (config.numberOfBinders < 32) config.numberOfBinders = 32;
        if (config.numberOfLoaders < 32) config.numberOfLoaders = 32;
        if (config.numberOfBinders != oldBinders || config.numberOfLoaders != oldLoaders)
            MelonLogger.Msg($"[DualSide] Expanded CriFsConfig: binders {oldBinders}->{config.numberOfBinders}, loaders {oldLoaders}->{config.numberOfLoaders}");
    }

    private static void ExpandCriAtomConfig(CriAtomConfig config)
    {
        if (config?.standardVoicePoolConfig == null) return;
        int oldStream = config.standardVoicePoolConfig.streamingVoices;
        if (oldStream < 12)
        {
            config.standardVoicePoolConfig.streamingVoices = 12;
            MelonLogger.Msg($"[DualSide] Expanded CriAtomConfig: streamingVoices {oldStream}->12");
        }
    }

    internal static void ResetCache()
    {
        foreach (var slot in Slots.Values) slot.LoadedPath = null;
    }

    private static void InvalidateSlot(SoundCtrl ctrl, int acbId)
    {
        var slot = Slot(acbId);
        AbandonLoader(slot);
        slot.Loading = false;
        slot.HasPendingPlay = false;
        slot.LoadedPath = null;
        if (ctrl == null) return;
        var acbs = Acbs(ctrl);
        if (acbs != null && acbs.Contains(acbId))
        {
            var old = acbs[acbId];
            acbs.Remove(acbId);
            DeferDisposeAcbObj(old);
        }
    }

    internal static void Shutdown()
    {
        MelonLogger.Msg($"[DualSide] AsyncCueSheet stats: complete={_asyncComplete} cacheHits={_cacheHits} deferredPlays={_deferredPlays} errors={_asyncError}");
        foreach (var slot in Slots.Values)
        {
            if (slot.Loader != null) { try { slot.Loader.Dispose(); } catch { } slot.Loader = null; }
            slot.Loading = false;
            slot.HasPendingPlay = false;
        }
        foreach (var loader in AbandonedLoaders) { try { loader.Dispose(); } catch { } }
        AbandonedLoaders.Clear();
        foreach (var d in DelayedDisposes) { try { d.Target.Dispose(); } catch { } }
        DelayedDisposes.Clear();
    }

    private static SlotState Slot(int acbId)
    {
        if (!Slots.TryGetValue(acbId, out var slot)) Slots[acbId] = slot = new SlotState();
        return slot;
    }

    private static IDictionary Acbs(SoundCtrl ctrl) => (IDictionary)_acbsField.GetValue(ctrl);

    private static void DeferDisposeAcb(CriAtomExAcb acb)
    {
        if (acb != null) DelayedDisposes.Add(new DelayedDispose { Target = acb, ReadyFrame = Time.frameCount + 12 });
    }

    private static void DeferDisposeAcbObj(object wrapper)
    {
        if (wrapper != null && _acbField.GetValue(wrapper) is CriAtomExAcb acb) DeferDisposeAcb(acb);
    }

    private static SoundCtrl.PlaySetting CloneSetting(SoundCtrl.PlaySetting s) => new()
    {
        PlayerID = s.PlayerID, AcbID = s.AcbID, CueIndex = s.CueIndex, Prepare = s.Prepare,
        StartTime = s.StartTime, IsFader = s.IsFader, FadeInTime = s.FadeInTime,
        FadeOutTime = s.FadeOutTime, SpekerTarget = s.SpekerTarget, Volume = s.Volume,
    };

    private static void AbandonLoader(SlotState slot)
    {
        if (slot.Loader == null) return;
        AbandonedLoaders.Add(slot.Loader);
        slot.Loader = null;
        slot.LoadingPath = null;
    }

    private static bool BeforeLoad(SoundCtrl __instance, int id, string filePath, ref bool __result)
    {
        if (_syncFallback) return true;
        var acbs = Acbs(__instance);
        var slot = Slot(id);

        if (!DualSideRuntime.Seeded)
        {
            AbandonLoader(slot);
            slot.Loading = false;
            slot.HasPendingPlay = false;
            slot.LoadedPath = filePath;
            return true;
        }

        if (!slot.Loading && string.Equals(slot.LoadedPath, filePath, StringComparison.Ordinal) && acbs.Contains(id)
            && _acbField.GetValue(acbs[id]) is CriAtomExAcb liveAcb && liveAcb.isAvailable)
        {
            _cacheHits++;
            __result = true;
            return false;
        }

        if (slot.Loading && slot.Loader != null && string.Equals(slot.LoadingPath, filePath, StringComparison.Ordinal))
        {
            slot.HasPendingPlay = false;
            __result = true;
            return false;
        }

        AbandonLoader(slot);
        slot.HasPendingPlay = false;
        slot.LoadedPath = null;

        if (acbs.Contains(id))
        {
            var old = acbs[id];
            acbs.Remove(id);
            DeferDisposeAcbObj(old);
        }

        // Guard against CriFs binder exhaustion: LoadAcbFileAsync silently completes with an unbound zombie ACB when binds == limit.
        if (GetBinderUsage(out int cur, out int limit) && cur >= limit - 2)
        {
            ReapAbandonedLoaders();
            ReapDelayedDisposes(int.MaxValue, drainAll: true);
            if (GetBinderUsage(out cur, out limit) && cur >= limit)
            {
                MelonLogger.Warning($"[DualSide] CriFs binders full ({cur}/{limit}) before LoadAcbFileAsync; sync fallback");
                slot.Loading = false;
                return true;
            }
        }

        try
        {
            var loader = CriAtomExAcbLoader.LoadAcbFileAsync(null, filePath + ".acb", filePath + ".awb", false);
            if (loader == null) { slot.Loading = false; return true; }
            slot.Loader = loader;
            slot.LoadingPath = filePath;
            slot.Loading = true;
            __result = true;
            return false;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[DualSide] LoadAcbFileAsync failed ({filePath}): {ex.Message}");
            slot.Loading = false;
            return true;
        }
    }

    private static bool BeforeUnload(SoundCtrl __instance, int id)
    {
        var acbs = Acbs(__instance);
        var slot = Slot(id);
        AbandonLoader(slot);
        slot.Loading = false;
        slot.HasPendingPlay = false;
        slot.LoadedPath = null;

        if (!DualSideRuntime.Seeded) return true;
        if (acbs.Contains(id))
        {
            var old = acbs[id];
            acbs.Remove(id);
            DeferDisposeAcbObj(old);
        }
        return false;
    }

    private static bool BeforePlay(SoundCtrl.PlaySetting setting)
    {
        if (_replaying || !DualSideRuntime.Seeded) return true;
        if (!Slots.TryGetValue(setting.AcbID, out var slot) || !slot.Loading) return true;
        slot.PendingPlay = CloneSetting(setting);
        slot.HasPendingPlay = true;
        slot.PendingSide = DualSideRuntime.Current;
        return false;
    }

    private static void BeforeStop(int playerID)
    {
        if (!DualSideRuntime.Seeded) return;
        foreach (var slot in Slots.Values)
            if (slot.HasPendingPlay && slot.PendingPlay.PlayerID == playerID)
                slot.HasPendingPlay = false;
    }

    private static bool GetBinderUsage(out int cur, out int limit)
    {
        cur = 0; limit = 0;
        try
        {
            int max = 0;
            CriFsPlugin.criFs_GetNumBinds(ref cur, ref max, ref limit);
            return limit > 0;
        }
        catch { return false; }
    }

    private static void ReapAbandonedLoaders()
    {
        for (int i = AbandonedLoaders.Count - 1; i >= 0; i--)
        {
            var loader = AbandonedLoaders[i];
            var st = loader.GetStatus();
            if (st == CriAtomExAcbLoader.Status.Loading) continue;
            AbandonedLoaders.RemoveAt(i);
            try
            {
                if (st == CriAtomExAcbLoader.Status.Complete) DeferDisposeAcb(loader.MoveAcb());
                loader.Dispose();
            }
            catch { }
        }
    }

    private static void ReapDelayedDisposes(int frame, bool drainAll)
    {
        for (int i = DelayedDisposes.Count - 1; i >= 0; i--)
        {
            if (!drainAll && frame < DelayedDisposes[i].ReadyFrame) continue;
            var target = DelayedDisposes[i].Target;
            if (target != null && target.isAvailable && !target.IsReadyToRelease()) continue;
            DelayedDisposes.RemoveAt(i);
            try { target?.Dispose(); } catch { }
            if (!drainAll) break;
        }
    }

    private static void PollLoaders(SoundCtrl __instance)
    {
        ReapAbandonedLoaders();
        ReapDelayedDisposes(Time.frameCount, drainAll: DelayedDisposes.Count > 4);

        IDictionary acbs = null;
        foreach (var kv in Slots)
        {
            var slot = kv.Value;
            if (!slot.Loading || slot.Loader == null) continue;
            var st = slot.Loader.GetStatus();
            if (st == CriAtomExAcbLoader.Status.Loading) continue;

            var loader = slot.Loader;
            string path = slot.LoadingPath;
            slot.Loader = null;
            slot.LoadingPath = null;
            slot.Loading = false;

            CriAtomExAcb acb = null;
            try
            {
                if (st == CriAtomExAcbLoader.Status.Complete)
                {
                    acb = loader.MoveAcb();
                    if (acb != null) _asyncComplete++;
                    else _asyncError++;
                }
                else
                {
                    _asyncError++;
                    MelonLogger.Warning($"[DualSide] LoadAcbFileAsync status={st}: acbId={kv.Key} path={path}");
                }
                loader.Dispose();
            }
            catch (Exception ex)
            {
                _asyncError++;
                MelonLogger.Warning($"[DualSide] MoveAcb failed: {ex.Message}");
            }

            if (acb != null)
            {
                acbs ??= Acbs(__instance);
                var wrapper = Activator.CreateInstance(_acbObjType, true);
                _acbField.SetValue(wrapper, acb);
                acbs[kv.Key] = wrapper;
                slot.LoadedPath = path;
            }

            if (!slot.HasPendingPlay) continue;
            var setting = slot.PendingPlay;
            int targetSide = slot.PendingSide;
            slot.HasPendingPlay = false;

            int was = DualSideRuntime.Switch(targetSide);
            if (acb == null && !string.IsNullOrEmpty(path))
            {
                _syncFallback = true;
                try
                {
                    MelonLogger.Warning($"[DualSide] Sync fallback LoadCueSheet: acbId={kv.Key} path={path}");
                    _loadMethod.Invoke(__instance, new object[] { kv.Key, path });
                    slot.LoadedPath = path;
                }
                catch (Exception ex) { MelonLogger.Warning($"[DualSide] Sync fallback failed: {ex.Message}"); }
                finally { _syncFallback = false; }
            }

            _deferredPlays++;
            _replaying = true;
            try { _playMethod.Invoke(__instance, new object[] { setting }); }
            catch (Exception ex) { MelonLogger.Warning($"[DualSide] Deferred Play failed: {ex.Message}"); }
            finally
            {
                _replaying = false;
                DualSideRuntime.Switch(was);
            }
        }
    }

    private static void WatchGameInitStuck(GameProcess __instance)
    {
        if (__instance == null || _gameSeqField == null) return;
        if (Convert.ToInt32(_gameSeqField.GetValue(__instance)) != 0) { InitWatch.Remove(__instance); return; }

        float now = Time.realtimeSinceStartup;
        if (!InitWatch.TryGetValue(__instance, out var st)) { InitWatch[__instance] = (now, false); return; }
        if (st.Logged || now - st.Since < 3.0f) return;

        InitWatch[__instance] = (st.Since, true);
        bool musicPrep = SoundManager.IsMusicPrepare();
        var movie = _gameMovieField?.GetValue(__instance) as MovieController;
        bool moviePrep = movie != null && movie.IsMoviePrepare(0);
        var mons = _gameMonitorsField?.GetValue(__instance) as GameMonitor[];
        bool m0 = mons != null && mons.Length > 0 && mons[0] != null && mons[0].IsReady();
        bool m1 = mons != null && mons.Length > 1 && mons[1] != null && mons[1].IsReady();
        int side = DualSideRuntime.Current;
        int song = side is 0 or 1 ? GameManager.SelectMusicID[side] : GameManager.SelectMusicID[0];
        MelonLogger.Warning($"[DualSide] GameProcess Init stuck >3s: side={side + 1}P song={song} musicPrep={musicPrep} moviePrep={moviePrep} mon0Ready={m0} mon1Ready={m1} {DescribeSoundState(side)}");

        if (!musicPrep && moviePrep && song > 0)
        {
            var music = Singleton<DataManager>.Instance.GetMusic(song);
            if (music != null)
            {
                int acbId = side == 1 ? (int)SoundManager.AcbID.Max : (int)SoundManager.AcbID.Music;
                InvalidateSlot(Singleton<SoundCtrl>.Instance, acbId);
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
            int playerId = side == 1 ? (int)SoundManager.PlayerID.SystemEnd : (int)SoundManager.PlayerID.Music;
            int acbId = side == 1 ? (int)SoundManager.AcbID.Max : (int)SoundManager.AcbID.Music;
            var players = _playersField?.GetValue(ctrl) as IDictionary;
            var acbs = _acbsField?.GetValue(ctrl) as IDictionary;
            string pStatus = "missing";
            if (players != null && players.Contains(playerId))
            {
                var pObj = players[playerId];
                var cri = AccessTools.Field(pObj.GetType(), "Player")?.GetValue(pObj) as CriAtomExPlayer;
                pStatus = cri != null ? cri.GetStatus().ToString() : "nullCri";
            }
            bool hasAcb = acbs != null && acbs.Contains(acbId);
            string binds = GetBinderUsage(out int cur, out int limit) ? $" binds={cur}/{limit} delayed={DelayedDisposes.Count}" : "";
            string slotDesc = Slots.TryGetValue(acbId, out var s)
                ? $"loading={s.Loading} pending={s.HasPendingPlay} loaded={s.LoadedPath ?? "null"}"
                : "none";
            return $"pid={playerId} pStatus={pStatus} acbId={acbId} hasAcb={hasAcb} slot=[{slotDesc}{binds}]";
        }
        catch (Exception ex) { return $"diagErr={ex.Message}"; }
    }
}