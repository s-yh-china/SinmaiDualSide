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
using SinmaiDualSide.Core;
using Type = System.Type;

namespace SinmaiDualSide.Perf;

// Per-side incremental cache for NotesListManager.CreateScore, MusicSelectProcess.registerMusic, and CategoryTabSort.
internal static class SongListCache
{
    private sealed class SortEntry
    {
        internal object Result;
        internal List<string> CategoryNames;
        internal bool IsLevel, IsRank, IsVersion;
    }

    private static readonly string[] CachedFieldNames =
    {
        "_newCombineMusicDataList", "_combineRankingDataList", "_combineSpecialRomDataList",
        "_combineTournamentDataListList", "_combineCircleDataList", "_combineFavouriteDataList",
        "_combineRatingDataList", "_combineBonusDataList", "_combineGhostDataList",
        "_combineMapTaskDataList", "_combineChallengeDataList", "_combineRecommendRateDataList",
        "_combineMaiListDataList", "_combineUtageDataList",
    };

    private static readonly FieldInfo NotesListField = AccessTools.Field(typeof(NotesListManager), "_notesList");
    private static readonly MethodInfo IsUnlockBase = AccessTools.Method(typeof(NotesListManager), "IsUnlockBase");
    private static readonly MethodInfo IsUnlockMaster = AccessTools.Method(typeof(NotesListManager), "IsUnlockMaster",
        new[] { typeof(int), typeof(int), typeof(bool), typeof(bool) });
    private static readonly MethodInfo IsUnlockReMaster = AccessTools.Method(typeof(NotesListManager), "IsUnlockReMaster",
        new[] { typeof(int), typeof(int), typeof(int), typeof(bool), typeof(bool) });
    private static readonly MethodInfo IsUnlockStrong = AccessTools.Method(typeof(NotesListManager), "IsUnlockStrong");
    private static readonly MethodInfo IsFavouriteMusic = AccessTools.Method(typeof(NotesListManager), "IsFavouriteMusic");
    private static readonly MethodInfo AddVsGhost = AccessTools.Method(typeof(NotesListManager), "AddVsGhost");
    private static readonly MethodInfo AddMapGhost = AccessTools.Method(typeof(NotesListManager), "AddMapGhost");
    private static readonly MethodInfo AddBossGhost = AccessTools.Method(typeof(NotesListManager), "AddBossGhost");
    private static readonly MethodInfo AddReliefGhost = AccessTools.Method(typeof(NotesListManager), "AddReliefGhost");

    private static FieldInfo[] _cachedFields;
    private static FieldInfo _connectListField, _favListField, _rateListField, _utage1PField, _utage2PField;
    private static FieldInfo _catSortField, _musicSortField, _playStatusField, _combineMusicDataListField, _combineMaiListField;
    private static PropertyInfo _catNameListProp, _isLevelProp, _isRankProp, _isVersionProp;
    private static MethodInfo _setConnectData;

    [PerSide(Credit = true)] private static string _notesKey;
    [PerSide(Credit = true)] private static int _lastPlayedMusicId;
    [PerSide(Credit = true)] private static bool _notesDirty = true;

    [PerSide] private static string _listKey;
    [PerSide] private static object[] _listValues;
    [PerSide] private static Dictionary<string, SortEntry> _sortCache;

    private static int _listHits, _listMisses, _sortHits, _sortMisses;

    internal static void Install(HarmonyLib.Harmony h)
    {
        if (NotesListField != null)
        {
            h.Patch(AccessTools.Method(typeof(NotesListManager), nameof(NotesListManager.CreateScore)),
                prefix: new HarmonyMethod(typeof(SongListCache), nameof(BeforeCreateScore)),
                postfix: new HarmonyMethod(typeof(SongListCache), nameof(AfterCreateScore)));
            h.Patch(AccessTools.Method(typeof(ResultProcess), "OnStart"),
                postfix: new HarmonyMethod(typeof(SongListCache), nameof(RememberPlayedSong)));
        }

        h.Patch(AccessTools.Method(typeof(AdvertiseProcess), "OnStart"),
            postfix: new HarmonyMethod(typeof(SongListCache), nameof(InvalidateAll)));
        h.Patch(AccessTools.Method(typeof(EntryProcess), "OnStart"),
            postfix: new HarmonyMethod(typeof(SongListCache), nameof(InvalidateAll)));
        h.Patch(AccessTools.Method(typeof(GhostManager), nameof(GhostManager.GetGhostToEnum)),
            prefix: new HarmonyMethod(typeof(SongListCache), nameof(SafeGetGhostToEnum)));

        var t = typeof(MusicSelectProcess);
        _cachedFields = new FieldInfo[CachedFieldNames.Length];
        for (int i = 0; i < CachedFieldNames.Length; i++)
        {
            _cachedFields[i] = AccessTools.Field(t, CachedFieldNames[i]);
            if (_cachedFields[i] == null) { MelonLogger.Warning($"[DualSide] SongListCache field missing: {CachedFieldNames[i]}"); return; }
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
        if (reg != null && _connectListField != null)
            h.Patch(reg, prefix: new HarmonyMethod(typeof(SongListCache), nameof(BeforeRegisterMusic)),
                postfix: new HarmonyMethod(typeof(SongListCache), nameof(AfterRegisterMusic)));

        var catSort = AccessTools.Method(t, "CategoryTabSort");
        if (catSort != null && _catSortField != null && _musicSortField != null && _catNameListProp != null)
            h.Patch(catSort, prefix: new HarmonyMethod(typeof(SongListCache), nameof(BeforeCategoryTabSort)),
                postfix: new HarmonyMethod(typeof(SongListCache), nameof(AfterCategoryTabSort)));
    }

    internal static void OnParted()
    {
        for (int side = 0; side < 2; side++)
        {
            int was = DualSideRuntime.Switch(side);
            try
            {
                _notesDirty = false;
                _notesKey = BuildUserSnapshot(side);
                _lastPlayedMusicId = 0;
                _listKey = null;
                _listValues = null;
                _sortCache = null;
            }
            finally { DualSideRuntime.Switch(was); }
        }
    }

    private static void InvalidateAll()
    {
        _notesDirty = true;
        _notesKey = null;
        _lastPlayedMusicId = 0;
        _listKey = null;
        _listValues = null;
        _sortCache = null;
    }

    private static void RememberPlayedSong()
    {
        int side = DualSideRuntime.Current;
        if (side is 0 or 1) _lastPlayedMusicId = GameManager.SelectMusicID[side];
    }

    private static string BuildUserSnapshot(int side)
    {
        var u = Singleton<UserDataManager>.Instance.GetUserData(side);
        if (u == null || !u.IsEntry) return null;
        return $"{u.Detail.UserID}:{u.MusicUnlockList.Count}:{u.MusicUnlockMasterList.Count}:{u.MusicUnlockReMasterList.Count}:{u.MusicUnlockStrongList.Count}:{u.NewFavoriteMusicList.Count}:{u.FavoriteItemMusicList.Count}:{GameManager.IsEventMode}:{GameManager.IsCourseMode}:{GameManager.IsFreedomMode}";
    }

    private static bool BeforeCreateScore(NotesListManager __instance)
    {
        if (!DualSideRuntime.Seeded || DualSideRuntime.Current is not (0 or 1)) return true;
        int side = DualSideRuntime.Current;
        var dict = NotesListField.GetValue(__instance) as SortedDictionary<int, NotesWrapper>;
        if (_notesDirty || dict == null || dict.Count == 0) return true;
        string snap = BuildUserSnapshot(side);
        if (snap == null || snap != _notesKey) return true;
        if (_lastPlayedMusicId > 0 && dict.TryGetValue(_lastPlayedMusicId, out var wrapper))
        {
            RefreshSingleSong(__instance, wrapper, _lastPlayedMusicId, side);
            _lastPlayedMusicId = 0;
        }
        return false;
    }

    private static void AfterCreateScore()
    {
        int side = DualSideRuntime.Current;
        _notesDirty = false;
        _notesKey = BuildUserSnapshot(side is 0 or 1 ? side : 0);
    }

    private static void RefreshSingleSong(NotesListManager mgr, NotesWrapper w, int musicId, int side)
    {
        try
        {
            var data = Singleton<DataManager>.Instance.GetMusic(musicId);
            if (data == null || w == null) return;
            bool isSpecial = w.SpecialUnlock;
            if (IsFavouriteMusic != null && w.IsFavouriteMusic != null && side < w.IsFavouriteMusic.Length)
                w.IsFavouriteMusic[side] = (bool)IsFavouriteMusic.Invoke(mgr, new object[] { musicId, side });
            if (IsUnlockBase != null && w.IsUnlock != null && side < w.IsUnlock.Count)
                w.IsUnlock[side] = (bool)IsUnlockBase.Invoke(mgr, new object[] { musicId, side, isSpecial, false });
            if (w.IsNeedUnlock != null && side < w.IsNeedUnlock.Length && w.IsNeedUnlock[side] != null)
            {
                var need = w.IsNeedUnlock[side];
                if (IsUnlockMaster != null && need.Count > 3)
                    need[3] = !(bool)IsUnlockMaster.Invoke(mgr, new object[] { musicId, side, isSpecial, true });
                if (IsUnlockReMaster != null && need.Count > 4)
                    need[4] = !(bool)IsUnlockReMaster.Invoke(mgr, new object[] { musicId, side, data.subEventName.id, isSpecial, true });
                if (IsUnlockStrong != null && need.Count > 5)
                    need[5] = !(bool)IsUnlockStrong.Invoke(mgr, new object[] { musicId, side });
            }

            void RefreshGhosts(List<GhostMatchData>[] table, MethodInfo adder)
            {
                if (table == null || side >= table.Length || table[side] == null || adder == null) return;
                table[side].Clear();
                for (int diff = 0; diff < 5; diff++) adder.Invoke(mgr, new object[] { table[side], musicId, diff, side });
            }
            RefreshGhosts(w.VsGhost, AddVsGhost);
            RefreshGhosts(w.MapGhost, AddMapGhost);
            RefreshGhosts(w.BossGhost, AddBossGhost);
            RefreshGhosts(w.ReliefGhost, AddReliefGhost);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[DualSide] SongListCache refresh song={musicId} failed: {ex.Message}");
            _notesDirty = true;
        }
    }

    private static bool SafeGetGhostToEnum(GhostManager __instance, GhostManager.GhostTarget target, ref UserGhost __result)
    {
        if (__instance == null) return true;
        int t = (int)target;
        bool OutOfRange(System.Collections.ICollection list, int idx) => list == null || idx >= list.Count;
        if (t is >= (int)GhostManager.GhostTarget.MapGhost1_1P and <= (int)GhostManager.GhostTarget.MapGhost3_1P
            && OutOfRange(__instance.GetMapGhostList(0), t - (int)GhostManager.GhostTarget.MapGhost1_1P))
        { __result = null; return false; }
        if (t is >= (int)GhostManager.GhostTarget.MapGhost1_2P and <= (int)GhostManager.GhostTarget.MapGhost3_2P
            && OutOfRange(__instance.GetMapGhostList(1), t - (int)GhostManager.GhostTarget.MapGhost1_2P))
        { __result = null; return false; }
        if (t is >= (int)GhostManager.GhostTarget.VsGhost1_1P and <= (int)GhostManager.GhostTarget.VsGhost15_1P
            && OutOfRange(__instance.GetVsGhostList(0), t - (int)GhostManager.GhostTarget.VsGhost1_1P))
        { __result = null; return false; }
        if (t is >= (int)GhostManager.GhostTarget.VsGhost1_2P and <= (int)GhostManager.GhostTarget.VsGhost15_2P
            && OutOfRange(__instance.GetVsGhostList(1), t - (int)GhostManager.GhostTarget.VsGhost1_2P))
        { __result = null; return false; }
        return true;
    }

    private static string BuildListKey(MusicSelectProcess proc, int side)
    {
        string baseKey = BuildUserSnapshot(side);
        if (baseKey == null) return null;
        int favCount = (_favListField?.GetValue(proc) as List<int>[])?[side]?.Count ?? 0;
        int rateCount = (_rateListField?.GetValue(proc) as Array)?.GetValue(side) is System.Collections.ICollection c ? c.Count : 0;
        bool openRating = GameManager.IsPassEffectOpenRatingFolder != null && side < GameManager.IsPassEffectOpenRatingFolder.Length && GameManager.IsPassEffectOpenRatingFolder[side];
        var gm = Singleton<GhostManager>.Instance;
        int vsCnt = gm?.GetVsGhostList(side)?.Count ?? 0;
        int mapCnt = gm?.GetMapGhostList(side)?.Count ?? 0;
        var boss = gm?.GetBossGhostList(side);
        ulong bossId = boss != null && boss.IsUsed ? boss.Id : 0UL;
        return $"{baseKey}|{favCount}|{rateCount}|{openRating}|{_utage1PField?.GetValue(proc)}|{_utage2PField?.GetValue(proc)}|{vsCnt}|{mapCnt}|{bossId}";
    }

    private static bool BeforeRegisterMusic(MusicSelectProcess __instance)
    {
        if (!DualSideRuntime.Seeded || DualSideRuntime.Current is not (0 or 1)) return true;
        int side = DualSideRuntime.Current;
        if (_listValues == null) { _listMisses++; return true; }
        string key = BuildListKey(__instance, side);
        if (key == null || key != _listKey) { _listMisses++; return true; }
        try
        {
            for (int i = 0; i < _cachedFields.Length; i++) _cachedFields[i].SetValue(__instance, _listValues[i]);
            _connectListField.SetValue(__instance, new List<MusicSelectProcess.CombineMusicSelectData>());
            if (!GameManager.IsFreedomMode && !GameManager.IsCourseMode) _setConnectData?.Invoke(__instance, null);
            _listHits++;
            return false;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[DualSide] SongListCache restore failed: {ex.Message}");
            _listKey = null; _listValues = null; _sortCache = null; _listMisses++;
            return true;
        }
    }

    private static void AfterRegisterMusic(MusicSelectProcess __instance)
    {
        if (!DualSideRuntime.Seeded || DualSideRuntime.Current is not (0 or 1)) return;
        string key = BuildListKey(__instance, DualSideRuntime.Current);
        if (key == null) return;
        var snap = new object[_cachedFields.Length];
        for (int i = 0; i < _cachedFields.Length; i++) snap[i] = _cachedFields[i].GetValue(__instance);
        _listValues = snap;
        if (!string.Equals(_listKey, key, StringComparison.Ordinal)) _sortCache = null;
        _listKey = key;
    }

    private static string BuildSortKey(MusicSelectProcess proc, int side, int player)
    {
        string baseKey = BuildListKey(proc, side);
        return baseKey == null ? null : $"{baseKey}|{player}|{_catSortField?.GetValue(proc)}|{_musicSortField?.GetValue(proc)}|{_playStatusField?.GetValue(proc)}";
    }

    private static bool BeforeCategoryTabSort(MusicSelectProcess __instance, int player, ref object __result)
    {
        if (!DualSideRuntime.Seeded || DualSideRuntime.Current is not (0 or 1) || _sortCache == null) return true;
        string key = BuildSortKey(__instance, DualSideRuntime.Current, player);
        if (key == null || !_sortCache.TryGetValue(key, out var entry) || entry?.Result == null) { _sortMisses++; return true; }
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
            MelonLogger.Warning($"[DualSide] SongListCache sort restore failed: {ex.Message}");
            _sortCache = null; _sortMisses++;
            return true;
        }
    }

    private static void AfterCategoryTabSort(MusicSelectProcess __instance, int player, object __result)
    {
        if (!DualSideRuntime.Seeded || DualSideRuntime.Current is not (0 or 1) || __result == null) return;
        string key = BuildSortKey(__instance, DualSideRuntime.Current, player);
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
        if (_listHits == 0 && _listMisses == 0 && _sortHits == 0 && _sortMisses == 0) return;
        MelonLogger.Msg($"[DualSide] SongListCache stats: listHits={_listHits} listMisses={_listMisses} sortHits={_sortHits} sortMisses={_sortMisses}");
    }
}