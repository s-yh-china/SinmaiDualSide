using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Emit;
using DB;
using HarmonyLib;
using MAI2.Util;
using Manager;
using Monitor;
using Monitor.MusicSelect.ChainList;
using Process;
using SinmaiDualSide.Core;
using UnityEngine;
using Type = System.Type;

namespace SinmaiDualSide.Perf;

// Shares read-only tab/medal sprite tables across MusicSelectMonitors and short-circuits hidden-screen init/updates.
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class MusicSelectFastInit
{
    private sealed class SharedMsSprites
    {
        internal Sprite Other;
        internal Dictionary<int, Sprite> Genre, Level, Name, RankTab, Version, Tournament, Option;
        internal Sprite[] Fcap, Rank, Comp;
    }

    private static readonly FieldInfo MsGenreListField = AccessTools.Field(typeof(MusicSelectMonitor), "_genreChainList");
    private static readonly FieldInfo MsProcessField = AccessTools.Field(typeof(MusicSelectMonitor), "_musicSelect");
    private static readonly FieldInfo MsAssetMgrField = AccessTools.Field(typeof(MusicSelectMonitor), "_assetManager");
    private static readonly FieldInfo MsBtnCtrlField = AccessTools.Field(typeof(MusicSelectMonitor), "_buttonController");
    private static readonly FieldInfo MsDiffCtrlField = AccessTools.Field(typeof(MusicSelectMonitor), "_difficultyContoroller");
    private static readonly FieldInfo MsOptionSummaryField = AccessTools.Field(typeof(MusicSelectMonitor), "_optionSummary");
    private static readonly FieldInfo MsBaseMonIndexField = AccessTools.Field(typeof(MonitorBase), "monitorIndex");
    private static readonly FieldInfo MsBaseActiveField = AccessTools.Field(typeof(MonitorBase), "isPlayerActive");
    private static readonly FieldInfo MsOtherSpriteField = AccessTools.Field(typeof(MusicSelectMonitor), "_otherSprite");
    private static readonly FieldInfo MsGenreSpriteField = AccessTools.Field(typeof(MusicSelectMonitor), "_genreSprite");
    private static readonly FieldInfo MsLevelSpriteField = AccessTools.Field(typeof(MusicSelectMonitor), "_levelSprite");
    private static readonly FieldInfo MsNameSpriteField = AccessTools.Field(typeof(MusicSelectMonitor), "_nameSprite");
    private static readonly FieldInfo MsRankTabSpriteField = AccessTools.Field(typeof(MusicSelectMonitor), "_rankTabSprite");
    private static readonly FieldInfo MsVersionSpriteField = AccessTools.Field(typeof(MusicSelectMonitor), "_versionSprite");
    private static readonly FieldInfo MsTournamentSpriteField = AccessTools.Field(typeof(MusicSelectMonitor), "_tournamentSprite");
    private static readonly FieldInfo MsOptionSpriteField = AccessTools.Field(typeof(MusicSelectMonitor), "_optionSprite");
    private static readonly FieldInfo MsFcapSpriteField = AccessTools.Field(typeof(MusicSelectMonitor), "_fcapSprite");
    private static readonly FieldInfo MsRankSpriteField = AccessTools.Field(typeof(MusicSelectMonitor), "_rankSprite");
    private static readonly FieldInfo MsCompSpriteField = AccessTools.Field(typeof(MusicSelectMonitor), "_compSprite");
    private static readonly MethodInfo GenreStopAnimMethod = AccessTools.Method(typeof(GenreSelectChainList), "StopAnimatoinAll", Type.EmptyTypes);

    private static SharedMsSprites _sharedMsSprites;

    internal static bool HasSharedSprites => _sharedMsSprites != null;

    internal static void Install(HarmonyLib.Harmony h)
    {
        h.Patch(AccessTools.Method(typeof(MusicSelectMonitor), nameof(MusicSelectMonitor.Initialize), [typeof(int), typeof(bool)]),
            prefix: new HarmonyMethod(typeof(MusicSelectFastInit), nameof(BeforeMsMonitorInit)),
            transpiler: new HarmonyMethod(typeof(MusicSelectFastInit), nameof(PatchMsMonitorInit)));

        var skipInactiveMs = new HarmonyMethod(typeof(MusicSelectFastInit), nameof(SkipInactiveMsMonitor));
        foreach (var name in new[]
        {
            nameof(MusicSelectMonitor.ViewUpdate),
            nameof(MusicSelectMonitor.UpdateRivalScore),
            nameof(MusicSelectMonitor.SetRivalScore),
            nameof(MusicSelectMonitor.UpdateActiveRivalData),
            nameof(MusicSelectMonitor.SetActiveRivalData),
            nameof(MusicSelectMonitor.ChangeRivalScoreType),
            nameof(MusicSelectMonitor.UpdateNationalDataObject),
            nameof(MusicSelectMonitor.SetNationalData),
            nameof(MusicSelectMonitor.UpdateActiveNationalData),
            nameof(MusicSelectMonitor.SetActiveNationalData),
            nameof(MusicSelectMonitor.ChangeNationalDataDisplayType)
        })
        {
            var m = AccessTools.Method(typeof(MusicSelectMonitor), name);
            if (m != null) h.Patch(m, prefix: skipInactiveMs);
        }
    }

    internal static void EnsureSharedSprites(AssetManager assetMgr)
    {
        if (_sharedMsSprites == null && assetMgr != null) GetOrBuildSharedMsSprites(assetMgr);
    }

    public static void ApplySharedSpritesForMonitor(MusicSelectMonitor mon)
    {
        if (mon == null || MsAssetMgrField?.GetValue(mon) is not AssetManager assetMgr) return;
        ApplySharedMsSprites(mon, GetOrBuildSharedMsSprites(assetMgr));
    }

    private static bool SkipInactiveMsMonitor(MusicSelectMonitor __instance) => !DualSideRuntime.Seeded || __instance.IsActive();

    // Short-circuits hidden MusicSelectMonitor.Initialize while preserving shared read-only tab/medal sprite tables for MonitorArray[0].
    private static bool BeforeMsMonitorInit(MusicSelectMonitor __instance, int playerIndex, bool isActive)
    {
        if (!DualSideRuntime.Seeded || isActive || __instance == null) return true;

        MsBaseMonIndexField?.SetValue(__instance, playerIndex);
        MsBaseActiveField?.SetValue(__instance, false);
        if (MsBtnCtrlField?.GetValue(__instance) is Component btn) btn.gameObject.SetActive(false);
        if (MsDiffCtrlField?.GetValue(__instance) is Component diff) diff.gameObject.SetActive(false);
        if (MsOptionSummaryField?.GetValue(__instance) is Component summary) summary.gameObject.SetActive(false);
        __instance.SetBlur(false);

        if (MsAssetMgrField?.GetValue(__instance) is AssetManager assetMgr)
            ApplySharedMsSprites(__instance, GetOrBuildSharedMsSprites(assetMgr));
        if (MsProcessField?.GetValue(__instance) is IMusicSelectProcess proc)
            proc.SendMessage(new Message(ProcessType.CommonProcess, 20020, playerIndex, false));
        return false;
    }

    private static SharedMsSprites GetOrBuildSharedMsSprites(AssetManager assetMgr)
    {
        if (_sharedMsSprites != null) return _sharedMsSprites;
        var dm = Singleton<DataManager>.Instance;
        var s = new SharedMsSprites
        {
            Other = assetMgr.GetTabTitleSprite("UI_CLC_TabTitle_Others"),
            Genre = new Dictionary<int, Sprite>(),
            Level = new Dictionary<int, Sprite>(),
            Name = new Dictionary<int, Sprite>(),
            RankTab = new Dictionary<int, Sprite>(),
            Version = new Dictionary<int, Sprite>(),
            Tournament = new Dictionary<int, Sprite>(),
            Option = new Dictionary<int, Sprite>(),
            Fcap = new Sprite[5],
            Rank = new Sprite[14],
            Comp = new Sprite[3]
        };
        foreach (int id in Enum.GetValues(typeof(Manager.MaiStudio.MusicGenreName.Table)))
            s.Genre[id] = assetMgr.GetTabTitleSprite(dm.GetMusicGenre(id).FileName);
        foreach (int id in Enum.GetValues(typeof(Manager.MaiStudio.MusicLevelName.Table)))
            s.Level[id] = assetMgr.GetTabTitleSprite(dm.GetMusicLevel(id).FileName);
        foreach (int id in Enum.GetValues(typeof(Manager.MaiStudio.MusicNameSortName.Table)))
            s.Name[id] = assetMgr.GetTabTitleSprite(dm.GetMusicNameSort(id).FileName);

        string[] rankTabPaths =
        [
            "Common/Sprites/RankImage/UI_TTR_Rank_D", "Common/Sprites/RankImage/UI_TTR_Rank_C",
            "Common/Sprites/RankImage/UI_TTR_Rank_B", "Common/Sprites/RankImage/UI_TTR_Rank_BB",
            "Common/Sprites/RankImage/UI_CMN_TabTitle_Rank_BBB", "Common/Sprites/RankImage/UI_CMN_TabTitle_Rank_A",
            "Common/Sprites/RankImage/UI_CMN_TabTitle_Rank_AA", "Common/Sprites/RankImage/UI_CMN_TabTitle_Rank_AAA",
            "Common/Sprites/RankImage/UI_CMN_TabTitle_Rank_S", "Common/Sprites/RankImage/UI_CMN_TabTitle_Rank_Sp",
            "Common/Sprites/RankImage/UI_CMN_TabTitle_Rank_SS", "Common/Sprites/RankImage/UI_CMN_TabTitle_Rank_SSp",
            "Common/Sprites/RankImage/UI_CMN_TabTitle_Rank_SSS", "Common/Sprites/RankImage/UI_CMN_TabTitle_Rank_SSSp"
        ];
        foreach (int id in Enum.GetValues(typeof(Manager.MaiStudio.MusicClearRankName.Table)))
            s.RankTab[id] = AssetWarmup.Load<Sprite>(rankTabPaths[id]);

        var versions = dm.GetMusicVersions();
        for (var i = 0; i < versions.Count; i++)
            s.Version[i] = assetMgr.GetTabTitleSprite(dm.GetMusicVersion(i).FileName);
        foreach (var kv in Singleton<ScoreRankingManager>.Instance.ScoreRankings)
        {
            var tex = assetMgr.GetScoreRankingTexture2D(kv.Value.Id);
            s.Tournament[kv.Key] = tex != null
                ? Sprite.Create(tex, new Rect(0f, 0f, tex.width, tex.height), new Vector2(0.5f, 0.5f))
                : null;
        }
        for (var opt = OptionCategoryID.SpeedSetting; opt < OptionCategoryID.End; opt++)
            s.Option[(int)opt] = assetMgr.GetTabTitleSprite(opt.GetFilename());

        s.Fcap[1] = AssetWarmup.Load<Sprite>("Process/MusicSelect/Sprites/MusicSelect/Medal/UI_MSS_Allclear_Icon_FC");
        s.Fcap[2] = AssetWarmup.Load<Sprite>("Process/MusicSelect/Sprites/MusicSelect/Medal/UI_MSS_Allclear_Icon_FCp");
        s.Fcap[3] = AssetWarmup.Load<Sprite>("Process/MusicSelect/Sprites/MusicSelect/Medal/UI_MSS_Allclear_Icon_AP");
        s.Fcap[4] = AssetWarmup.Load<Sprite>("Process/MusicSelect/Sprites/MusicSelect/Medal/UI_MSS_Allclear_Icon_APp");
        s.Rank[8] = AssetWarmup.Load<Sprite>("Common/Sprites/RankImage/UI_MSS_Allclear_Icon_S");
        s.Rank[9] = AssetWarmup.Load<Sprite>("Common/Sprites/RankImage/UI_MSS_Allclear_Icon_Sp");
        s.Rank[10] = AssetWarmup.Load<Sprite>("Common/Sprites/RankImage/UI_MSS_Allclear_Icon_SS");
        s.Rank[11] = AssetWarmup.Load<Sprite>("Common/Sprites/RankImage/UI_MSS_Allclear_Icon_SSp");
        s.Rank[12] = AssetWarmup.Load<Sprite>("Common/Sprites/RankImage/UI_MSS_Allclear_Icon_SSS");
        s.Rank[13] = AssetWarmup.Load<Sprite>("Common/Sprites/RankImage/UI_MSS_Allclear_Icon_SSSp");
        s.Comp[1] = AssetWarmup.Load<Sprite>("Process/MusicSelect/Sprites/MusicSelect/Medal/UI_MSS_Allclear_Icon_DX_Silver");
        s.Comp[2] = AssetWarmup.Load<Sprite>("Process/MusicSelect/Sprites/MusicSelect/Medal/UI_MSS_Allclear_Icon_DX_Gold");
        return _sharedMsSprites = s;
    }

    private static void ApplySharedMsSprites(MusicSelectMonitor mon, SharedMsSprites s)
    {
        MsOtherSpriteField?.SetValue(mon, s.Other);
        MsGenreSpriteField?.SetValue(mon, s.Genre);
        MsLevelSpriteField?.SetValue(mon, s.Level);
        MsNameSpriteField?.SetValue(mon, s.Name);
        MsRankTabSpriteField?.SetValue(mon, s.RankTab);
        MsVersionSpriteField?.SetValue(mon, s.Version);
        MsTournamentSpriteField?.SetValue(mon, s.Tournament);
        MsOptionSpriteField?.SetValue(mon, s.Option);
        MsFcapSpriteField?.SetValue(mon, s.Fcap);
        MsRankSpriteField?.SetValue(mon, s.Rank);
        MsCompSpriteField?.SetValue(mon, s.Comp);
    }

    private static IEnumerable<CodeInstruction> PatchMsMonitorInit(IEnumerable<CodeInstruction> instructions, ILGenerator il)
    {
        var isActiveMission = AccessTools.Method(typeof(UserData), nameof(UserData.IsActiveMission), Type.EmptyTypes);
        var checkMission = AccessTools.Method(typeof(StagedStart), nameof(StagedStart.ShouldInitMission));
        var applySprites = AccessTools.Method(typeof(MusicSelectFastInit), nameof(ApplySharedSpritesForMonitor));

        var code = new List<CodeInstruction>(instructions);
        for (var i = 0; i < code.Count; i++)
        {
            if (isActiveMission != null && code[i].Calls(isActiveMission))
            {
                var loadSelf = new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(code[i]);
                code[i] = new CodeInstruction(OpCodes.Call, checkMission);
                code.Insert(i, loadSelf);
                i++;
            }
        }

        var spriteStart = -1;
        var spriteEnd = -1;
        for (var i = 2; i < code.Count; i++)
        {
            if (spriteStart < 0 && MsGenreSpriteField != null && code[i].StoresField(MsGenreSpriteField)
                && code[i - 2].opcode == OpCodes.Ldarg_0 && code[i - 1].opcode == OpCodes.Newobj)
            {
                spriteStart = i - 2;
            }
            else if (spriteStart >= 0 && GenreStopAnimMethod != null && code[i].Calls(GenreStopAnimMethod)
                && MsGenreListField != null && code[i - 2].opcode == OpCodes.Ldarg_0 && code[i - 1].LoadsField(MsGenreListField))
            {
                spriteEnd = i - 2;
                break;
            }
        }

        if (spriteStart >= 0 && spriteEnd > spriteStart && applySprites != null)
        {
            var skipLabel = il.DefineLabel();
            code[spriteEnd].labels.Add(skipLabel);
            var loadSelf = new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(code[spriteStart]);
            code.InsertRange(spriteStart,
            [
                loadSelf,
                new CodeInstruction(OpCodes.Call, applySprites),
                new CodeInstruction(OpCodes.Br, skipLabel)
            ]);
        }

        return code;
    }
}