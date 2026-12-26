using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using MAI2.Util;
using Manager;
using MelonLoader;
using Process;

namespace SinmaiDualSide;

// Skips full 1000+ song NotesListManager.CreateScore rebuilds within the same split credit and refreshes only changed tracks.
internal static class NotesListCache
{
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

    [PerSide(Credit = true)] private static string _snapshotKey;
    [PerSide(Credit = true)] private static int _lastPlayedMusicId;
    [PerSide(Credit = true)] private static bool _dirty = true;

    internal static void Install(HarmonyLib.Harmony h)
    {
        if (NotesListField == null) return;
        h.Patch(AccessTools.Method(typeof(NotesListManager), nameof(NotesListManager.CreateScore)),
            prefix: new HarmonyMethod(typeof(NotesListCache), nameof(BeforeCreateScore)),
            postfix: new HarmonyMethod(typeof(NotesListCache), nameof(AfterCreateScore)));
        h.Patch(AccessTools.Method(typeof(AdvertiseProcess), "OnStart"),
            postfix: new HarmonyMethod(typeof(NotesListCache), nameof(MarkDirty)));
        h.Patch(AccessTools.Method(typeof(EntryProcess), "OnStart"),
            postfix: new HarmonyMethod(typeof(NotesListCache), nameof(MarkDirty)));
        h.Patch(AccessTools.Method(typeof(ResultProcess), "OnStart"),
            postfix: new HarmonyMethod(typeof(NotesListCache), nameof(RememberPlayedSong)));
    }

    private static void MarkDirty()
    {
        _dirty = true;
        _snapshotKey = null;
        _lastPlayedMusicId = 0;
    }

    private static void RememberPlayedSong()
    {
        int side = DualSide.Current;
        if (side is 0 or 1) _lastPlayedMusicId = GameManager.SelectMusicID[side];
    }

    internal static string BuildSnapshot(int side)
    {
        var u = Singleton<UserDataManager>.Instance.GetUserData(side);
        if (u == null || !u.IsEntry) return null;
        return $"{u.Detail.UserID}:{u.MusicUnlockList.Count}:{u.MusicUnlockMasterList.Count}:{u.MusicUnlockReMasterList.Count}:{u.MusicUnlockStrongList.Count}:{u.NewFavoriteMusicList.Count}:{u.FavoriteItemMusicList.Count}:{GameManager.IsEventMode}:{GameManager.IsCourseMode}:{GameManager.IsFreedomMode}";
    }

    private static bool BeforeCreateScore(NotesListManager __instance)
    {
        if (!DualSide.Seeded || DualSide.Current is not (0 or 1)) return true;
        int side = DualSide.Current;
        var dict = NotesListField.GetValue(__instance) as SortedDictionary<int, NotesWrapper>;
        if (_dirty || dict == null || dict.Count == 0) return true;

        string snap = BuildSnapshot(side);
        if (snap == null || snap != _snapshotKey) return true;

        if (_lastPlayedMusicId > 0 && dict.TryGetValue(_lastPlayedMusicId, out var wrapper))
        {
            RefreshSingleSong(__instance, wrapper, _lastPlayedMusicId, side);
            _lastPlayedMusicId = 0;
        }
        return false;
    }

    private static void AfterCreateScore()
    {
        int side = DualSide.Current;
        if (side is not (0 or 1))
        {
            // Unsplit credit: both players were just computed together.
            _dirty = false;
            _snapshotKey = BuildSnapshot(0);
            return;
        }
        _dirty = false;
        _snapshotKey = BuildSnapshot(side);
    }

    internal static void OnParted()
    {
        // Both sides already have full entries computed before parting; stamp each side's snapshot key.
        int was = DualSide.Switch(0);
        try { _dirty = false; _snapshotKey = BuildSnapshot(0); _lastPlayedMusicId = 0; }
        finally { DualSide.Switch(was); }

        was = DualSide.Switch(1);
        try { _dirty = false; _snapshotKey = BuildSnapshot(1); _lastPlayedMusicId = 0; }
        finally { DualSide.Switch(was); }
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
            MelonLogger.Warning($"[DualSide] NotesListCache refresh song={musicId} failed: {ex.Message}");
            _dirty = true;
        }
    }
}