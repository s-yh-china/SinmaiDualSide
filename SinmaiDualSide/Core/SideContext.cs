using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using HarmonyLib;
using Net.Packet.Helper;
using UnityEngine;
using UnityEngine.Playables;

namespace SinmaiDualSide.Core;

// Preserves per-side execution context across coroutines, network packets, UI popups, and Timeline audio tracks.
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class SideContext
{
    private sealed class SideTag : MonoBehaviour
    {
        internal int Side;
    }

    private sealed class SideRoutine : IEnumerator
    {
        private readonly IEnumerator _work;
        private readonly int _side, _life;

        internal SideRoutine(IEnumerator work, int side, int life)
        {
            _work = work;
            _side = side;
            _life = life;
        }

        public bool MoveNext()
        {
            if (_side == 1 && (!DualSideRuntime.Seeded || _life != DualSideRuntime.LifeB)) return false;
            var was = DualSideRuntime.Switch(_side);
            try { return _work.MoveNext(); }
            finally { DualSideRuntime.Switch(was); }
        }

        public object Current
        {
            get
            {
                var step = _work.Current;
                return step is IEnumerator nested and not SideRoutine ? new SideRoutine(nested, _side, _life) : step;
            }
        }

        public void Reset() => _work.Reset();
    }

    private static readonly Dictionary<object, int> Timelines = new();

    internal static void Install(HarmonyLib.Harmony h)
    {
        h.Patch(AccessTools.Method(typeof(MonoBehaviour), nameof(MonoBehaviour.StartCoroutine), [typeof(IEnumerator)]),
            prefix: Hook(nameof(WrapCoroutine)));
        h.Patch(AccessTools.Method(typeof(PacketHelper), nameof(PacketHelper.StartPacket)),
            postfix: Hook(nameof(TagPacket)));
        h.Patch(AccessTools.Method(typeof(PacketComponent), "Update"),
            prefix: Hook(nameof(EnterTagged)), finalizer: Hook(nameof(RestoreSide)));
        h.Patch(AccessTools.Method(typeof(ShopPartnerGetWindow), "Update"),
            prefix: Hook(nameof(EnterPlaced)), finalizer: Hook(nameof(RestoreSide)));

        foreach (var cue in new[] { "Bgm", "Jingle", "Se", "SeLoop", "Voice" })
        {
            var type = AccessTools.TypeByName("Process.TimelineSound." + cue + "PlayableBehaviour") ?? throw new TypeLoadException(cue);
            foreach (var step in new[] { "OnBehaviourPlay", "OnBehaviourPause", "PrepareFrame", "OnGraphStop" })
            {
                var method = AccessTools.DeclaredMethod(type, step);
                if (method != null) h.Patch(method, prefix: Hook(nameof(EnterTimeline)), finalizer: Hook(nameof(RestoreSide)));
            }
        }
        return;

        HarmonyMethod Hook(string name) => new(typeof(SideContext), name);
    }

    private static void WrapCoroutine(ref IEnumerator routine)
    {
        if (DualSideRuntime.Current >= 0 && routine != null && routine is not SideRoutine)
            routine = new SideRoutine(routine, DualSideRuntime.Current, DualSideRuntime.LifeB);
    }

    private static void TagPacket(GameObject __result)
    {
        if (DualSideRuntime.Current >= 0 && __result != null)
            __result.AddComponent<SideTag>().Side = DualSideRuntime.Current;
    }

    private static void EnterTagged(PacketComponent __instance, out int __state)
    {
        var tag = DualSideRuntime.Seeded ? __instance.GetComponent<SideTag>() : null;
        __state = DualSideRuntime.Switch(tag != null ? tag.Side : DualSideRuntime.Current);
    }

    private static void EnterPlaced(Component __instance, out int __state) =>
        __state = DualSideRuntime.Switch(DualSideRuntime.SideOf(__instance.transform));

    private static void EnterTimeline(object __instance, Playable playable, MethodBase __originalMethod, out int __state)
    {
        __state = DualSideRuntime.Current;
        if (!DualSideRuntime.Seeded) return;
        var director = playable.GetGraph().GetResolver() as Component;
        var side = director != null ? DualSideRuntime.SideOf(director.transform) : -1;
        if (side < 0) Timelines.TryGetValue(__instance, out side);
        else Timelines[__instance] = side;
        if (__originalMethod.Name == "OnGraphStop") Timelines.Remove(__instance);
        DualSideRuntime.Switch(side);
    }

    private static void RestoreSide(int __state) => DualSideRuntime.Switch(__state);
}