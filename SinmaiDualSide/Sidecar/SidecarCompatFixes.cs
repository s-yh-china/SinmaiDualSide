using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Reflection;
using HarmonyLib;
using MAI2.Util;
using MAI2System;
using Manager;
using Manager.MaiStudio;
using Manager.Operation;
using Monitor;
using Net;
using Net.Packet;
using Process;
using UnityEngine;
using Util;
using Object = UnityEngine.Object;
using Random = UnityEngine.Random;
using Type = System.Type;

namespace SinmaiDualSide.Sidecar;

// Essential runtime/stability hooks inside the whitelisted Sidecar process so it operates reliably
// without loading undeclared third-party mods (preserves mai2.ini, avoids asset/chara/difficulty crashes,
// and mirrors Host's plaintext private-server transport if detected at runtime).
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class SidecarCompatFixes
{
    private static readonly HashSet<string> KnownAssetBundles = new(StringComparer.OrdinalIgnoreCase);
    private static bool _netPlaintextPatched;

    internal static void Install(HarmonyLib.Harmony h)
    {
        // Preserve mai2.ini instead of clearing it during Config.initialize().
        PatchPrefix(h, typeof(IniFile), "clear", Type.EmptyTypes, nameof(SkipFalse));
        PatchGetter(h, typeof(MAI2System.Config), nameof(MAI2System.Config.IsTarget), nameof(RetFalse));
        PatchGetter(h, typeof(MAI2System.Config), nameof(MAI2System.Config.IsIgnoreError), nameof(RetTrue));

        // Forward DebugInput to UnityEngine.Input so keyboard/mouse hooks work in Sidecar.
        PatchPrefix(h, typeof(DebugInput), nameof(DebugInput.GetKey), [typeof(KeyCode)], nameof(ForwardGetKey));
        PatchPrefix(h, typeof(DebugInput), nameof(DebugInput.GetKeyDown), [typeof(KeyCode)], nameof(ForwardGetKeyDown));
        PatchPrefix(h, typeof(DebugInput), nameof(DebugInput.GetMouseButton), [typeof(int)], nameof(ForwardGetMouseButton));
        PatchPrefix(h, typeof(DebugInput), nameof(DebugInput.GetMouseButtonDown), [typeof(int)], nameof(ForwardGetMouseButtonDown));

        // Stability & environment guards.
        PatchPrefix(h, typeof(GameManager), "CalcSpecialNum", Type.EmptyTypes, nameof(Ret1024));
        PatchPrefix(h, typeof(DataUploader), nameof(DataUploader.Start), Type.EmptyTypes, nameof(SkipFalse));
        PatchPostfix(h, typeof(DataManager), nameof(DataManager.GetDirs), null, nameof(DeduplicateDirs));
        PatchPostfix(h, typeof(DataManager), nameof(DataManager.GetMusicVersion), [typeof(int)], nameof(FallbackMusicVersion));

        // Disable MaintenanceTimer auto-reboot inside Sidecar.
        PatchPrefix(h, typeof(MaintenanceTimer), nameof(MaintenanceTimer.IsAutoRebootNeeded), Type.EmptyTypes, nameof(RetFalse));
        PatchPrefix(h, typeof(MaintenanceTimer), nameof(MaintenanceTimer.IsUnderServerMaintenance), Type.EmptyTypes, nameof(RetFalse));
        PatchPrefix(h, typeof(MaintenanceTimer), nameof(MaintenanceTimer.GetAutoRebootSec), Type.EmptyTypes, nameof(Ret36000));
        PatchPrefix(h, typeof(MaintenanceTimer), nameof(MaintenanceTimer.GetServerMaintenanceSec), Type.EmptyTypes, nameof(Ret36000));
        PatchPrefix(h, typeof(MaintenanceTimer), nameof(MaintenanceTimer.Execute), Type.EmptyTypes, nameof(SkipFalse));
        PatchPrefix(h, typeof(MaintenanceTimer), "UpdateTimes", Type.EmptyTypes, nameof(SkipFalse));
        PatchGetter(h, typeof(MaintenanceTimer), "RemainingMinutes", nameof(Ret600));
        PatchGetter(h, typeof(MaintenanceTimer), "ForceOfflineRemainingMinutes", nameof(Ret600));
        PatchGetter(h, typeof(MaintenanceTimer), "RebootRemaingMinutes", nameof(Ret600));

        // AssetBundle resilience (ignore failed .ab loads & load .ab files even if omitted from manifest).
        var abOnSuccess = AccessTools.Method(typeof(AssetBundleManager), "OnSucess");
        if (abOnSuccess != null) h.Patch(abOnSuccess, prefix: new HarmonyMethod(typeof(SidecarCompatFixes), nameof(SkipNullAssetBundle)));
        PatchPostfix(h, typeof(OptionDataManager), "CheckAssetBundle", null, nameof(CollectAssetBundles));
        var manifestType = AccessTools.TypeByName("UnityEngine.AssetBundleManifest");
        if (manifestType != null)
            PatchPrefix(h, manifestType, "GetAllAssetBundles", Type.EmptyTypes, nameof(ReturnCollectedAssetBundles));

        // NetHttpClient compatibility for private/local servers when Sidecar submits 2P scores independently.
        foreach (var ctor in typeof(NetHttpClient).GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            h.Patch(ctor, postfix: new HarmonyMethod(typeof(SidecarCompatFixes), nameof(OnNetHttpClientCtor)));
        PatchPostfix(h, typeof(NetHttpClient), nameof(NetHttpClient.Create), null, nameof(OnNetHttpClientCreate));

        // Missing character / map-color / difficulty crash guards.
        PatchPostfix(h, typeof(CharacterSelectProces), "GetMapColorData", [typeof(int)], nameof(FallbackCharaMapColor));
        PatchPrefix(h, typeof(CommonMonitor), nameof(CommonMonitor.SetCharacterSlot), [typeof(MessageCharactorInfomationData)], nameof(GuardCharacterSlot));
        PatchPostfix(h, typeof(MapMaster), nameof(MapMaster.Initialize), Type.EmptyTypes, nameof(FillMissingMapColors));
        PatchPostfix(h, typeof(CommonMonitor), "CreateCharacterSlotData", Type.EmptyTypes, nameof(FillMissingCharacterSlots));
        PatchPostfix(h, typeof(DataManager), nameof(DataManager.GetMapColorData), [typeof(int)], nameof(FallbackMapColorData));
        PatchPrefix(h, typeof(MusicSelectProcess), "GameStart", Type.EmptyTypes, nameof(GuardMissingDifficulty));

        SidecarRole.Log("SidecarCompatFixes installed");
    }

    internal static bool DetectHostPlaintextNet()
    {
        try
        {
            const string probe = "UserLoginApiMaimaiChn";
            var obf = Packet.Obfuscator(probe);
            return string.Equals(obf, probe, StringComparison.Ordinal) || string.Equals(obf, "UserLoginApi", StringComparison.Ordinal);
        }
        catch { return false; }
    }

    internal static void ApplyPlaintextNetCompat()
    {
        if (_netPlaintextPatched) return;
        _netPlaintextPatched = true;
        try
        {
            var h = new HarmonyLib.Harmony("SinmaiDualSide.Sidecar.PlaintextNet");
            var cipherType = AccessTools.TypeByName("Net.CipherAES");
            if (cipherType != null)
            {
                var methods = cipherType.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance);
                var enc = methods.FirstOrDefault(m => m.Name == "Encrypt");
                var dec = methods.FirstOrDefault(m => m.Name == "Decrypt");
                var patch = new HarmonyMethod(typeof(SidecarCompatFixes), nameof(PassThroughCipher));
                if (enc != null) h.Patch(enc, prefix: patch);
                if (dec != null) h.Patch(dec, prefix: patch);
            }
            var obf = AccessTools.Method(typeof(Packet), nameof(Packet.Obfuscator), [typeof(string)]);
            if (obf != null) h.Patch(obf, prefix: new HarmonyMethod(typeof(SidecarCompatFixes), nameof(StripApiSuffix)));
            SidecarRole.Log("Enabled plaintext network compat (matched Host)");
        }
        catch (Exception ex)
        {
            SidecarRole.Warn($"ApplyPlaintextNetCompat failed: {ex.Message}");
        }
    }

    private static bool PassThroughCipher(object[] __args, ref object __result)
    {
        if (__args.Length == 1) __result = __args[0];
        else if (__args.Length == 2) { __args[1] = __args[0]; __result = true; }
        return false;
    }

    private static bool StripApiSuffix(string srcStr, ref string __result)
    {
        if (string.IsNullOrEmpty(srcStr)) { __result = srcStr; return false; }
        var idx = srcStr.IndexOf("Maimai", StringComparison.Ordinal);
        __result = idx > 0 ? srcStr.Substring(0, idx) : srcStr;
        return false;
    }

    private static bool SkipFalse() => false;
    private static bool RetTrue(ref bool __result) { __result = true; return false; }
    private static bool RetFalse(ref bool __result) { __result = false; return false; }
    private static bool Ret600(ref int __result) { __result = 600; return false; }
    private static bool Ret1024(ref int __result) { __result = 1024; return false; }
    private static bool Ret36000(ref int __result) { __result = 36000; return false; }

    private static bool ForwardGetKey(KeyCode name, ref bool __result) { __result = Input.GetKey(name); return false; }
    private static bool ForwardGetKeyDown(KeyCode name, ref bool __result) { __result = Input.GetKeyDown(name); return false; }
    private static bool ForwardGetMouseButton(int button, ref bool __result) { __result = Input.GetMouseButton(button); return false; }
    private static bool ForwardGetMouseButtonDown(int button, ref bool __result) { __result = Input.GetMouseButtonDown(button); return false; }

    private static void DeduplicateDirs(ref List<string> dirs)
    {
        if (dirs != null) dirs = dirs.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static void FallbackMusicVersion(int id, ref MusicVersionData __result)
    {
        if (__result != null) return;
        var versions = Singleton<DataManager>.Instance.GetMusicVersions();
        if (versions != null && id >= 0)
            __result = versions.ElementAtOrDefault(id).Value;
    }

    private static bool SkipNullAssetBundle(object loadedAssetBundle) => loadedAssetBundle is Object obj && obj != null;

    private static void CollectAssetBundles(object abs)
    {
        if (abs is not IEnumerable<KeyValuePair<string, string>> pairs) return;
        foreach (var kv in pairs) KnownAssetBundles.Add(kv.Key);
    }

    private static bool ReturnCollectedAssetBundles(ref string[] __result)
    {
        if (KnownAssetBundles.Count == 0) return true;
        __result = [.. KnownAssetBundles];
        return false;
    }

    private static void OnNetHttpClientCtor(NetHttpClient __instance)
    {
        var f = AccessTools.Field(typeof(NetHttpClient), "isTrueDll");
        f?.SetValue(__instance, true);
    }

    private static void OnNetHttpClientCreate()
    {
        ServicePointManager.ServerCertificateValidationCallback = null;
    }

    private static void FallbackCharaMapColor(int colorID, ref CharacterMapColorData __result)
    {
        if (__result != null) return;
        var maps = Singleton<DataManager>.Instance.GetMapDatas();
        if (maps == null || maps.Count == 0) return;
        var fallbackKey = maps.First().Key;
        var slot = MapMaster.GetSlotData(fallbackKey);
        slot?.Load();
        __result = slot;
    }

    private static bool GuardCharacterSlot(ref MessageCharactorInfomationData data, Dictionary<int, CharacterSlotData> ____characterSlotData) =>
        ____characterSlotData != null && ____characterSlotData.ContainsKey(data.MapKey);

    private static void FillMissingMapColors(Dictionary<int, CharacterMapColorData> ____characterMapColors)
    {
        if (____characterMapColors == null) return;
        foreach (var kv in CollectAllMapColorIds())
            if (!____characterMapColors.ContainsKey(kv.Value))
                ____characterMapColors[kv.Value] = new CharacterMapColorData(kv.Value, kv.Key);
    }

    private static void FillMissingCharacterSlots(Dictionary<int, CharacterSlotData> ____characterSlotData)
    {
        if (____characterSlotData == null) return;
        foreach (var kv in CollectAllMapColorIds())
        {
            if (____characterSlotData.ContainsKey(kv.Value)) continue;
            var mc = Singleton<DataManager>.Instance.GetMapColorData(kv.Key);
            ____characterSlotData[kv.Value] = new CharacterSlotData(kv.Value, mc?.Color ?? new Color24(), mc?.ColorDark ?? new Color24());
        }
    }

    private static void FallbackMapColorData(int id, ref MapColorData __result)
    {
        if (__result != null) return;
        var colors = Singleton<DataManager>.Instance.GetMapColorDatas();
        if (colors != null && colors.Count > 0) __result = colors.First().Value;
    }

    private static Dictionary<int, int> CollectAllMapColorIds()
    {
        var map = new Dictionary<int, int>();
        var dm = Singleton<DataManager>.Instance;
        foreach (var kv in dm.GetMapDatas())
            if (!map.ContainsKey(kv.Value.ColorId.id)) map[kv.Value.ColorId.id] = kv.Key;
        foreach (var kv in dm.GetCharas())
            if (!map.ContainsKey(kv.Value.color.id)) map[kv.Value.color.id] = kv.Value.genre.id;
        foreach (var kv in dm.GetMapColorDatas())
            if (!map.ContainsKey(kv.Key)) map[kv.Key] = kv.Key;
        return map;
    }

    private static void GuardMissingDifficulty(MusicSelectProcess __instance)
    {
        var diffIdx = __instance.DifficultySelectIndex;
        for (var i = 0; i < 2; i++)
        {
            var musicId = GameManager.SelectMusicID[i];
            var diff = GameManager.SelectDifficultyID[i];
            if (diff < 0 || diff >= 5) continue;
            var music = Singleton<DataManager>.Instance.GetMusic(musicId);
            if (music == null || HasDifficulty(music, diff)) continue;

            var fallbacks = new List<int>(5);
            for (var d = 0; d < 5; d++)
                if (HasDifficulty(music, d)) fallbacks.Add(d);
            if (fallbacks.Count == 0) continue;

            var chosen = fallbacks[Random.Range(0, fallbacks.Count)];
            GameManager.SelectDifficultyID[i] = chosen;
            if (diffIdx != null && i < diffIdx.Length) diffIdx[i] = chosen;
            SidecarRole.Warn($"Music {musicId} missing difficulty {diff}; switched to {chosen}");
        }
    }

    private static bool HasDifficulty(MusicData music, int diff)
    {
        if (diff < 0 || diff >= music.notesData.Count) return false;
        var notes = music.notesData[diff];
        if (notes == null || !notes.isEnable) return false;
        if (notes.maxNotes > 0) return true;
        try
        {
            var dl = Singleton<DLMusicScoreManager>.Instance;
            return dl.ExistsMusicScore(music, diff, GameManager.TargetID.Left, out _)
                || dl.ExistsMusicScore(music, diff, GameManager.TargetID.Right, out _);
        }
        catch { return false; }
    }

    private static void PatchGetter(HarmonyLib.Harmony h, Type type, string propName, string hookName)
    {
        var m = AccessTools.PropertyGetter(type, propName);
        if (m != null) h.Patch(m, prefix: new HarmonyMethod(typeof(SidecarCompatFixes), hookName));
    }

    private static void PatchPrefix(HarmonyLib.Harmony h, Type type, string methodName, Type[] args, string hookName)
    {
        var m = args != null ? AccessTools.Method(type, methodName, args) : AccessTools.Method(type, methodName);
        if (m != null) h.Patch(m, prefix: new HarmonyMethod(typeof(SidecarCompatFixes), hookName));
    }

    private static void PatchPostfix(HarmonyLib.Harmony h, Type type, string methodName, Type[] args, string hookName)
    {
        var m = args != null ? AccessTools.Method(type, methodName, args) : AccessTools.Method(type, methodName);
        if (m != null) h.Patch(m, postfix: new HarmonyMethod(typeof(SidecarCompatFixes), hookName));
    }
}