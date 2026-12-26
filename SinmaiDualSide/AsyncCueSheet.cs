using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Manager;
using MelonLoader;
using UnityEngine;
using Type = System.Type;

namespace SinmaiDualSide;

// Uses CRI's native CriAtomExAcbLoader.LoadAcbFileAsync so cue-sheet loads never block the Unity main thread while split.
internal static class AsyncCueSheet
{
    private sealed class SlotState
    {
        internal int Generation;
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

    private static FieldInfo _acbsField;
    private static Type _acbObjType;
    private static FieldInfo _acbField;
    private static MethodInfo _loadMethod;
    private static MethodInfo _playMethod;
    private static bool _replaying;
    private static bool _syncFallback;
    private static int _asyncComplete, _asyncError, _cacheHits, _deferredPlays;

    internal static void Install(HarmonyLib.Harmony h)
    {
        _acbsField = AccessTools.Field(typeof(SoundCtrl), "_acbs");
        _acbObjType = typeof(SoundCtrl).GetNestedType("AcbObj", BindingFlags.NonPublic);
        _acbField = _acbObjType == null ? null : AccessTools.Field(_acbObjType, "Acb");
        _loadMethod = AccessTools.Method(typeof(SoundCtrl), "LoadCueSheet", new[] { typeof(int), typeof(string) });
        _playMethod = AccessTools.Method(typeof(SoundCtrl), "Play", new[] { typeof(SoundCtrl.PlaySetting) });
        if (_acbsField == null || _acbObjType == null || _acbField == null || _loadMethod == null || _playMethod == null)
        {
            MelonLogger.Warning("[DualSide] AsyncCueSheet fields missing; disabled");
            return;
        }

        // Priority.Low so SideSound remaps AcbID / PlayerID before we inspect them.
        h.Patch(_loadMethod,
            prefix: new HarmonyMethod(typeof(AsyncCueSheet), nameof(BeforeLoad)) { priority = Priority.Low });
        h.Patch(AccessTools.Method(typeof(SoundCtrl), "UnloadCueSheet", new[] { typeof(int) }),
            prefix: new HarmonyMethod(typeof(AsyncCueSheet), nameof(BeforeUnload)) { priority = Priority.Low });
        h.Patch(_playMethod,
            prefix: new HarmonyMethod(typeof(AsyncCueSheet), nameof(BeforePlay)) { priority = Priority.Low });
        h.Patch(AccessTools.Method(typeof(SoundCtrl), "Stop", new[] { typeof(int), typeof(bool) }),
            prefix: new HarmonyMethod(typeof(AsyncCueSheet), nameof(BeforeStop)) { priority = Priority.Low });
        h.Patch(AccessTools.Method(typeof(SoundCtrl), "Execute"),
            prefix: new HarmonyMethod(typeof(AsyncCueSheet), nameof(PollLoaders)));

        MelonLogger.Msg("[DualSide] AsyncCueSheet active (CriAtomExAcbLoader)");
    }

    internal static void ResetCache()
    {
        foreach (var slot in Slots.Values)
            slot.LoadedPath = null;
    }

    internal static string DescribeSlot(int acbId)
    {
        if (!Slots.TryGetValue(acbId, out var s)) return "none";
        return $"loading={s.Loading} pending={s.HasPendingPlay} loaded={s.LoadedPath ?? "null"} loadingPath={s.LoadingPath ?? "null"}";
    }

    internal static void Shutdown()
    {
        MelonLogger.Msg($"[DualSide] AsyncCueSheet stats: complete={_asyncComplete} cacheHits={_cacheHits} deferredPlays={_deferredPlays} errors={_asyncError}");
        foreach (var slot in Slots.Values)
        {
            if (slot.Loader != null)
            {
                try { slot.Loader.Dispose(); } catch { }
                slot.Loader = null;
            }
            slot.Loading = false;
            slot.HasPendingPlay = false;
        }
        foreach (var loader in AbandonedLoaders)
        {
            try { loader.Dispose(); } catch { }
        }
        AbandonedLoaders.Clear();
        foreach (var d in DelayedDisposes)
        {
            try { d.Target.Dispose(); } catch { }
        }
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
        if (acb == null) return;
        DelayedDisposes.Add(new DelayedDispose { Target = acb, ReadyFrame = Time.frameCount + 12 });
    }

    private static void DeferDisposeAcbObj(object wrapper)
    {
        if (wrapper == null) return;
        if (_acbField.GetValue(wrapper) is CriAtomExAcb acb)
            DeferDisposeAcb(acb);
    }

    private static SoundCtrl.PlaySetting CloneSetting(SoundCtrl.PlaySetting s) => new()
    {
        PlayerID = s.PlayerID,
        AcbID = s.AcbID,
        CueIndex = s.CueIndex,
        Prepare = s.Prepare,
        StartTime = s.StartTime,
        IsFader = s.IsFader,
        FadeInTime = s.FadeInTime,
        FadeOutTime = s.FadeOutTime,
        SpekerTarget = s.SpekerTarget,
        Volume = s.Volume,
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

        if (!DualSide.Seeded)
        {
            AbandonLoader(slot);
            slot.Generation++;
            slot.Loading = false;
            slot.HasPendingPlay = false;
            slot.LoadedPath = filePath;
            return true;
        }

        // Same cue sheet already loaded and available: 0 ms cache hit.
        if (!slot.Loading && string.Equals(slot.LoadedPath, filePath, StringComparison.Ordinal) && acbs.Contains(id)
            && _acbField.GetValue(acbs[id]) is CriAtomExAcb liveAcb && liveAcb.isAvailable)
        {
            _cacheHits++;
            __result = true;
            return false;
        }

        // Already loading this exact path: keep waiting on the in-flight loader.
        if (slot.Loading && slot.Loader != null && string.Equals(slot.LoadingPath, filePath, StringComparison.Ordinal))
        {
            slot.HasPendingPlay = false;
            __result = true;
            return false;
        }

        AbandonLoader(slot);
        slot.Generation++;
        slot.HasPendingPlay = false;
        slot.LoadedPath = null;

        if (acbs.Contains(id))
        {
            var old = acbs[id];
            acbs.Remove(id);
            DeferDisposeAcbObj(old);
        }

        try
        {
            var loader = CriAtomExAcbLoader.LoadAcbFileAsync(null, filePath + ".acb", filePath + ".awb", false);
            if (loader == null)
            {
                slot.Loading = false;
                return true;
            }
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
        slot.Generation++;
        slot.Loading = false;
        slot.HasPendingPlay = false;
        slot.LoadedPath = null;

        if (!DualSide.Seeded) return true;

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
        if (_replaying || !DualSide.Seeded) return true;
        if (!Slots.TryGetValue(setting.AcbID, out var slot) || !slot.Loading) return true;
        // SoundManager reuses a single static PlaySetting instance across all cues in a frame; copy all fields.
        slot.PendingPlay = CloneSetting(setting);
        slot.HasPendingPlay = true;
        slot.PendingSide = DualSide.Current;
        return false;
    }

    private static void BeforeStop(int playerID)
    {
        if (!DualSide.Seeded) return;
        foreach (var slot in Slots.Values)
            if (slot.HasPendingPlay && slot.PendingPlay.PlayerID == playerID)
                slot.HasPendingPlay = false;
    }

    private static void PollLoaders(SoundCtrl __instance)
    {
        int frame = Time.frameCount;

        // Reap finished abandoned loaders without blocking on in-flight loads.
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

        // Release at most one old ACB per frame once CRI reports IsReadyToRelease so CriFs file slots stay free without blocking.
        for (int i = 0; i < DelayedDisposes.Count; i++)
        {
            if (frame < DelayedDisposes[i].ReadyFrame) continue;
            var target = DelayedDisposes[i].Target;
            if (target != null && target.isAvailable && !target.IsReadyToRelease()) continue;
            DelayedDisposes.RemoveAt(i);
            try { target?.Dispose(); } catch { }
            break;
        }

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

            int was = DualSide.Switch(targetSide);
            if (acb == null && !string.IsNullOrEmpty(path))
            {
                // Fallback to stock synchronous LoadCueSheet if async load failed so GameProcess never hangs on MusicPrepare.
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
                DualSide.Switch(was);
            }
        }
    }
}