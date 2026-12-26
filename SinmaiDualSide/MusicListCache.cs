using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using MAI2.Util;
using Manager;
using MelonLoader;
using Process;
using Type = System.Type;

namespace SinmaiDualSide;

// Caches the 15 ReadOnlyCollection song lists produced by MusicSelectProcess.registerMusic within the same split credit.
internal static class MusicListCache
{
    private static readonly string[] CachedFieldNames =
    {
        "_newCombineMusicDataList",
        "_combineRankingDataList",
        "_combineSpecialRomDataList",
        "_combineTournamentDataListList",
        "_combineCircleDataList",
        "_combineFavouriteDataList",
        "_combineRatingDataList",
        "_combineBonusDataList",
        "_combineGhostDataList",
        "_combineMapTaskDataList",
        "_combineChallengeDataList",
        "_combineRecommendRateDataList",
        "_combineMaiListDataList",
        "_combineUtageDataList",
    };

    private static FieldInfo[] _cachedFields;
    private static FieldInfo _connectListField;
    private static FieldInfo _favListField;
    private static FieldInfo _rateListField;
    private static FieldInfo _utage1PField;
    private static FieldInfo _utage2PField;
    private static MethodInfo _setConnectData;

    [PerSide] private static string _snapshotKey;
    [PerSide] private static object[] _cachedValues;
    private static int _hits, _misses;

    internal static void Install(HarmonyLib.Harmony h)
    {
        var t = typeof(MusicSelectProcess);
        _cachedFields = new FieldInfo[CachedFieldNames.Length];
        for (int i = 0; i < CachedFieldNames.Length; i++)
        {
            _cachedFields[i] = AccessTools.Field(t, CachedFieldNames[i]);
            if (_cachedFields[i] == null)
            {
                MelonLogger.Warning($"[DualSide] MusicListCache field missing: {CachedFieldNames[i]}");
                return;
            }
        }
        _connectListField = AccessTools.Field(t, "_connectCombineMusicDataList");
        _favListField = AccessTools.Field(t, "_favouriteMusicList");
        _rateListField = AccessTools.Field(t, "_rateMusicList");
        _utage1PField = AccessTools.Field(t, "_canUnlockUtage1P");
        _utage2PField = AccessTools.Field(t, "_canUnlockUtage2P");
        _setConnectData = AccessTools.Method(t, "SetConnectData", Type.EmptyTypes);

        var reg = AccessTools.Method(t, "registerMusic");
        if (reg == null || _connectListField == null) return;
        h.Patch(reg,
            prefix: new HarmonyMethod(typeof(MusicListCache), nameof(BeforeRegisterMusic)),
            postfix: new HarmonyMethod(typeof(MusicListCache), nameof(AfterRegisterMusic)));
        h.Patch(AccessTools.Method(typeof(AdvertiseProcess), "OnStart"),
            postfix: new HarmonyMethod(typeof(MusicListCache), nameof(Invalidate)));
        h.Patch(AccessTools.Method(typeof(EntryProcess), "OnStart"),
            postfix: new HarmonyMethod(typeof(MusicListCache), nameof(Invalidate)));
    }

    private static void Invalidate()
    {
        _snapshotKey = null;
        _cachedValues = null;
    }

    internal static void OnParted()
    {
        // First split MusicSelectProcess per side rebuilds cleanly for its solo seat, then subsequent returns hit cache.
        int was = DualSide.Switch(0);
        try { Invalidate(); } finally { DualSide.Switch(was); }
        was = DualSide.Switch(1);
        try { Invalidate(); } finally { DualSide.Switch(was); }
    }

    private static string BuildKey(MusicSelectProcess proc, int side)
    {
        string baseKey = NotesListCache.BuildSnapshot(side);
        if (baseKey == null) return null;
        int favCount = (_favListField?.GetValue(proc) as List<int>[])?[side]?.Count ?? 0;
        int rateCount = (_rateListField?.GetValue(proc) as Array)?.GetValue(side) is System.Collections.ICollection c ? c.Count : 0;
        bool openRating = GameManager.IsPassEffectOpenRatingFolder != null && side < GameManager.IsPassEffectOpenRatingFolder.Length && GameManager.IsPassEffectOpenRatingFolder[side];
        object u1 = _utage1PField?.GetValue(proc);
        object u2 = _utage2PField?.GetValue(proc);
        return $"{baseKey}|{favCount}|{rateCount}|{openRating}|{u1}|{u2}";
    }

    private static bool BeforeRegisterMusic(MusicSelectProcess __instance)
    {
        if (!DualSide.Seeded || DualSide.Current is not (0 or 1)) return true;
        int side = DualSide.Current;
        if (_cachedValues == null) { _misses++; return true; }
        string key = BuildKey(__instance, side);
        if (key == null || key != _snapshotKey) { _misses++; return true; }

        try
        {
            for (int i = 0; i < _cachedFields.Length; i++)
                _cachedFields[i].SetValue(__instance, _cachedValues[i]);
            _connectListField.SetValue(__instance, new List<MusicSelectProcess.CombineMusicSelectData>());
            if (!GameManager.IsFreedomMode && !GameManager.IsCourseMode)
                _setConnectData?.Invoke(__instance, null);
            _hits++;
            return false;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[DualSide] MusicListCache restore failed: {ex.Message}");
            Invalidate();
            _misses++;
            return true;
        }
    }

    private static void AfterRegisterMusic(MusicSelectProcess __instance)
    {
        if (!DualSide.Seeded || DualSide.Current is not (0 or 1)) return;
        int side = DualSide.Current;
        string key = BuildKey(__instance, side);
        if (key == null) return;
        var snap = new object[_cachedFields.Length];
        for (int i = 0; i < _cachedFields.Length; i++)
            snap[i] = _cachedFields[i].GetValue(__instance);
        _cachedValues = snap;
        _snapshotKey = key;
    }

    internal static void ReportStats()
    {
        if (_hits == 0 && _misses == 0) return;
        MelonLogger.Msg($"[DualSide] MusicListCache stats: hits={_hits} misses={_misses}");
    }
}