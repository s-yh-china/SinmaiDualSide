using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using HarmonyLib;
using Manager;
using MelonLoader;
using SinmaiDualSide.Core;
using UnityEngine;
using Type = System.Type;

namespace SinmaiDualSide.Audio;

// Expands CRI binder/stream pools and loads cue sheets asynchronously via CriAtomExAcbLoader (invoked directly by SideSound).
[SuppressMessage("ReSharper", "InconsistentNaming")]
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
    private static readonly List<CriAtomExAcbLoader> AbandonedLoaders = [];
    private static readonly List<DelayedDispose> DelayedDisposes = [];

    private static FieldInfo _acbsField, _acbField;
    private static Type _acbObjType;
    private static MethodInfo _loadMethod, _playMethod;
    private static bool _enabled, _replaying, _syncFallback;
    private static int _asyncComplete, _asyncError, _cacheHits, _deferredPlays;

    internal static void Install(HarmonyLib.Harmony h)
    {
        _acbsField = AccessTools.Field(typeof(SoundCtrl), "_acbs");
        _acbObjType = typeof(SoundCtrl).GetNestedType("AcbObj", BindingFlags.NonPublic);
        _acbField = _acbObjType == null ? null : AccessTools.Field(_acbObjType, "Acb");
        _loadMethod = AccessTools.Method(typeof(SoundCtrl), "LoadCueSheet", [typeof(int), typeof(string)]);
        _playMethod = AccessTools.Method(typeof(SoundCtrl), "Play", [typeof(SoundCtrl.PlaySetting)]);
        if (_acbsField == null || _acbObjType == null || _acbField == null || _loadMethod == null || _playMethod == null)
        {
            MelonLogger.Warning("[DualSide] AsyncCueSheet fields missing; disabled");
            return;
        }

        h.Patch(AccessTools.Method(typeof(CriWareInitializer), nameof(CriWareInitializer.InitializeFileSystem), [typeof(CriFsConfig)]),
            prefix: new HarmonyMethod(typeof(AsyncCueSheet), nameof(ExpandCriFsConfig)));
        h.Patch(AccessTools.Method(typeof(CriWareInitializer), nameof(CriWareInitializer.InitializeAtom), [typeof(CriAtomConfig)]),
            prefix: new HarmonyMethod(typeof(AsyncCueSheet), nameof(ExpandCriAtomConfig)));
        h.Patch(AccessTools.Method(typeof(SoundCtrl), "Execute"),
            prefix: new HarmonyMethod(typeof(AsyncCueSheet), nameof(PollLoaders)));

        _enabled = true;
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
        var oldStream = config.standardVoicePoolConfig.streamingVoices;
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

    internal static void InvalidateSlot(SoundCtrl ctrl, int acbId)
    {
        if (!_enabled) return;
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

    internal static string DescribeSlot(int acbId)
    {
        var binds = GetBinderUsage(out var cur, out var limit) ? $" binds={cur}/{limit} delayed={DelayedDisposes.Count}" : "";
        var slotDesc = Slots.TryGetValue(acbId, out var s)
            ? $"loading={s.Loading} pending={s.HasPendingPlay} loaded={s.LoadedPath ?? "null"}"
            : "none";
        return slotDesc + binds;
    }

    internal static void Shutdown()
    {
        MelonLogger.Msg($"[DualSide] AsyncCueSheet stats: complete={_asyncComplete} cacheHits={_cacheHits} deferredPlays={_deferredPlays} errors={_asyncError}");
        foreach (var slot in Slots.Values)
        {
            SafeDispose(slot.Loader);
            slot.Loader = null;
            slot.Loading = false;
            slot.HasPendingPlay = false;
        }
        foreach (var loader in AbandonedLoaders) SafeDispose(loader);
        AbandonedLoaders.Clear();
        foreach (var d in DelayedDisposes) SafeDispose(d.Target);
        DelayedDisposes.Clear();
    }

    private static void SafeDispose(IDisposable target)
    {
        if (target == null) return;
        try { target.Dispose(); }
        catch (Exception ex) { MelonLogger.Warning($"[DualSide] CRI dispose ignored: {ex.Message}"); }
    }

    internal static bool OnLoad(SoundCtrl ctrl, int id, string filePath, ref bool result)
    {
        if (!_enabled || _syncFallback) return true;
        var acbs = Acbs(ctrl);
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
            && _acbField.GetValue(acbs[id]) is CriAtomExAcb { isAvailable: true })
        {
            _cacheHits++;
            result = true;
            return false;
        }

        if (slot.Loading && slot.Loader != null && string.Equals(slot.LoadingPath, filePath, StringComparison.Ordinal))
        {
            slot.HasPendingPlay = false;
            result = true;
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
        if (GetBinderUsage(out var cur, out var limit) && cur >= limit - 2)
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
            var loader = CriAtomExAcbLoader.LoadAcbFileAsync(null, filePath + ".acb", filePath + ".awb");
            if (loader == null) { slot.Loading = false; return true; }
            slot.Loader = loader;
            slot.LoadingPath = filePath;
            slot.Loading = true;
            result = true;
            return false;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[DualSide] LoadAcbFileAsync failed ({filePath}): {ex.Message}");
            slot.Loading = false;
            return true;
        }
    }

    internal static bool OnUnload(SoundCtrl ctrl, int id)
    {
        if (!_enabled) return true;
        var acbs = Acbs(ctrl);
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

    internal static bool OnPlay(SoundCtrl.PlaySetting setting)
    {
        if (!_enabled || _replaying || !DualSideRuntime.Seeded) return true;
        if (!Slots.TryGetValue(setting.AcbID, out var slot) || !slot.Loading) return true;
        slot.PendingPlay = CloneSetting(setting);
        slot.HasPendingPlay = true;
        slot.PendingSide = DualSideRuntime.Current;
        return false;
    }

    internal static void OnStop(int playerID)
    {
        if (!_enabled || !DualSideRuntime.Seeded) return;
        foreach (var slot in Slots.Values)
            if (slot.HasPendingPlay && slot.PendingPlay.PlayerID == playerID)
                slot.HasPendingPlay = false;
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
        FadeOutTime = s.FadeOutTime, SpekerTarget = s.SpekerTarget, Volume = s.Volume
    };

    private static void AbandonLoader(SlotState slot)
    {
        if (slot.Loader == null) return;
        AbandonedLoaders.Add(slot.Loader);
        slot.Loader = null;
        slot.LoadingPath = null;
    }

    private static bool GetBinderUsage(out int cur, out int limit)
    {
        cur = 0; limit = 0;
        try
        {
            var max = 0;
            CriFsPlugin.criFs_GetNumBinds(ref cur, ref max, ref limit);
            return limit > 0;
        }
        catch { return false; }
    }

    private static void ReapAbandonedLoaders()
    {
        for (var i = AbandonedLoaders.Count - 1; i >= 0; i--)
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
            catch (Exception ex) { MelonLogger.Warning($"[DualSide] Abandoned loader cleanup failed: {ex.Message}"); }
        }
    }

    // Releases oldest ready ACBs first (FIFO) so faded-out sheets free CriFs binders without blocking.
    private static void ReapDelayedDisposes(int frame, bool drainAll)
    {
        for (var i = 0; i < DelayedDisposes.Count;)
        {
            if (!drainAll && frame < DelayedDisposes[i].ReadyFrame) { i++; continue; }
            var target = DelayedDisposes[i].Target;
            if (target is { isAvailable: true } && !target.IsReadyToRelease()) { i++; continue; }
            DelayedDisposes.RemoveAt(i);
            SafeDispose(target);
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
            var path = slot.LoadingPath;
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
            var targetSide = slot.PendingSide;
            slot.HasPendingPlay = false;

            var was = DualSideRuntime.Switch(targetSide);
            if (acb == null && !string.IsNullOrEmpty(path))
            {
                _syncFallback = true;
                try
                {
                    MelonLogger.Warning($"[DualSide] Sync fallback LoadCueSheet: acbId={kv.Key} path={path}");
                    _loadMethod.Invoke(__instance, [kv.Key, path]);
                    slot.LoadedPath = path;
                }
                catch (Exception ex) { MelonLogger.Warning($"[DualSide] Sync fallback failed: {ex.Message}"); }
                finally { _syncFallback = false; }
            }

            _deferredPlays++;
            _replaying = true;
            try { _playMethod.Invoke(__instance, [setting]); }
            catch (Exception ex) { MelonLogger.Warning($"[DualSide] Deferred Play failed: {ex.Message}"); }
            finally
            {
                _replaying = false;
                DualSideRuntime.Switch(was);
            }
        }
    }
}