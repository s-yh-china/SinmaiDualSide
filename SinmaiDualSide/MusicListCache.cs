using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Reflection;
using HarmonyLib;
using MAI2.Util;
using Manager;
using Manager.UserDatas;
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

    private sealed class SortEntry
    {
        internal object Result;
        internal List<string> CategoryNames;
        internal bool IsLevel;
        internal bool IsRank;
        internal bool IsVersion;
    }

    private static FieldInfo[] _cachedFields;
    private static FieldInfo _connectListField;
    private static FieldInfo _favListField;
    private static FieldInfo _rateListField;
    private static FieldInfo _utage1PField;
    private static FieldInfo _utage2PField;
    private static FieldInfo _catSortField;
    private static FieldInfo _musicSortField;
    private static FieldInfo _playStatusField;
    private static FieldInfo _combineMusicDataListField;
    private static FieldInfo _combineMaiListField;
    private static PropertyInfo _catNameListProp;
    private static PropertyInfo _isLevelProp;
    private static PropertyInfo _isRankProp;
    private static PropertyInfo _isVersionProp;
    private static MethodInfo _setConnectData;

    [PerSide] private static string _snapshotKey;
    [PerSide] private static object[] _cachedValues;
    [PerSide] private static Dictionary<string, SortEntry> _sortCache;
    private static int _hits, _misses, _sortHits, _sortMisses;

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
        _catSortField = AccessTools.Field(t, "_categorySortSetting");
        _musicSortField = AccessTools.Field(t, "_musicSortSetting");
        _playStatusField = AccessTools.Field(t, "_playStatusSetting");
        _combineMusicDataListField = AccessTools.Field(t, "_combineMusicDataList");
        _combineMaiListField = AccessTools.Field(t, "_combineMaiListDataList");
        _catNameListProp = AccessTools.Property(t, "CategoryNameList");
        _isLevelProp = AccessTools.Property(t, "IsLevelCategory");
        _isRankProp = AccessTools.Property(t, "IsRankCategory");
        _isVersionProp = AccessTools.Property(t, "IsVersionCategory");
        _setConnectData = AccessTools.Method(t, "SetConnectData", Type.EmptyTypes);

        var reg = AccessTools.Method(t, "registerMusic");
        if (reg == null || _connectListField == null) return;
        h.Patch(reg,
            prefix: new HarmonyMethod(typeof(MusicListCache), nameof(BeforeRegisterMusic)),
            postfix: new HarmonyMethod(typeof(MusicListCache), nameof(AfterRegisterMusic)));
        var catSort = AccessTools.Method(t, "CategoryTabSort");
        if (catSort != null && _catSortField != null && _musicSortField != null && _catNameListProp != null)
        {
            h.Patch(catSort,
                prefix: new HarmonyMethod(typeof(MusicListCache), nameof(BeforeCategoryTabSort)),
                postfix: new HarmonyMethod(typeof(MusicListCache), nameof(AfterCategoryTabSort)));
        }
        h.Patch(AccessTools.Method(typeof(AdvertiseProcess), "OnStart"),
            postfix: new HarmonyMethod(typeof(MusicListCache), nameof(Invalidate)));
        h.Patch(AccessTools.Method(typeof(EntryProcess), "OnStart"),
            postfix: new HarmonyMethod(typeof(MusicListCache), nameof(Invalidate)));
        h.Patch(AccessTools.Method(typeof(GhostManager), nameof(GhostManager.GetGhostToEnum)),
            prefix: new HarmonyMethod(typeof(MusicListCache), nameof(SafeGetGhostToEnum)));
    }

    // Guards against stale or mod-altered GhostTarget indices exceeding current GhostManager list bounds.
    private static bool SafeGetGhostToEnum(GhostManager __instance, GhostManager.GhostTarget target, ref UserGhost __result)
    {
        if (__instance == null) return true;
        int t = (int)target;
        if (t is >= (int)GhostManager.GhostTarget.MapGhost1_1P and <= (int)GhostManager.GhostTarget.MapGhost3_1P)
        {
            var list = __instance.GetMapGhostList(0);
            int idx = t - (int)GhostManager.GhostTarget.MapGhost1_1P;
            if (list == null || idx >= list.Count) { __result = null; return false; }
        }
        else if (t is >= (int)GhostManager.GhostTarget.MapGhost1_2P and <= (int)GhostManager.GhostTarget.MapGhost3_2P)
        {
            var list = __instance.GetMapGhostList(1);
            int idx = t - (int)GhostManager.GhostTarget.MapGhost1_2P;
            if (list == null || idx >= list.Count) { __result = null; return false; }
        }
        else if (t is >= (int)GhostManager.GhostTarget.VsGhost1_1P and <= (int)GhostManager.GhostTarget.VsGhost15_1P)
        {
            var list = __instance.GetVsGhostList(0);
            int idx = t - (int)GhostManager.GhostTarget.VsGhost1_1P;
            if (list == null || idx >= list.Count) { __result = null; return false; }
        }
        else if (t is >= (int)GhostManager.GhostTarget.VsGhost1_2P and <= (int)GhostManager.GhostTarget.VsGhost15_2P)
        {
            var list = __instance.GetVsGhostList(1);
            int idx = t - (int)GhostManager.GhostTarget.VsGhost1_2P;
            if (list == null || idx >= list.Count) { __result = null; return false; }
        }
        return true;
    }

    private static void Invalidate()
    {
        _snapshotKey = null;
        _cachedValues = null;
        _sortCache = null;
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
        var gm = Singleton<GhostManager>.Instance;
        int vsCnt = gm?.GetVsGhostList(side)?.Count ?? 0;
        int mapCnt = gm?.GetMapGhostList(side)?.Count ?? 0;
        var boss = gm?.GetBossGhostList(side);
        ulong bossId = boss != null && boss.IsUsed ? boss.Id : 0UL;
        return $"{baseKey}|{favCount}|{rateCount}|{openRating}|{u1}|{u2}|{vsCnt}|{mapCnt}|{bossId}";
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
        if (!string.Equals(_snapshotKey, key, StringComparison.Ordinal))
            _sortCache = null;
        _snapshotKey = key;
    }

    private static string BuildSortKey(MusicSelectProcess proc, int side, int player)
    {
        string baseKey = BuildKey(proc, side);
        if (baseKey == null) return null;
        object cat = _catSortField?.GetValue(proc);
        object mus = _musicSortField?.GetValue(proc);
        object ps = _playStatusField?.GetValue(proc);
        return $"{baseKey}|{player}|{cat}|{mus}|{ps}";
    }

    private static bool BeforeCategoryTabSort(MusicSelectProcess __instance, int player, ref object __result)
    {
        if (!DualSide.Seeded || DualSide.Current is not (0 or 1) || _sortCache == null) return true;
        int side = DualSide.Current;
        string key = BuildSortKey(__instance, side, player);
        if (key == null || !_sortCache.TryGetValue(key, out var entry) || entry?.Result == null)
        {
            _sortMisses++;
            return true;
        }
        try
        {
            if (_combineMusicDataListField?.GetValue(__instance) is List<ReadOnlyCollection<MusicSelectProcess.CombineMusicSelectData>> combineList
                && _combineMaiListField?.GetValue(__instance) is IList<MusicSelectProcess.CombineMusicSelectData> maiList)
            {
                combineList.Clear();
                combineList.Add(new ReadOnlyCollection<MusicSelectProcess.CombineMusicSelectData>(maiList));
            }
            if (_catNameListProp?.GetValue(__instance, null) is List<string> names)
            {
                names.Clear();
                if (entry.CategoryNames != null) names.AddRange(entry.CategoryNames);
            }
            _isLevelProp?.SetValue(__instance, entry.IsLevel, null);
            _isRankProp?.SetValue(__instance, entry.IsRank, null);
            _isVersionProp?.SetValue(__instance, entry.IsVersion, null);
            __result = entry.Result;
            _sortHits++;
            return false;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[DualSide] MusicListCache sort restore failed: {ex.Message}");
            _sortCache = null;
            _sortMisses++;
            return true;
        }
    }

    private static void AfterCategoryTabSort(MusicSelectProcess __instance, int player, object __result)
    {
        if (!DualSide.Seeded || DualSide.Current is not (0 or 1) || __result == null) return;
        int side = DualSide.Current;
        string key = BuildSortKey(__instance, side, player);
        if (key == null) return;
        var names = _catNameListProp?.GetValue(__instance, null) as List<string>;
        _sortCache ??= new Dictionary<string, SortEntry>(4, StringComparer.Ordinal);
        _sortCache[key] = new SortEntry
        {
            Result = __result,
            CategoryNames = names != null ? new List<string>(names) : null,
            IsLevel = _isLevelProp != null && (bool)_isLevelProp.GetValue(__instance, null),
            IsRank = _isRankProp != null && (bool)_isRankProp.GetValue(__instance, null),
            IsVersion = _isVersionProp != null && (bool)_isVersionProp.GetValue(__instance, null),
        };
    }

    internal static void ReportStats()
    {
        if (_hits == 0 && _misses == 0 && _sortHits == 0 && _sortMisses == 0) return;
        MelonLogger.Msg($"[DualSide] MusicListCache stats: hits={_hits} misses={_misses} sortHits={_sortHits} sortMisses={_sortMisses}");
    }
}