using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Manager;
using MelonLoader;
using Process;
using UnityEngine;

namespace SinmaiDualSide;

// Delays closed-curtain page transitions until a low-density window in the other side's chart.
internal static class SideRest
{
    private const float LookAhead = 6000f, LateHit = 100f, Unknown = 600f, Harmless = 34f;
    private const float MaxWait = 8f;
    private const int Settle = 15;

    private sealed class Change { internal string Page; internal float Asked, At, Waited, Cost; internal int Under, Frames; }

    private static readonly Dictionary<string, float> Costs = new();
    private static readonly Change[] Waiting = new Change[2], Running = new Change[2];

    private static readonly FieldInfo Fading = AccessTools.Field(typeof(FadeProcess), "isFadeing"),
        State = AccessTools.Field(typeof(FadeProcess), "state"),
        Curtain = AccessTools.Field(typeof(FadeProcess), "animator"),
        Announced = AccessTools.Field(typeof(NextTrackProcess), "isAddAnim"),
        Left = AccessTools.Field(typeof(NextTrackProcess), "_timeCounter"),
        From = AccessTools.Field(typeof(FadeProcess), "fromProcess"),
        To = AccessTools.Field(typeof(FadeProcess), "toProcess");

    internal static void Install(HarmonyLib.Harmony h)
    {
        foreach (var curtain in new[] { typeof(FadeProcess), typeof(NextTrackProcess) })
            h.Patch(AccessTools.DeclaredMethod(curtain, "OnLateUpdate"), prefix: new HarmonyMethod(typeof(SideRest), nameof(BeforeChange)));
    }

    private static bool BeforeChange(FadeProcess __instance)
    {
        int side = DualSide.Current;
        if (!DualSide.Seeded || side < 0 || !(bool)Fading.GetValue(__instance)) return true;
        string state = State.GetValue(__instance).ToString();
        var curtain = (Animator[,])Curtain.GetValue(__instance);
        bool closed = __instance is NextTrackProcess
            ? state == "DoFadeOut" && (bool)Announced.GetValue(__instance) && (float)Left.GetValue(__instance) <= Time.deltaTime
            : state == "FadeOut" && !curtain[1, 0].GetCurrentAnimatorStateInfo(0).IsName("In");
        if (!closed) return true;

        string page = ((ProcessBase)(To.GetValue(__instance) ?? From.GetValue(__instance)))?.GetType().Name ?? "";
        var change = Waiting[side] ?? (Waiting[side] = Plan(side, page));
        if (change.At > 0f && Time.unscaledTime - change.Asked < MaxWait && Clock(1 - side) < change.At && DualSide.InSong(1 - side)) return false;
        change.Waited = Time.unscaledTime - change.Asked;
        Waiting[side] = null;
        Running[side] = change;
        return true;
    }

    private static Change Plan(int side, string page)
    {
        var change = new Change { Page = page, Asked = Time.unscaledTime };
        bool known = Costs.TryGetValue(page, out float cost);
        if (known && cost < Harmless || !DualSide.InSong(1 - side)) return change;
        FindRest(1 - side, known ? cost : Unknown, out change.At, out change.Under);
        return change;
    }

    private static float Clock(int side)
    {
        int was = DualSide.Switch(side);
        try { return NotesManager.GetCurrentMsec(); }
        finally { DualSide.Switch(was); }
    }

    private static void FindRest(int side, float stop, out float at, out int under)
    {
        float now = Clock(side), end = now + LookAhead;
        var busy = new List<KeyValuePair<float, float>>();
        var moments = new List<float> { now };
        void Busy(float from, float to)
        {
            if (to + LateHit <= now || from >= end + stop) return;
            busy.Add(new KeyValuePair<float, float>(from, to));
            if (to + LateHit < end) moments.Add(to + LateHit);
        }
        foreach (var note in Notes(side))
        {
            float from = note.time.msec, to = LastTouch(note);
            if (!note.type.isHold()) { Busy(from, to); continue; }
            Busy(from, from);
            Busy(to, to);
        }
        moments.Sort();
        at = now;
        under = int.MaxValue;
        foreach (float moment in moments)
        {
            int notes = 0;
            foreach (var note in busy) if (note.Value + LateHit > moment && note.Key < moment + stop) notes++;
            if (notes >= under) continue;
            at = moment;
            under = notes;
            if (notes == 0) return;
        }
    }

    private static NoteDataList Notes(int side)
    {
        int was = DualSide.Switch(side);
        try { return NotesManager.Instance(side).getReader()?.GetNoteList() ?? new NoteDataList(); }
        finally { DualSide.Switch(was); }
    }

    private static float LastTouch(NoteData note) => Mathf.Max(note.time.msec, Mathf.Max(note.end.msec, note.slideData.arrive.time.msec));

    internal static int Hit(int side, float ms)
    {
        float now = Clock(side);
        int notes = 0;
        foreach (var note in Notes(side)) if (note.time.msec <= now && note.time.msec > now - ms) notes++;
        return notes;
    }

    internal static void Frame(float ms)
    {
        for (int side = 0; side < 2; side++)
        {
            var change = Running[side];
            if (change == null) continue;
            change.Cost += Mathf.Max(0f, ms - 17f);
            if (++change.Frames < Settle) continue;
            Running[side] = null;
            Costs[change.Page] = change.Cost;
            if (change.Cost >= Harmless && DualSide.InSong(1 - side))
                MelonLogger.Msg($"[DualSide] {side + 1}P {change.Page} stall={change.Cost:0}ms notes={change.Under} waited={change.Waited:0.0}s");
        }
    }

    internal static void Forget() { Waiting[0] = Waiting[1] = Running[0] = Running[1] = null; }
}