using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using DB;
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
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class SongListCache
{
    private sealed class SortEntry
    {
        internal object Result;
        internal List<string> CategoryNames;
        internal bool IsLevel, IsRank, IsVersion, IsScoreSort;
    }

    private static readonly string[] CachedFieldNames =
    [
        "_newCombineMusicDataList", "_combineRankingDataList", "_combineSpecialRomDataList",
        "_combineTournamentDataListList", "_combineCircleDataList", "_combineFavouriteDataList",
        "_combineRatingDataList", "_combineBonusDataList", "_combineGhostDataList",
        "_combineMapTaskDataList", "_combineChallengeDataList", "_combineRecommendRateDataList",
        "_combineMaiListDataList", "_combineUtageDataList"
    ];

    private static readonly FieldInfo NotesListField = AccessTools.Field(typeof(NotesListManager), "_notesList");
    private static readonly MethodInfo IsUnlockBase = AccessTools.Method(typeof(NotesListManager), "IsUnlockBase");
    private static readonly MethodInfo IsUnlockMaster = AccessTools.Method(typeof(NotesListManager), "IsUnlockMaster",
        [typeof(int), typeof(int), typeof(bool), typeof(bool)]);
    private static readonly MethodInfo IsUnlockReMaster = AccessTools.Method(typeof(NotesListManager), "IsUnlockReMaster",
        [typeof(int), typeof(int), typeof(int), typeof(bool), typeof(bool)]);
    private static readonly MethodInfo IsUnlockStrong = AccessTools.Method(typeof(NotesListManager), "IsUnlockStrong");
    private static readonly MethodInfo IsFavouriteMusic = AccessTools.Method(typeof(NotesListManager), "IsFavouriteMusic");
    private static readonly MethodInfo IsRatingMethod = AccessTools.Method(typeof(NotesListManager), "IsRaging");
    private static readonly MethodInfo IsAnyUserWarningStateMethod = AccessTools.Method(typeof(NotesListManager), "IsAnyUserWarningState");
    private static readonly MethodInfo AddVsGhost = AccessTools.Method(typeof(NotesListManager), "AddVsGhost");
    private static readonly MethodInfo AddMapGhost = AccessTools.Method(typeof(NotesListManager), "AddMapGhost");
    private static readonly MethodInfo AddBossGhost = AccessTools.Method(typeof(NotesListManager), "AddBossGhost");
    private static readonly MethodInfo AddReliefGhost = AccessTools.Method(typeof(NotesListManager), "AddReliefGhost");

    private const int MaxIncrementalRefreshSongs = 64;

    private static FieldInfo[] _cachedFields;
    private static FieldInfo _connectListField, _favListField, _rateListField, _utage1PField, _utage2PField;
    private static FieldInfo _catSortField, _musicSortField, _playStatusField, _combineMusicDataListField, _combineMaiListField;
    private static FieldInfo _subSeqField, _extraCatCountField, _categoryMedalListField;
    private static PropertyInfo _catNameListProp, _isLevelProp, _isRankProp, _isVersionProp, _isScoreSortProp;
    private static MethodInfo _setConnectData, _isMaiListMethod;

    [PerSide(Credit = true)] private static string _notesKey;
    [PerSide(Credit = true)] private static int _lastPlayedMusicId;
    [PerSide(Credit = true)] private static bool _notesDirty = true;
    [PerSide(Credit = true)] private static HashSet<int>[] _trackedUserSets;

    [PerSide] private static string _listKey;
    [PerSide] private static object[] _listValues;
    [PerSide] private static Dictionary<string, SortEntry> _sortCache;
    [PerSide] private static Dictionary<string, List<MusicSelectProcess.CategoryData>> _medalCache;

    private static int _listHits, _listMisses, _sortHits, _sortMisses, _medalHits, _medalMisses, _notesIncrHits, _notesFullRebuilds;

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
        for (var i = 0; i < CachedFieldNames.Length; i++)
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
        _subSeqField = AccessTools.Field(t, "_currentPlayerSubSequence");
        _extraCatCountField = AccessTools.Field(t, "_currentExtraCategoryCount");
        _categoryMedalListField = AccessTools.Field(t, "_categoryMedalList");
        _catNameListProp = AccessTools.Property(t, "CategoryNameList");
        _isLevelProp = AccessTools.Property(t, "IsLevelCategory");
        _isRankProp = AccessTools.Property(t, "IsRankCategory");
        _isVersionProp = AccessTools.Property(t, "IsVersionCategory");
        _isScoreSortProp = AccessTools.Property(t, "IsScoreSort");
        _setConnectData = AccessTools.Method(t, "SetConnectData", Type.EmptyTypes);
        _isMaiListMethod = AccessTools.Method(t, "IsMaiList", Type.EmptyTypes);

        var reg = AccessTools.Method(t, "registerMusic");
        if (reg != null && _connectListField != null)
            h.Patch(reg, prefix: new HarmonyMethod(typeof(SongListCache), nameof(BeforeRegisterMusic)),
                postfix: new HarmonyMethod(typeof(SongListCache), nameof(AfterRegisterMusic)));

        var catSort = AccessTools.Method(t, "CategoryTabSort");
        if (catSort != null && _catSortField != null && _musicSortField != null && _catNameListProp != null)
            h.Patch(catSort, prefix: new HarmonyMethod(typeof(SongListCache), nameof(BeforeCategoryTabSort)),
                postfix: new HarmonyMethod(typeof(SongListCache), nameof(AfterCategoryTabSort)));

        var catMedal = AccessTools.Method(t, "CategoryMedal", Type.EmptyTypes);
        if (catMedal != null && _categoryMedalListField != null && _combineMusicDataListField != null)
            h.Patch(catMedal, prefix: new HarmonyMethod(typeof(SongListCache), nameof(BeforeCategoryMedal)),
                postfix: new HarmonyMethod(typeof(SongListCache), nameof(AfterCategoryMedal)));
    }

    internal static void OnParted()
    {
        for (var side = 0; side < 2; side++)
        {
            var was = DualSideRuntime.Switch(side);
            try
            {
                _notesDirty = false;
                _notesKey = BuildBaseSnapshot(side);
                _trackedUserSets = CaptureUserSets(side);
                _lastPlayedMusicId = 0;
                _listKey = null;
                _listValues = null;
                _sortCache = null;
                _medalCache = null;
            }
            finally { DualSideRuntime.Switch(was); }
        }
    }

    private static void InvalidateAll()
    {
        _notesDirty = true;
        _notesKey = null;
        _trackedUserSets = null;
        _lastPlayedMusicId = 0;
        _listKey = null;
        _listValues = null;
        _sortCache = null;
        _medalCache = null;
    }

    private static void RememberPlayedSong()
    {
        var side = DualSideRuntime.Current;
        if (side is 0 or 1) _lastPlayedMusicId = GameManager.SelectMusicID[side];
    }

    private static string BuildBaseSnapshot(int side)
    {
        var u = Singleton<UserDataManager>.Instance.GetUserData(side);
        if (u is not { IsEntry: true }) return null;
        return $"{u.Detail.UserID}:{GameManager.IsEventMode}:{GameManager.IsCourseMode}:{GameManager.IsFreedomMode}";
    }

    private static string BuildUserSnapshot(int side)
    {
        var u = Singleton<UserDataManager>.Instance.GetUserData(side);
        if (u is not { IsEntry: true }) return null;
        return $"{u.Detail.UserID}:{u.MusicUnlockList.Count}:{u.MusicUnlockMasterList.Count}:{u.MusicUnlockReMasterList.Count}:{u.MusicUnlockStrongList.Count}:{u.NewFavoriteMusicList.Count}:{u.FavoriteItemMusicList.Count}:{GameManager.IsEventMode}:{GameManager.IsCourseMode}:{GameManager.IsFreedomMode}";
    }

    private static List<int>[] GetUserSongLists(UserData u) =>
    [
        u.MusicUnlockList,
        u.MusicUnlockMasterList,
        u.MusicUnlockReMasterList,
        u.MusicUnlockStrongList,
        u.NewFavoriteMusicList,
        u.FavoriteItemMusicList
    ];

    private static HashSet<int>[] CaptureUserSets(int side)
    {
        var u = Singleton<UserDataManager>.Instance.GetUserData(side);
        if (u is not { IsEntry: true }) return null;
        var lists = GetUserSongLists(u);
        var sets = new HashSet<int>[lists.Length];
        for (var i = 0; i < lists.Length; i++)
            sets[i] = lists[i] != null ? [.. lists[i]] : [];
        return sets;
    }

    private static bool TryCollectChangedSongs(int side, HashSet<int> dirtyIds)
    {
        var u = Singleton<UserDataManager>.Instance.GetUserData(side);
        if (u is not { IsEntry: true } || _trackedUserSets == null) return false;
        var lists = GetUserSongLists(u);
        if (_trackedUserSets.Length != lists.Length) return false;

        for (var i = 0; i < lists.Length; i++)
        {
            var prev = _trackedUserSets[i];
            var cur = lists[i];
            var isFav = i >= 4;
            if (cur != null)
            {
                foreach (var id in cur)
                {
                    if (!prev.Contains(id))
                    {
                        AddDirty(id, isFav);
                        if (dirtyIds.Count > MaxIncrementalRefreshSongs) return false;
                    }
                }
            }
            if (prev.Count != (cur?.Count ?? 0) || dirtyIds.Count > 0)
            {
                var curSet = cur != null ? new HashSet<int>(cur) : null;
                foreach (var id in prev)
                {
                    if (curSet == null || !curSet.Contains(id))
                    {
                        AddDirty(id, isFav);
                        if (dirtyIds.Count > MaxIncrementalRefreshSongs) return false;
                    }
                }
            }
        }
        return true;

        void AddDirty(int id, bool includePairedDx)
        {
            dirtyIds.Add(id);
            if (includePairedDx && id is > 0 and < 100000)
                dirtyIds.Add(id < 10000 ? id + 10000 : id - 10000);
        }
    }

    private static bool BeforeCreateScore(NotesListManager __instance)
    {
        if (!DualSideRuntime.Seeded || DualSideRuntime.Current is not (0 or 1)) return true;
        var side = DualSideRuntime.Current;
        var dict = NotesListField.GetValue(__instance) as SortedDictionary<int, NotesWrapper>;
        if (_notesDirty || dict == null || dict.Count == 0) { _notesFullRebuilds++; return true; }
        var baseSnap = BuildBaseSnapshot(side);
        if (baseSnap == null || baseSnap != _notesKey) { _notesFullRebuilds++; return true; }

        var dirtyIds = new HashSet<int>();
        if (!TryCollectChangedSongs(side, dirtyIds)) { _notesFullRebuilds++; return true; }
        if (_lastPlayedMusicId > 0)
        {
            dirtyIds.Add(_lastPlayedMusicId);
            _lastPlayedMusicId = 0;
        }

        if (dirtyIds.Count > 0)
        {
            foreach (var id in dirtyIds)
            {
                if (dict.TryGetValue(id, out var wrapper))
                    RefreshSingleSong(__instance, wrapper, id, side);
                if (_notesDirty) { _notesFullRebuilds++; return true; }
            }
            _trackedUserSets = CaptureUserSets(side);
        }

        _notesIncrHits++;
        return false;
    }

    private static void AfterCreateScore()
    {
        var side = DualSideRuntime.Current is 0 or 1 ? DualSideRuntime.Current : 0;
        _notesDirty = false;
        _notesKey = BuildBaseSnapshot(side);
        _trackedUserSets = CaptureUserSets(side);
    }

    private static void RefreshSingleSong(NotesListManager mgr, NotesWrapper w, int musicId, int side)
    {
        try
        {
            var data = Singleton<DataManager>.Instance.GetMusic(musicId);
            if (data == null || w == null) return;
            var ev = Singleton<EventManager>.Instance;
            var isAllOpen = Singleton<MAI2System.SystemConfig>.Instance.config.IsAllOpen;
            var isTournament = Singleton<SpecialRomManager>.Instance.IsTournamentMode();
            var isSpecial = w.SpecialUnlock;
            var isUtage = musicId >= 100000;

            if (IsFavouriteMusic != null && w.IsFavouriteMusic != null && side < w.IsFavouriteMusic.Length)
                w.IsFavouriteMusic[side] = (bool)IsFavouriteMusic.Invoke(mgr, [musicId, side]);

            var need = w.IsNeedUnlock != null && side < w.IsNeedUnlock.Length ? w.IsNeedUnlock[side] : null;
            var rating = w.IsRating != null && side < w.IsRating.Length ? w.IsRating[side] : null;
            var unlockBaseSelf = IsUnlockBase != null && (bool)IsUnlockBase.Invoke(mgr, [musicId, side, false, false]);
            var unlockBaseAny = IsUnlockBase != null && ((bool)IsUnlockBase.Invoke(mgr, [musicId, 0, isSpecial, false]) || (bool)IsUnlockBase.Invoke(mgr, [musicId, 1, isSpecial, false]));

            for (var diff = 0; diff < 6; diff++)
            {
                if (w.IsEnable == null || diff >= w.IsEnable.Count || !w.IsEnable[diff]) continue;
                if (isUtage)
                {
                    if (diff == 5 && IsUnlockStrong != null)
                    {
                        var anyStrong = (bool)IsUnlockStrong.Invoke(mgr, [musicId, 0]) || (bool)IsUnlockStrong.Invoke(mgr, [musicId, 1]);
                        if (w.IsUnlock != null && diff < w.IsUnlock.Count) w.IsUnlock[diff] = anyStrong;
                        if (need != null && diff < need.Count) need[diff] = !(bool)IsUnlockStrong.Invoke(mgr, [musicId, side]);
                    }
                }
                else
                {
                    switch (diff)
                    {
                        case 3:
                            if (IsUnlockMaster != null)
                            {
                                var anyMaster = (bool)IsUnlockMaster.Invoke(mgr, [musicId, 0, isSpecial, true]) || (bool)IsUnlockMaster.Invoke(mgr, [musicId, 1, isSpecial, true]);
                                if (w.IsUnlock != null && diff < w.IsUnlock.Count) w.IsUnlock[diff] = anyMaster;
                                if (need != null && diff < need.Count)
                                    need[diff] = !unlockBaseSelf && data.lockType != Manager.MaiStudio.MusicLockType.Unlock
                                                 || !(bool)IsUnlockMaster.Invoke(mgr, [musicId, side, false, false]);
                            }
                            break;
                        case 4:
                            if (data.subLockType == Manager.MaiStudio.MusicLockType.Unlock
                                && (ev.IsOpenEvent(data.subEventName.id) || isAllOpen || isTournament)
                                && IsUnlockReMaster != null)
                            {
                                var anyRe = (bool)IsUnlockReMaster.Invoke(mgr, [musicId, 0, data.subEventName.id, isSpecial, true])
                                            || (bool)IsUnlockReMaster.Invoke(mgr, [musicId, 1, data.subEventName.id, isSpecial, true]);
                                if (w.IsUnlock != null && diff < w.IsUnlock.Count) w.IsUnlock[diff] = anyRe;
                                if (need != null && diff < need.Count)
                                    need[diff] = !unlockBaseSelf && data.lockType != Manager.MaiStudio.MusicLockType.Unlock
                                                 || !(bool)IsUnlockReMaster.Invoke(mgr, [musicId, side, data.subEventName.id, false, false]);
                            }
                            break;
                        case 5:
                            break;
                        default:
                            if (data.lockType == Manager.MaiStudio.MusicLockType.Unlock || ev.IsOpenEvent(data.eventName2.id))
                            {
                                w.IsPlayable = true;
                                if (w.IsUnlock != null && diff < w.IsUnlock.Count) w.IsUnlock[diff] = true;
                                if (need != null && diff < need.Count) need[diff] = false;
                            }
                            else
                            {
                                if (w.IsUnlock != null && diff < w.IsUnlock.Count) w.IsUnlock[diff] = unlockBaseAny;
                                if (need != null && diff < need.Count) need[diff] = !unlockBaseSelf;
                                if (diff == 0) w.IsPlayable = unlockBaseAny;
                            }
                            break;
                    }
                }

                if (IsRatingMethod != null && rating != null && diff < rating.Count)
                    rating[diff] = (bool)IsRatingMethod.Invoke(mgr, [musicId, diff, side]);
            }

            if (IsAnyUserWarningStateMethod == null || !(bool)IsAnyUserWarningStateMethod.Invoke(mgr, null))
            {
                RefreshGhosts(w.VsGhost, AddVsGhost);
                RefreshGhosts(w.MapGhost, AddMapGhost);
                RefreshGhosts(w.BossGhost, AddBossGhost);
                RefreshGhosts(w.ReliefGhost, AddReliefGhost);
            }
            return;

            void RefreshGhosts(List<GhostMatchData>[] table, MethodInfo adder)
            {
                if (table == null || side >= table.Length || table[side] == null || adder == null) return;
                table[side].Clear();
                for (var diff = 0; diff < 6; diff++) adder.Invoke(mgr, [table[side], musicId, diff, side]);
            }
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
        var t = (int)target;
        var outOfRange = t switch
        {
            >= (int)GhostManager.GhostTarget.MapGhost1_1P and <= (int)GhostManager.GhostTarget.MapGhost3_1P =>
                OutOfRange(__instance.GetMapGhostList(0), t - (int)GhostManager.GhostTarget.MapGhost1_1P),
            >= (int)GhostManager.GhostTarget.MapGhost1_2P and <= (int)GhostManager.GhostTarget.MapGhost3_2P =>
                OutOfRange(__instance.GetMapGhostList(1), t - (int)GhostManager.GhostTarget.MapGhost1_2P),
            >= (int)GhostManager.GhostTarget.VsGhost1_1P and <= (int)GhostManager.GhostTarget.VsGhost15_1P =>
                OutOfRange(__instance.GetVsGhostList(0), t - (int)GhostManager.GhostTarget.VsGhost1_1P),
            >= (int)GhostManager.GhostTarget.VsGhost1_2P and <= (int)GhostManager.GhostTarget.VsGhost15_2P =>
                OutOfRange(__instance.GetVsGhostList(1), t - (int)GhostManager.GhostTarget.VsGhost1_2P),
            _ => false
        };
        if (!outOfRange) return true;
        __result = null;
        return false;

        static bool OutOfRange(System.Collections.ICollection list, int idx) => list == null || idx >= list.Count;
    }

    private static string BuildListKey(MusicSelectProcess proc, int side)
    {
        var baseKey = BuildUserSnapshot(side);
        if (baseKey == null) return null;
        var favCount = (_favListField?.GetValue(proc) as List<int>[])?[side]?.Count ?? 0;
        var rateCount = (_rateListField?.GetValue(proc) as Array)?.GetValue(side) is System.Collections.ICollection c ? c.Count : 0;
        var openRating = GameManager.IsPassEffectOpenRatingFolder != null && side < GameManager.IsPassEffectOpenRatingFolder.Length && GameManager.IsPassEffectOpenRatingFolder[side];
        var gm = Singleton<GhostManager>.Instance;
        var vsCnt = gm?.GetVsGhostList(side)?.Count ?? 0;
        var mapCnt = gm?.GetMapGhostList(side)?.Count ?? 0;
        var boss = gm?.GetBossGhostList(side);
        var bossId = boss is { IsUsed: true } ? boss.Id : 0UL;
        return $"{baseKey}|{favCount}|{rateCount}|{openRating}|{_utage1PField?.GetValue(proc)}|{_utage2PField?.GetValue(proc)}|{vsCnt}|{mapCnt}|{bossId}";
    }

    private static bool BeforeRegisterMusic(MusicSelectProcess __instance)
    {
        if (!DualSideRuntime.Seeded || DualSideRuntime.Current is not (0 or 1)) return true;
        var side = DualSideRuntime.Current;
        if (_listValues == null) { _listMisses++; return true; }
        var key = BuildListKey(__instance, side);
        if (key == null || key != _listKey) { _listMisses++; return true; }
        try
        {
            for (var i = 0; i < _cachedFields.Length; i++) _cachedFields[i].SetValue(__instance, _listValues[i]);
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
        var key = BuildListKey(__instance, DualSideRuntime.Current);
        if (key == null) return;
        var snap = new object[_cachedFields.Length];
        for (var i = 0; i < _cachedFields.Length; i++) snap[i] = _cachedFields[i].GetValue(__instance);
        _listValues = snap;
        if (!string.Equals(_listKey, key, StringComparison.Ordinal)) _sortCache = null;
        _listKey = key;
    }

    private static string BuildSortKey(MusicSelectProcess proc, int side, int player)
    {
        var baseKey = BuildListKey(proc, side);
        if (baseKey == null) return null;
        var cat = (SortTabID)(_catSortField?.GetValue(proc) ?? SortTabID.Genre);
        var mus = (SortMusicID)(_musicSortField?.GetValue(proc) ?? SortMusicID.ID);
        var ps = _playStatusField?.GetValue(proc);
        var diff = proc.CurrentDifficulty != null && player >= 0 && player < proc.CurrentDifficulty.Length
            ? (int)proc.CurrentDifficulty[player]
            : -1;
        var scoreTrack = cat == SortTabID.Rank || mus is SortMusicID.Rank or SortMusicID.ApFc or SortMusicID.Sync or SortMusicID.DxScore
            ? GameManager.MusicTrackNumber
            : 0u;
        return $"{baseKey}|{player}|{cat}|{mus}|{ps}|{(int)proc.ScoreType}|{diff}|{scoreTrack}";
    }

    private static bool BeforeCategoryTabSort(MusicSelectProcess __instance, int player, ref object __result)
    {
        if (!DualSideRuntime.Seeded || DualSideRuntime.Current is not (0 or 1)) return true;

        // MusicSelectProcess.OnStart calls a throwaway CategoryTabSort(0) before creating MonitorArray and calling OnSortChange;
        // seed only the non-empty list/name invariants that OnSortChange inspects before it immediately re-sorts.
        if (__instance.MonitorArray == null)
        {
            if (_combineMusicDataListField?.GetValue(__instance) is List<ReadOnlyCollection<MusicSelectProcess.CombineMusicSelectData>> initCombine
                && _combineMaiListField?.GetValue(__instance) is IList<MusicSelectProcess.CombineMusicSelectData> initMai)
            {
                initCombine.Clear();
                initCombine.Add(new ReadOnlyCollection<MusicSelectProcess.CombineMusicSelectData>(initMai));
            }
            if (_catNameListProp?.GetValue(__instance, null) is List<string> initNames && initNames.Count == 0)
                initNames.Add(string.Empty);
            __result = null;
            return false;
        }

        if (_sortCache == null) return true;
        var key = BuildSortKey(__instance, DualSideRuntime.Current, player);
        if (key == null || !_sortCache.TryGetValue(key, out var entry) || entry?.Result == null) { _sortMisses++; return true; }
        try
        {
            var wasMaiList = _isMaiListMethod != null && (bool)_isMaiListMethod.Invoke(__instance, null);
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
                if (wasMaiList && _extraCatCountField != null
                    && (_subSeqField?.GetValue(__instance) is not MusicSelectProcess.SubSequence[] subSeqs
                        || player < 0 || player >= subSeqs.Length || subSeqs[player] != MusicSelectProcess.SubSequence.Genre))
                {
                    __instance.CurrentCategorySelect = (int)_extraCatCountField.GetValue(__instance);
                }
            }
            _isLevelProp?.SetValue(__instance, entry.IsLevel, null);
            _isRankProp?.SetValue(__instance, entry.IsRank, null);
            _isVersionProp?.SetValue(__instance, entry.IsVersion, null);
            _isScoreSortProp?.SetValue(__instance, entry.IsScoreSort, null);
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
        var key = BuildSortKey(__instance, DualSideRuntime.Current, player);
        if (key == null) return;
        var names = _catNameListProp?.GetValue(__instance, null) as List<string>;
        _sortCache ??= new Dictionary<string, SortEntry>(4, StringComparer.Ordinal);
        _sortCache[key] = new SortEntry
        {
            Result = __result,
            CategoryNames = names != null ? [.. names] : null,
            IsLevel = _isLevelProp != null && (bool)_isLevelProp.GetValue(__instance, null),
            IsRank = _isRankProp != null && (bool)_isRankProp.GetValue(__instance, null),
            IsVersion = _isVersionProp != null && (bool)_isVersionProp.GetValue(__instance, null),
            IsScoreSort = _isScoreSortProp != null && (bool)_isScoreSortProp.GetValue(__instance, null)
        };
    }

    private static string BuildMedalKey(MusicSelectProcess proc, int side)
    {
        var u = Singleton<UserDataManager>.Instance.GetUserData(side);
        if (u is not { IsEntry: true }) return null;
        if (_combineMusicDataListField?.GetValue(proc) is not List<ReadOnlyCollection<MusicSelectProcess.CombineMusicSelectData>> combineList) return null;
        var hash = 17;
        var st = proc.ScoreType;
        unchecked
        {
            hash = hash * 31 + combineList.Count;
            foreach (var cat in combineList)
            {
                var cnt = cat?.Count ?? 0;
                hash = hash * 31 + cnt;
                if (cnt > 0)
                {
                    hash = hash * 31 + cat[0].GetID(st);
                    hash = hash * 31 + cat[cnt - 1].GetID(st);
                }
            }
        }
        return $"{side}|{u.Detail.UserID}|{GameManager.MusicTrackNumber}|{(int)st}|{hash}";
    }

    private static List<MusicSelectProcess.CategoryData> CloneMedals(List<MusicSelectProcess.CategoryData> source)
    {
        var copy = new List<MusicSelectProcess.CategoryData>(source.Count);
        foreach (var cat in source)
        {
            var srcArr = cat?.MedalDatas;
            var arr = srcArr != null ? new MusicSelectProcess.MedalData[srcArr.Length] : null;
            if (srcArr != null)
            {
                for (var i = 0; i < srcArr.Length; i++)
                {
                    var m = srcArr[i];
                    arr[i] = m != null ? new MusicSelectProcess.MedalData { MinimumClearRank = m.MinimumClearRank, MinimumCombo = m.MinimumCombo } : null;
                }
            }
            copy.Add(new MusicSelectProcess.CategoryData { MedalDatas = arr });
        }
        return copy;
    }

    private static bool BeforeCategoryMedal(MusicSelectProcess __instance)
    {
        if (!DualSideRuntime.Seeded || DualSideRuntime.Current is not (0 or 1) || _medalCache == null) return true;
        var side = DualSideRuntime.Current;
        var key = BuildMedalKey(__instance, side);
        if (key == null || !_medalCache.TryGetValue(key, out var cached) || cached == null) { _medalMisses++; return true; }
        if (_categoryMedalListField.GetValue(__instance) is not List<MusicSelectProcess.CategoryData>[] medalLists || side >= medalLists.Length) return true;
        foreach (var list in medalLists) list?.Clear();
        medalLists[side].AddRange(CloneMedals(cached));
        _medalHits++;
        return false;
    }

    private static void AfterCategoryMedal(MusicSelectProcess __instance)
    {
        if (!DualSideRuntime.Seeded || DualSideRuntime.Current is not (0 or 1)) return;
        var side = DualSideRuntime.Current;
        var key = BuildMedalKey(__instance, side);
        if (key == null) return;
        if (_categoryMedalListField.GetValue(__instance) is not List<MusicSelectProcess.CategoryData>[] medalLists || side >= medalLists.Length || medalLists[side] == null) return;
        _medalCache ??= new Dictionary<string, List<MusicSelectProcess.CategoryData>>(4, StringComparer.Ordinal);
        if (_medalCache.Count >= 8) _medalCache.Clear();
        _medalCache[key] = CloneMedals(medalLists[side]);
    }

    internal static void ReportStats()
    {
        if (_listHits == 0 && _listMisses == 0 && _sortHits == 0 && _sortMisses == 0 && _medalHits == 0 && _medalMisses == 0 && _notesIncrHits == 0 && _notesFullRebuilds == 0) return;
        MelonLogger.Msg($"[DualSide] SongListCache stats: notesIncr={_notesIncrHits} notesFull={_notesFullRebuilds} listHits={_listHits} listMisses={_listMisses} sortHits={_sortHits} sortMisses={_sortMisses} medalHits={_medalHits} medalMisses={_medalMisses}");
    }
}