using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using MAI2.Util;
using Manager;
using MelonLoader;
using Type = System.Type;

namespace SinmaiDualSide;

// Moves blocking CriAtomExAcb.LoadAcbFile / Dispose off the Unity main thread while split.
internal static class AsyncCueSheet
{
    private sealed class SlotState
    {
        internal volatile int Generation;
        internal string LoadedPath;
        internal bool Loading;
        internal bool HasPendingPlay;
        internal SoundCtrl.PlaySetting PendingPlay;
        internal int PendingSide;
    }

    private sealed class LoadRequest
    {
        internal int AcbId;
        internal int Generation;
        internal string FilePath;
        internal IDisposable OldAcb;
    }

    private sealed class CompletedLoad
    {
        internal int AcbId;
        internal int Generation;
        internal string FilePath;
        internal CriAtomExAcb Acb;
    }

    private static readonly Dictionary<int, SlotState> Slots = new();
    private static readonly object QueueLock = new();
    private static readonly Dictionary<int, LoadRequest> PendingByAcb = new();
    private static readonly Queue<IDisposable> PendingDisposes = new();
    private static readonly ConcurrentQueue<CompletedLoad> Completed = new();
    private static readonly AutoResetEvent WorkSignal = new(false);

    private static FieldInfo _acbsField;
    private static Type _acbObjType;
    private static FieldInfo _acbField;
    private static MethodInfo _playMethod;
    private static Thread _worker;
    private static volatile bool _stop;
    private static bool _replaying;

    internal static void Install(HarmonyLib.Harmony h)
    {
        _acbsField = AccessTools.Field(typeof(SoundCtrl), "_acbs");
        _acbObjType = typeof(SoundCtrl).GetNestedType("AcbObj", BindingFlags.NonPublic);
        _acbField = _acbObjType == null ? null : AccessTools.Field(_acbObjType, "Acb");
        _playMethod = AccessTools.Method(typeof(SoundCtrl), "Play", new[] { typeof(SoundCtrl.PlaySetting) });
        if (_acbsField == null || _acbObjType == null || _acbField == null || _playMethod == null)
        {
            MelonLogger.Warning("[DualSide] AsyncCueSheet fields missing; disabled");
            return;
        }

        // Priority.Low so SideSound remaps AcbID / PlayerID before we inspect them.
        h.Patch(AccessTools.Method(typeof(SoundCtrl), "LoadCueSheet", new[] { typeof(int), typeof(string) }),
            prefix: new HarmonyMethod(typeof(AsyncCueSheet), nameof(BeforeLoad)) { priority = Priority.Low });
        h.Patch(AccessTools.Method(typeof(SoundCtrl), "UnloadCueSheet", new[] { typeof(int) }),
            prefix: new HarmonyMethod(typeof(AsyncCueSheet), nameof(BeforeUnload)) { priority = Priority.Low });
        h.Patch(_playMethod,
            prefix: new HarmonyMethod(typeof(AsyncCueSheet), nameof(BeforePlay)) { priority = Priority.Low });
        h.Patch(AccessTools.Method(typeof(SoundCtrl), "Stop", new[] { typeof(int), typeof(bool) }),
            prefix: new HarmonyMethod(typeof(AsyncCueSheet), nameof(BeforeStop)) { priority = Priority.Low });
        h.Patch(AccessTools.Method(typeof(SoundCtrl), "Execute"),
            prefix: new HarmonyMethod(typeof(AsyncCueSheet), nameof(DrainCompleted)));

        _worker = new Thread(WorkerLoop) { Name = "SinmaiDualSide.CueWorker", IsBackground = true };
        _worker.Start();
        MelonLogger.Msg("[DualSide] AsyncCueSheet active");
    }

    internal static void Shutdown()
    {
        _stop = true;
        WorkSignal.Set();
    }

    private static SlotState Slot(int acbId)
    {
        if (!Slots.TryGetValue(acbId, out var slot)) Slots[acbId] = slot = new SlotState();
        return slot;
    }

    private static IDictionary Acbs(SoundCtrl ctrl) => (IDictionary)_acbsField.GetValue(ctrl);

    private static IDisposable DetachOld(IDictionary acbs, int id)
    {
        if (!acbs.Contains(id)) return null;
        var old = acbs[id] as IDisposable;
        acbs.Remove(id);
        return old;
    }

    private static bool BeforeLoad(SoundCtrl __instance, int id, string filePath, ref bool __result)
    {
        var acbs = Acbs(__instance);
        var slot = Slot(id);

        if (!DualSide.Seeded)
        {
            slot.Generation++;
            slot.Loading = false;
            slot.HasPendingPlay = false;
            slot.LoadedPath = filePath;
            return true;
        }

        // Same cue sheet already loaded and ready: 0 ms cache hit.
        if (!slot.Loading && string.Equals(slot.LoadedPath, filePath, StringComparison.Ordinal) && acbs.Contains(id))
        {
            __result = true;
            return false;
        }

        int gen = ++slot.Generation;
        slot.Loading = true;
        slot.HasPendingPlay = false;
        slot.LoadedPath = null;
        var oldAcb = DetachOld(acbs, id);

        lock (QueueLock)
        {
            if (PendingByAcb.TryGetValue(id, out var existing) && existing.OldAcb != null)
                PendingDisposes.Enqueue(existing.OldAcb);
            PendingByAcb[id] = new LoadRequest
            {
                AcbId = id,
                Generation = gen,
                FilePath = filePath,
                OldAcb = oldAcb,
            };
        }
        WorkSignal.Set();

        __result = true;
        return false;
    }

    private static bool BeforeUnload(SoundCtrl __instance, int id)
    {
        var acbs = Acbs(__instance);
        var slot = Slot(id);
        slot.Generation++;
        slot.Loading = false;
        slot.HasPendingPlay = false;
        slot.LoadedPath = null;

        if (!DualSide.Seeded) return true;

        var oldAcb = DetachOld(acbs, id);
        if (oldAcb != null)
        {
            lock (QueueLock) { PendingDisposes.Enqueue(oldAcb); }
            WorkSignal.Set();
        }
        return false;
    }

    private static bool BeforePlay(SoundCtrl.PlaySetting setting)
    {
        if (_replaying || !DualSide.Seeded) return true;
        if (!Slots.TryGetValue(setting.AcbID, out var slot) || !slot.Loading) return true;
        slot.PendingPlay = setting;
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

    private static void DrainCompleted(SoundCtrl __instance)
    {
        if (Completed.IsEmpty) return;
        var acbs = Acbs(__instance);
        while (Completed.TryDequeue(out var done))
        {
            var slot = Slot(done.AcbId);
            if (done.Generation != slot.Generation)
            {
                if (done.Acb != null)
                {
                    lock (QueueLock) { PendingDisposes.Enqueue(done.Acb); }
                    WorkSignal.Set();
                }
                continue;
            }

            if (done.Acb != null)
            {
                var wrapper = Activator.CreateInstance(_acbObjType, true);
                _acbField.SetValue(wrapper, done.Acb);
                acbs[done.AcbId] = wrapper;
                slot.LoadedPath = done.FilePath;
            }
            slot.Loading = false;

            if (!slot.HasPendingPlay) continue;
            var setting = slot.PendingPlay;
            int targetSide = slot.PendingSide;
            slot.HasPendingPlay = false;
            if (done.Acb == null) continue;

            int was = DualSide.Switch(targetSide);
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

    private static void WorkerLoop()
    {
        while (!_stop)
        {
            IDisposable toDispose = null;
            LoadRequest req = null;

            lock (QueueLock)
            {
                if (PendingDisposes.Count > 0)
                {
                    toDispose = PendingDisposes.Dequeue();
                }
                else if (PendingByAcb.Count > 0)
                {
                    foreach (var kv in PendingByAcb)
                    {
                        req = kv.Value;
                        PendingByAcb.Remove(kv.Key);
                        break;
                    }
                }
            }

            if (toDispose != null)
            {
                try { toDispose.Dispose(); } catch { }
                continue;
            }

            if (req == null)
            {
                WorkSignal.WaitOne(100);
                continue;
            }

            if (req.OldAcb != null)
            {
                try { req.OldAcb.Dispose(); } catch { }
            }

            var slot = Slot(req.AcbId);
            if (req.Generation != slot.Generation) continue;

            CriAtomExAcb acb = null;
            try
            {
                acb = CriAtomExAcb.LoadAcbFile(null, req.FilePath + ".acb", req.FilePath + ".awb");
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[DualSide] Async LoadAcbFile failed ({req.FilePath}): {ex.Message}");
            }

            Completed.Enqueue(new CompletedLoad
            {
                AcbId = req.AcbId,
                Generation = req.Generation,
                FilePath = req.FilePath,
                Acb = acb,
            });
        }
    }
}