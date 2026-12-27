using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using DB;
using HarmonyLib;
using MAI2.Util;
using Manager;
using Manager.UserDatas;
using Monitor;
using Monitor.Game;
using SinmaiDualSide.Core;
using UnityEngine;
using Type = System.Type;

namespace SinmaiDualSide.Perf;

// Pre-assembles option-independent GameCtrl launchers & note pools across staged frames and skips hidden GameCtrl init.
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class StagedGameCtrl
{
    private static readonly HashSet<GameCtrl> PrebuiltLaunchers = [];
    private static readonly HashSet<GameCtrl> PrebuiltPools = [];

    private static readonly FieldInfo MonGameMode = MonField("GameMode");
    private static readonly FieldInfo MonGameCtrl = MonField("GameController");
    private static readonly FieldInfo MonDispCtrl = MonField("GameDispCtrl");
    private static readonly FieldInfo MonNoteMng = MonField("NoteMng");
    private static readonly FieldInfo MonResultEnd = MonField("IsResultEffectEnd");
    private static readonly FieldInfo MonAnyActive = MonField("IsAnyObjectActive");
    private static readonly FieldInfo MonBarTime = MonField("_barTime");
    private static readonly FieldInfo BaseMonIndex = AccessTools.Field(typeof(MonitorBase), "monitorIndex");
    private static readonly FieldInfo BaseActive = AccessTools.Field(typeof(MonitorBase), "isPlayerActive");
    private static readonly FieldInfo BaseMain = AccessTools.Field(typeof(MonitorBase), "Main");
    private static readonly FieldInfo BaseSub = AccessTools.Field(typeof(MonitorBase), "Sub");

    private static readonly FieldInfo CtrlMonIndex = CtrlField("monitorIndex");
    private static readonly FieldInfo CtrlGameMode = CtrlField("GameMode");
    private static readonly FieldInfo NoteStartPos = CtrlField("_noteStartPos");
    private static readonly FieldInfo NoteEndPos = CtrlField("_noteEndPos");
    private static readonly FieldInfo TouchStartPosY = CtrlField("TouchStartPosY");

    private static readonly FieldInfo NoteLauncherLayer = CtrlField("_noteLauncherLayer");
    private static readonly FieldInfo TouchBLauncherLayer = CtrlField("_touchBLauncherLayer");
    private static readonly FieldInfo TouchELauncherLayer = CtrlField("_touchELauncherLayer");
    private static readonly FieldInfo TouchALauncherLayer = CtrlField("_touchALauncherLayer");
    private static readonly FieldInfo TouchDLauncherLayer = CtrlField("_touchDLauncherLayer");
    private static readonly FieldInfo TouchCLauncherLayer = CtrlField("_touchCLauncherLayer");
    private static readonly FieldInfo SlideLaneLayer = CtrlField("_slideLaneLayer");
    private static readonly FieldInfo TrackSkipLaneLayer = CtrlField("_trackSkipLaneLayer");
    private static readonly FieldInfo NotePoolRoot = CtrlField("_NotePool");
    private static readonly FieldInfo TapCEffectObject = CtrlField("_tapCEffectObject");

    private static readonly FieldInfo TapListParent = CtrlField("_tapListParent");
    private static readonly FieldInfo HoldListParent = CtrlField("_holdListParent");
    private static readonly FieldInfo BreakHoldListParent = CtrlField("_breakHoldListParent");
    private static readonly FieldInfo StarListParent = CtrlField("_starListParent");
    private static readonly FieldInfo BreakStarListParent = CtrlField("_breakStarListParent");
    private static readonly FieldInfo BreakListParent = CtrlField("_breakListParent");
    private static readonly FieldInfo TouchListParent = CtrlField("_touchListParent");
    private static readonly FieldInfo TouchCTapListParent = CtrlField("_touchCTapListParent");
    private static readonly FieldInfo TouchHoldListParent = CtrlField("_touchHoldListParent");
    private static readonly FieldInfo TouchCHoldListParent = CtrlField("_touchCHoldListParent");
    private static readonly FieldInfo BarGuideListParent = CtrlField("_barGuideListParent");
    private static readonly FieldInfo SlideListParent = CtrlField("_slideListParent");
    private static readonly FieldInfo FanSlideListParent = CtrlField("_fanSlideListParent");
    private static readonly FieldInfo GuideListParent = CtrlField("_guideListParent");
    private static readonly FieldInfo SlideJudgeListParent = CtrlField("_slideJudgeListParent");

    private static readonly FieldInfo LauncherList = CtrlField("_launcherObjectList");
    private static readonly FieldInfo TouchBLauncherList = CtrlField("_touchBLauncherObjectList");
    private static readonly FieldInfo TouchELauncherList = CtrlField("_touchELauncherObjectList");
    private static readonly FieldInfo TouchALauncherList = CtrlField("_touchALauncherObjectList");
    private static readonly FieldInfo TouchDLauncherList = CtrlField("_touchDLauncherObjectList");
    private static readonly FieldInfo TouchCLauncherList = CtrlField("_touchCLauncherObjectList");
    private static readonly FieldInfo SlideLauncherList = CtrlField("_slideLauncherObjectList");

    private static readonly FieldInfo TouchEffectList = CtrlField("_touchEffectObjectList");
    private static readonly FieldInfo TouchEffectBList = CtrlField("_touchEffectBObjectList");
    private static readonly FieldInfo TouchEffectEList = CtrlField("_touchEffectEObjectList");
    private static readonly FieldInfo TouchEffectAList = CtrlField("_touchEffectAObjectList");
    private static readonly FieldInfo TouchEffectDList = CtrlField("_touchEffectDObjectList");
    private static readonly FieldInfo TouchEffectCList = CtrlField("_touchEffectCObjectList");

    private static readonly FieldInfo JudgeGradeList = CtrlField("_judgeGradeObjectList");
    private static readonly FieldInfo JudgeTouchBList = CtrlField("_judgeGradeTouchBObjectList");
    private static readonly FieldInfo JudgeTouchEList = CtrlField("_judgeGradeTouchEObjectList");
    private static readonly FieldInfo JudgeTouchAList = CtrlField("_judgeGradeTouchAObjectList");
    private static readonly FieldInfo JudgeTouchDList = CtrlField("_judgeGradeTouchDObjectList");
    private static readonly FieldInfo JudgeTouchCList = CtrlField("_judgeGradeTouchCObjectList");

    private static readonly FieldInfo ReserveBList = CtrlField("_touchReserveBObjectList");
    private static readonly FieldInfo ReserveEList = CtrlField("_touchReserveEObjectList");
    private static readonly FieldInfo ReserveAList = CtrlField("_touchReserveAObjectList");
    private static readonly FieldInfo ReserveDList = CtrlField("_touchReserveDObjectList");
    private static readonly FieldInfo ReserveCList = CtrlField("_touchReserveCObjectList");
    private static readonly FieldInfo JudgeSlideList = CtrlField("_judgeSlideObjectList");

    private static readonly FieldInfo TapCEffectObj = CtrlField("_tapCEffectObj");
    private static readonly FieldInfo TrackSkipObj = CtrlField("_trackSkipObject");
    private static readonly FieldInfo QuickRetryField = CtrlField("_quickRetry");

    private static readonly FieldInfo TapObjList = CtrlField("_tapObjectList");
    private static readonly FieldInfo HoldObjList = CtrlField("_holdObjectList");
    private static readonly FieldInfo BreakHoldObjList = CtrlField("_breakHoldObjectList");
    private static readonly FieldInfo StarObjList = CtrlField("_starObjectList");
    private static readonly FieldInfo BreakObjList = CtrlField("_breakObjectList");
    private static readonly FieldInfo BreakStarObjList = CtrlField("_breakStarObjectList");
    private static readonly FieldInfo BarGuideObjList = CtrlField("_barGuideObjectList");
    private static readonly FieldInfo TouchBObjList = CtrlField("_touchBObjectList");
    private static readonly FieldInfo TouchCTapObjList = CtrlField("_touchCTapObjectList");
    private static readonly FieldInfo TouchBHoldObjList = CtrlField("_touchBHoldObjectList");
    private static readonly FieldInfo TouchCHoldObjList = CtrlField("_touchCHoldObjectList");
    private static readonly FieldInfo SlideObjList = CtrlField("_slideObjectList");
    private static readonly FieldInfo GuideObjList = CtrlField("_guideObjectList");
    private static readonly FieldInfo FanSlideObjList = CtrlField("_fanSlideObjectList");
    private static readonly FieldInfo ArrowObjList = CtrlField("_arrowObjectList");
    private static readonly FieldInfo BreakArrowObjList = CtrlField("_breakArrowObjectList");

    private static FieldInfo MonField(string name) => AccessTools.Field(typeof(GameMonitor), name);
    private static FieldInfo CtrlField(string name) => AccessTools.Field(typeof(GameCtrl), name);

    internal static void Install(HarmonyLib.Harmony h)
    {
        h.Patch(AccessTools.Method(typeof(GameCtrl), nameof(GameCtrl.CreateNoteLuncher), Type.EmptyTypes),
            prefix: new HarmonyMethod(typeof(StagedGameCtrl), nameof(BeforeCreateNoteLauncher)));
        h.Patch(AccessTools.Method(typeof(GameCtrl), nameof(GameCtrl.CreateNotePool), Type.EmptyTypes),
            prefix: new HarmonyMethod(typeof(StagedGameCtrl), nameof(BeforeCreateNotePool)));
        h.Patch(AccessTools.Method(typeof(GameMonitor), nameof(GameMonitor.Initialize), [typeof(int), typeof(bool)]),
            prefix: new HarmonyMethod(typeof(StagedGameCtrl), nameof(BeforeGameMonitorInit)));
        var guard = new HarmonyMethod(typeof(StagedGameCtrl), nameof(HasGameController));
        h.Patch(AccessTools.Method(typeof(GameMonitor), nameof(GameMonitor.SetMovieMaterial), [typeof(Material)]), prefix: guard);
        h.Patch(AccessTools.Method(typeof(GameMonitor), nameof(GameMonitor.SetMovieSize), [typeof(uint), typeof(uint)]), prefix: guard);
    }

    internal static void Forget(GameObject ctrlGo)
    {
        if (ctrlGo == null) return;
        var ctrl = ctrlGo.GetComponent<GameCtrl>();
        if (ctrl == null) return;
        PrebuiltLaunchers.Remove(ctrl);
        PrebuiltPools.Remove(ctrl);
    }

    internal static void Clear()
    {
        PrebuiltLaunchers.Clear();
        PrebuiltPools.Clear();
    }

    // Assembles launchers + 1,992 pooled note/arrow objects across 4 calm frames behind the TrackStart->Game curtain.
    internal static IEnumerator<bool> BuildSteps(GameCtrl ctrl)
    {
        if (ctrl == null || GameNotePrefabContainer.Tap == null) yield break;

        BuildLaunchers(ctrl);
        PrebuiltLaunchers.Add(ctrl);
        yield return true;

        var poolRoot = ((GameObject)NotePoolRoot.GetValue(ctrl)).transform;
        var tapParent = MakePoolParent(ctrl, TapListParent, "TapPool", poolRoot);
        var holdParent = MakePoolParent(ctrl, HoldListParent, "HoldPool", poolRoot);
        var breakHoldParent = MakePoolParent(ctrl, BreakHoldListParent, "BreakHoldPool", poolRoot);
        var starParent = MakePoolParent(ctrl, StarListParent, "StarPool", poolRoot);
        var breakStarParent = MakePoolParent(ctrl, BreakStarListParent, "BreakStarPool", poolRoot);
        var breakParent = MakePoolParent(ctrl, BreakListParent, "BreakPool", poolRoot);
        var touchParent = MakePoolParent(ctrl, TouchListParent, "TouchPool", poolRoot);
        var touchCTapParent = MakePoolParent(ctrl, TouchCTapListParent, "TouchCPool", poolRoot);
        var touchHoldParent = MakePoolParent(ctrl, TouchHoldListParent, "TouchHoldPool", poolRoot);
        var touchCHoldParent = MakePoolParent(ctrl, TouchCHoldListParent, "TouchCHoldPool", poolRoot);
        var barGuideParent = MakePoolParent(ctrl, BarGuideListParent, "BarGuidePool", poolRoot);
        var slideParent = MakePoolParent(ctrl, SlideListParent, "SlidePool", poolRoot);
        var fanSlideParent = MakePoolParent(ctrl, FanSlideListParent, "SlideFanPool", poolRoot);
        var guideParent = MakePoolParent(ctrl, GuideListParent, "NoteGuidePool", poolRoot);
        var slideJudgeParent = MakePoolParent(ctrl, SlideJudgeListParent, "SlideJudgePool", poolRoot);

        FillNotes(GameNotePrefabContainer.Tap, tapParent, tapParent, (List<TapNote>)TapObjList.GetValue(ctrl), 64);
        FillNotes(GameNotePrefabContainer.Hold, holdParent, holdParent, (List<HoldNote>)HoldObjList.GetValue(ctrl), 64);
        // Stock GameCtrl assigns _holdListParent to BreakHoldNote.ParentTransform; keep identical.
        FillNotes(GameNotePrefabContainer.BreakHold, breakHoldParent, holdParent, (List<BreakHoldNote>)BreakHoldObjList.GetValue(ctrl), 64);
        FillNotes(GameNotePrefabContainer.Star, starParent, starParent, (List<StarNote>)StarObjList.GetValue(ctrl), 64);
        FillNotes(GameNotePrefabContainer.BreakStar, breakStarParent, breakStarParent, (List<BreakStarNote>)BreakStarObjList.GetValue(ctrl), 64);
        FillNotes(GameNotePrefabContainer.Break, breakParent, breakParent, (List<BreakNote>)BreakObjList.GetValue(ctrl), 64);
        yield return true;

        FillNotes(GameNotePrefabContainer.TouchTapB, touchParent, touchParent, (List<TouchNoteB>)TouchBObjList.GetValue(ctrl), 64);
        FillNotes(GameNotePrefabContainer.TouchHoldC, touchHoldParent, touchHoldParent, (List<TouchHoldC>)TouchBHoldObjList.GetValue(ctrl), 64);
        FillNotes(GameNotePrefabContainer.TouchTapC, touchCTapParent, touchCTapParent, (List<TouchNoteC>)TouchCTapObjList.GetValue(ctrl), 8);
        FillNotes(GameNotePrefabContainer.TouchHoldC, touchCHoldParent, touchCHoldParent, (List<TouchHoldC>)TouchCHoldObjList.GetValue(ctrl), 8);
        FillSlides(GameNotePrefabContainer.Slide, slideParent, (List<SlideRoot>)SlideObjList.GetValue(ctrl), 24);
        FillSlideFans(GameNotePrefabContainer.SlideFan, fanSlideParent, (List<SlideFan>)FanSlideObjList.GetValue(ctrl), 4);
        FillSlideJudges(GameNotePrefabContainer.SlideJudge, slideJudgeParent, (List<SlideJudge>)JudgeSlideList.GetValue(ctrl), 16);
        FillGuides(GameNotePrefabContainer.Guide, guideParent, (List<NoteGuide>)GuideObjList.GetValue(ctrl), 128);
        FillBarGuides(GameNotePrefabContainer.BarGuide, barGuideParent, (List<BarGuide>)BarGuideObjList.GetValue(ctrl), 12);
        yield return true;

        var arrows = (List<SpriteRenderer>)ArrowObjList.GetValue(ctrl);
        for (var i = 0; i < 640; i++)
        {
            var sr = PreparedGamePool.TakeInactive(GameNotePrefabContainer.Arrow, slideParent);
            sr.gameObject.SetActive(false);
            arrows.Add(sr);
        }
        yield return true;

        var breakArrows = (List<BreakSlide>)BreakArrowObjList.GetValue(ctrl);
        for (var i = 0; i < 640; i++)
        {
            var bs = PreparedGamePool.TakeInactive(GameNotePrefabContainer.BreakArrow, slideParent);
            bs.gameObject.SetActive(false);
            breakArrows.Add(bs);
        }
        PrebuiltPools.Add(ctrl);
    }

    private static void BuildLaunchers(GameCtrl ctrl)
    {
        var launchers = new List<GameObject>(8);
        var bLaunchers = new List<GameObject>(8);
        var eLaunchers = new List<GameObject>(8);
        var aLaunchers = new List<GameObject>(8);
        var dLaunchers = new List<GameObject>(8);
        var cLaunchers = new List<GameObject>(1);
        var slideLaunchers = new List<GameObject>(1);

        var effects = new List<TouchEffect>(8);
        var effectsB = new List<TouchEffect>(8);
        var effectsE = new List<TouchEffect>(8);
        var effectsA = new List<TouchEffect>(8);
        var effectsD = new List<TouchEffect>(8);
        var effectsC = new List<TouchEffect>(1);

        var grades = new List<JudgeGrade>(8);
        var gradesB = new List<JudgeTouchGrade>(8);
        var gradesE = new List<JudgeTouchGrade>(8);
        var gradesA = new List<JudgeTouchGrade>(8);
        var gradesD = new List<JudgeTouchGrade>(8);
        var gradesC = new List<JudgeTouchGrade>(1);

        var resB = new List<TouchReserve>(8);
        var resE = new List<TouchReserve>(8);
        var resA = new List<TouchReserve>(8);
        var resD = new List<TouchReserve>(8);
        var resC = new List<TouchReserve>(1);

        var noteLayer = ((GameObject)NoteLauncherLayer.GetValue(ctrl)).transform;
        var bLayer = ((GameObject)TouchBLauncherLayer.GetValue(ctrl)).transform;
        var eLayer = ((GameObject)TouchELauncherLayer.GetValue(ctrl)).transform;
        var aLayer = ((GameObject)TouchALauncherLayer.GetValue(ctrl)).transform;
        var dLayer = ((GameObject)TouchDLauncherLayer.GetValue(ctrl)).transform;
        var cLayer = ((GameObject)TouchCLauncherLayer.GetValue(ctrl)).transform;
        var slideLayer = ((GameObject)SlideLaneLayer.GetValue(ctrl)).transform;
        var trackSkipLayer = TrackSkipLaneLayer.GetValue(ctrl) as GameObject;

        for (var i = 0; i < 8; i++)
        {
            var z = -22.5f + -45f * i;
            var z2 = -45f * i;

            var noteGo = PreparedGamePool.TakeLauncher(GameNotePrefabContainer.NoteLauncher, noteLayer);
            noteGo.transform.rotation = Quaternion.Euler(0f, 0f, z);
            launchers.Add(noteGo);

            var bGo = PreparedGamePool.TakeLauncher(GameNotePrefabContainer.TouchBLauncher, bLayer);
            bGo.transform.rotation = Quaternion.Euler(0f, 0f, z);
            bLaunchers.Add(bGo);

            var eGo = PreparedGamePool.TakeLauncher(GameNotePrefabContainer.TouchELauncher, eLayer);
            eGo.transform.rotation = Quaternion.Euler(0f, 0f, z2);
            eLaunchers.Add(eGo);

            var aGo = PreparedGamePool.TakeLauncher(GameNotePrefabContainer.TouchALauncher, aLayer);
            aGo.transform.rotation = Quaternion.Euler(0f, 0f, z);
            aLaunchers.Add(aGo);

            var dGo = PreparedGamePool.TakeLauncher(GameNotePrefabContainer.TouchDLauncher, dLayer);
            dGo.transform.rotation = Quaternion.Euler(0f, 0f, z2);
            dLaunchers.Add(dGo);

            var endTr = noteGo.transform.Find("NoteEnd");
            effects.Add(PreparedGamePool.TakeLauncher(GameNotePrefabContainer.TouchEffect, endTr));
            var grade = PreparedGamePool.TakeLauncher(GameNotePrefabContainer.JudgeGrade, endTr);
            grade.gameObject.SetActive(false);
            grades.Add(grade);
        }

        FillTouchLane(bLaunchers, effectsB, gradesB, resB, -67.5f);
        FillTouchLane(eLaunchers, effectsE, gradesE, resE, -90f);
        FillTouchLane(aLaunchers, effectsA, gradesA, resA, -67.5f);
        FillTouchLane(dLaunchers, effectsD, gradesD, resD, -90f);

        var cGo = PreparedGamePool.TakeLauncher(GameNotePrefabContainer.TouchCLauncher, cLayer);
        var cEnd = cGo.transform.Find("NoteEnd");
        cLaunchers.Add(cGo);
        effectsC.Add(PreparedGamePool.TakeLauncher(GameNotePrefabContainer.TouchEffect, cEnd));
        var gradeC = PreparedGamePool.TakeLauncher(GameNotePrefabContainer.TouchJudgeGrade, cEnd);
        gradeC.gameObject.SetActive(false);
        gradesC.Add(gradeC);
        resC.Add(PreparedGamePool.TakeLauncher(GameNotePrefabContainer.TouchReserve, cEnd));

        slideLaunchers.Add(PreparedGamePool.TakeLauncher(GameNotePrefabContainer.SlideLauncher, slideLayer));

        if (trackSkipLayer != null)
            TrackSkipObj.SetValue(ctrl, PreparedGamePool.TakeLauncher(GameNotePrefabContainer.TrackSkip, trackSkipLayer.transform));

        TapCEffectObj.SetValue(ctrl, ((GameObject)TapCEffectObject.GetValue(ctrl)).GetComponent<TapCEffect>());

        LauncherList.SetValue(ctrl, launchers);
        TouchBLauncherList.SetValue(ctrl, bLaunchers);
        TouchELauncherList.SetValue(ctrl, eLaunchers);
        TouchALauncherList.SetValue(ctrl, aLaunchers);
        TouchDLauncherList.SetValue(ctrl, dLaunchers);
        TouchCLauncherList.SetValue(ctrl, cLaunchers);
        SlideLauncherList.SetValue(ctrl, slideLaunchers);

        TouchEffectList.SetValue(ctrl, effects);
        TouchEffectBList.SetValue(ctrl, effectsB);
        TouchEffectEList.SetValue(ctrl, effectsE);
        TouchEffectAList.SetValue(ctrl, effectsA);
        TouchEffectDList.SetValue(ctrl, effectsD);
        TouchEffectCList.SetValue(ctrl, effectsC);

        JudgeGradeList.SetValue(ctrl, grades);
        JudgeTouchBList.SetValue(ctrl, gradesB);
        JudgeTouchEList.SetValue(ctrl, gradesE);
        JudgeTouchAList.SetValue(ctrl, gradesA);
        JudgeTouchDList.SetValue(ctrl, gradesD);
        JudgeTouchCList.SetValue(ctrl, gradesC);

        ReserveBList.SetValue(ctrl, resB);
        ReserveEList.SetValue(ctrl, resE);
        ReserveAList.SetValue(ctrl, resA);
        ReserveDList.SetValue(ctrl, resD);
        ReserveCList.SetValue(ctrl, resC);
        JudgeSlideList.SetValue(ctrl, new List<SlideJudge>(16));

        NoteStartPos.SetValue(null, launchers[0].transform.Find("NoteStart").localPosition.y);
        NoteEndPos.SetValue(null, launchers[0].transform.Find("NoteEnd").localPosition.y);
        var touchY = (float[])TouchStartPosY.GetValue(null);
        touchY[0] = bLaunchers[0].transform.Find("NoteStart").localPosition.y;
        touchY[1] = 0f;
        touchY[2] = eLaunchers[0].transform.Find("NoteStart").localPosition.y;
        touchY[3] = aLaunchers[0].transform.Find("NoteStart").localPosition.y;
        touchY[4] = dLaunchers[0].transform.Find("NoteStart").localPosition.y;

        TapObjList.SetValue(ctrl, new List<TapNote>(64));
        HoldObjList.SetValue(ctrl, new List<HoldNote>(64));
        BreakHoldObjList.SetValue(ctrl, new List<BreakHoldNote>(64));
        StarObjList.SetValue(ctrl, new List<StarNote>(64));
        BreakObjList.SetValue(ctrl, new List<BreakNote>(64));
        BreakStarObjList.SetValue(ctrl, new List<BreakStarNote>(64));
        BarGuideObjList.SetValue(ctrl, new List<BarGuide>(12));
        TouchBObjList.SetValue(ctrl, new List<TouchNoteB>(64));
        TouchCTapObjList.SetValue(ctrl, new List<TouchNoteC>(8));
        TouchBHoldObjList.SetValue(ctrl, new List<TouchHoldC>(64));
        TouchCHoldObjList.SetValue(ctrl, new List<TouchHoldC>(8));
        SlideObjList.SetValue(ctrl, new List<SlideRoot>(24));
        GuideObjList.SetValue(ctrl, new List<NoteGuide>(128));
        FanSlideObjList.SetValue(ctrl, new List<SlideFan>(4));
        ArrowObjList.SetValue(ctrl, new List<SpriteRenderer>(640));
        BreakArrowObjList.SetValue(ctrl, new List<BreakSlide>(640));
    }

    private static void FillTouchLane(List<GameObject> launchers, List<TouchEffect> effects, List<JudgeTouchGrade> grades, List<TouchReserve> reserves, float baseDeg)
    {
        for (var i = 0; i < 8; i++)
        {
            var endTr = launchers[i].transform.Find("NoteEnd");
            effects.Add(PreparedGamePool.TakeLauncher(GameNotePrefabContainer.TouchEffect, endTr));
            var grade = PreparedGamePool.TakeLauncher(GameNotePrefabContainer.TouchJudgeGrade, endTr);
            grade.gameObject.SetActive(false);
            grades.Add(grade);
            var res = PreparedGamePool.TakeLauncher(GameNotePrefabContainer.TouchReserve, endTr);
            res.transform.localRotation = Quaternion.Euler(0f, 0f, baseDeg + -45f * i);
            reserves.Add(res);
        }
    }

    private static Transform MakePoolParent(GameCtrl ctrl, FieldInfo field, string name, Transform root)
    {
        var go = new GameObject(name) { transform = { parent = root } };
        field.SetValue(ctrl, go);
        return go.transform;
    }

    private static void FillNotes<T>(T prefab, Transform host, Transform logicalParent, List<T> list, int count) where T : NoteBase
    {
        for (var i = 0; i < count; i++)
        {
            var note = PreparedGamePool.TakeInactive(prefab, host);
            note.gameObject.SetActive(false);
            note.ParentTransform = logicalParent;
            list.Add(note);
        }
    }

    private static void FillSlides(SlideRoot prefab, Transform host, List<SlideRoot> list, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var item = PreparedGamePool.TakeInactive(prefab, host);
            item.gameObject.SetActive(false);
            item.ParentTransform = host;
            list.Add(item);
        }
    }

    private static void FillSlideFans(SlideFan prefab, Transform host, List<SlideFan> list, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var item = PreparedGamePool.TakeInactive(prefab, host);
            item.gameObject.SetActive(false);
            item.ParentTransform = host;
            list.Add(item);
        }
    }

    private static void FillSlideJudges(SlideJudge prefab, Transform host, List<SlideJudge> list, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var item = PreparedGamePool.TakeInactive(prefab, host);
            item.gameObject.SetActive(false);
            item.ParentTransform = host;
            list.Add(item);
        }
    }

    private static void FillGuides(NoteGuide prefab, Transform host, List<NoteGuide> list, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var item = PreparedGamePool.TakeInactive(prefab, host);
            item.gameObject.SetActive(false);
            item.ParentTransform = host;
            list.Add(item);
        }
    }

    private static void FillBarGuides(BarGuide prefab, Transform host, List<BarGuide> list, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var item = PreparedGamePool.TakeInactive(prefab, host);
            item.gameObject.SetActive(false);
            item.ParentTransform = host;
            list.Add(item);
        }
    }

    // Runs only the fast UserOption/SessionInfo bindings on a pre-assembled GameCtrl (~1ms).
    private static bool BeforeCreateNoteLauncher(GameCtrl __instance)
    {
        if (!PrebuiltLaunchers.Remove(__instance)) return true;

        var monIndex = (int)CtrlMonIndex.GetValue(__instance);
        var gameMode = (GameMonitor.GameModeEnum)CtrlGameMode.GetValue(__instance);
        var score = Singleton<GamePlayManager>.Instance.GetGameScore(monIndex);
        var opt = score.UserOption;
        if (GameManager.IsRhythmTestMusicID(monIndex)) opt.DispJudge = OptionDispjudgeID.Type2A;

        if (gameMode == GameMonitor.GameModeEnum.Tutorial)
        {
            foreach (var go in (List<GameObject>)LauncherList.GetValue(__instance))
                go.transform.Find("NoteStart").gameObject.SetActive(true);
        }

        var effects = (List<TouchEffect>)TouchEffectList.GetValue(__instance);
        var grades = (List<JudgeGrade>)JudgeGradeList.GetValue(__instance);
        for (var i = 0; i < effects.Count; i++)
        {
            effects[i].SetUpParticle(monIndex);
            grades[i].SetLedSetting(i, monIndex);
            grades[i].SetOption(opt.DispJudge, (int)opt.DispJudgePos);
        }

        ((TapCEffect)TapCEffectObj.GetValue(__instance)).SetUpParticle(monIndex);

        BindTouchLane((List<TouchEffect>)TouchEffectBList.GetValue(__instance), (List<JudgeTouchGrade>)JudgeTouchBList.GetValue(__instance), (List<TouchReserve>)ReserveBList.GetValue(__instance), monIndex, opt);
        BindTouchLane((List<TouchEffect>)TouchEffectEList.GetValue(__instance), (List<JudgeTouchGrade>)JudgeTouchEList.GetValue(__instance), (List<TouchReserve>)ReserveEList.GetValue(__instance), monIndex, opt);
        BindTouchLane((List<TouchEffect>)TouchEffectAList.GetValue(__instance), (List<JudgeTouchGrade>)JudgeTouchAList.GetValue(__instance), (List<TouchReserve>)ReserveAList.GetValue(__instance), monIndex, opt);
        BindTouchLane((List<TouchEffect>)TouchEffectDList.GetValue(__instance), (List<JudgeTouchGrade>)JudgeTouchDList.GetValue(__instance), (List<TouchReserve>)ReserveDList.GetValue(__instance), monIndex, opt);
        BindTouchLane((List<TouchEffect>)TouchEffectCList.GetValue(__instance), (List<JudgeTouchGrade>)JudgeTouchCList.GetValue(__instance), (List<TouchReserve>)ReserveCList.GetValue(__instance), monIndex, opt);

        if (TrackSkipObj.GetValue(__instance) is TrackSkip skip)
        {
            var userData = Singleton<UserDataManager>.Instance.GetUserData(monIndex);
            int difficulty = score.SessionInfo.difficulty, musicId = score.SessionInfo.musicId;
            int myBest = 0, rivalBest = 0;
            if (userData.ScoreDic[difficulty].TryGetValue(musicId, out var userScore) && userScore != null)
                myBest = (int)userScore.achivement;
            foreach (var rival in userData.SelectMusicRivalScoreDataList)
            {
                if (!rival.isMyScore && !rival.isDummy && rival.isView && rival.Achievement > 0)
                {
                    rivalBest = rival.Achievement;
                    break;
                }
            }
            skip.Initialize(monIndex, myBest, rivalBest);
            var qr = new QuickRetry();
            qr.Initialize(monIndex);
            QuickRetryField.SetValue(__instance, qr);
        }
        return false;
    }

    private static void BindTouchLane(List<TouchEffect> effects, List<JudgeTouchGrade> grades, List<TouchReserve> reserves, int monIndex, UserOption opt)
    {
        for (var i = 0; i < effects.Count; i++)
        {
            effects[i].SetUpParticle(monIndex);
            grades[i].SetOption(opt.DispJudge, (int)opt.DispJudgeTouchPos);
            reserves[i].Initialize(monIndex);
        }
    }

    private static bool BeforeCreateNotePool(GameCtrl __instance)
    {
        if (!PrebuiltPools.Remove(__instance)) return true;
        var monIndex = (int)CtrlMonIndex.GetValue(__instance);
        var dispJudge = Singleton<GamePlayManager>.Instance.GetGameScore(monIndex).UserOption.DispJudge;
        foreach (var sj in (List<SlideJudge>)JudgeSlideList.GetValue(__instance))
            sj.SetOption(dispJudge);
        return false;
    }

    // Skips instantiating an unused GameCtrl on the hidden GameMonitor while split (after first-song shader preload).
    private static bool BeforeGameMonitorInit(GameMonitor __instance, int monIndex, bool active)
    {
        if (!DualSideRuntime.Seeded || active || !PreparedGamePool.SpritesPreloaded) return true;
        if (MonGameMode?.GetValue(__instance) is not GameMonitor.GameModeEnum.Game) return true;

        BaseMonIndex?.SetValue(__instance, monIndex);
        BaseActive?.SetValue(__instance, false);
        if (BaseMain?.GetValue(__instance) is Component main) main.gameObject.SetActive(true);
        if (BaseSub?.GetValue(__instance) is Component sub) sub.gameObject.SetActive(false);
        MonNoteMng?.SetValue(__instance, NotesManager.Instance(monIndex));
        MonResultEnd?.SetValue(__instance, false);
        MonAnyActive?.SetValue(__instance, false);
        MonBarTime?.SetValue(__instance, 0f);
        if (MonDispCtrl?.GetValue(__instance) is GameObjectCtrl dispCtrl) dispCtrl.gameObject.SetActive(false);
        return false;
    }

    private static bool HasGameController(GameMonitor __instance) => MonGameCtrl?.GetValue(__instance) != null;
}