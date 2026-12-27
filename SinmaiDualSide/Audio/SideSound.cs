using System.Collections;
using System.Diagnostics.CodeAnalysis;
using HarmonyLib;
using MAI2.Util;
using Manager;
using Player = Manager.SoundManager.PlayerID;
using Type = System.Type;

namespace SinmaiDualSide.Audio;

// Isolates Host audio strictly to the Left speaker/headphone channels while split in dual-process mode.
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class SideSound
{
    private const int Music = (int)Player.Music;
    private const int SpeakerRight = 5, HeadphoneRight = 3;

    private static float _master = 1f;
    private static bool _mutedRight;

    internal static void Install(HarmonyLib.Harmony h)
    {
        Pre(typeof(SoundManager), nameof(SoundManager.Play), nameof(OwnCue));
        Pre(typeof(SoundManager), nameof(SoundManager.PlayBGM), nameof(OwnTarget));
        Pre(typeof(SoundManager), nameof(SoundManager.StopBGM), nameof(OwnTarget));
        Pre(typeof(SoundManager), nameof(SoundManager.SetVoiceCue), nameof(OwnTarget));
        Pre(typeof(SoundManager), nameof(SoundManager.SetPartnerVoiceCue), nameof(OwnTarget));
        Pre(typeof(SoundCtrl), "Play", nameof(OnCtrlPlay), [typeof(SoundCtrl.PlaySetting)]);
        Pre(typeof(SoundCtrl), "SetHeadPhoneVolume", nameof(OwnHeadphone));
        foreach (var name in new[] { "SetMasterVolume", "ResetMasterVolume" })
            h.Patch(AccessTools.Method(typeof(SoundCtrl), name), postfix: new HarmonyMethod(typeof(SideSound), nameof(KeepMaster)));
        return;

        void Pre(Type type, string name, string hook, Type[] args = null) =>
            h.Patch(AccessTools.Method(type, name, args) ?? throw new MissingMethodException(type.Name, name),
                prefix: new HarmonyMethod(typeof(SideSound), hook));
    }

    internal static void Split(bool split)
    {
        _mutedRight = split;
        var ctrl = Singleton<SoundCtrl>.Instance;
        var players = (IDictionary)AccessTools.Field(typeof(SoundCtrl), "_players")?.GetValue(ctrl);
        if (players == null || !players.Contains(Music)) return;

        var musicObj = players[Music];
        var targetEnum = AccessTools.Field(musicObj.GetType(), "TargetID").FieldType;
        var setTarget = AccessTools.Method(musicObj.GetType(), "SetTarget");

        if (!split)
        {
            var headphone = (float[])AccessTools.Field(typeof(SoundCtrl), "_headPhoneVolume")?.GetValue(ctrl);
            setTarget?.Invoke(musicObj, [Enum.Parse(targetEnum, "All")]);
            ctrl.SetAisac(Music, SpeakerRight, _master);
            ctrl.SetAisac(Music, HeadphoneRight, headphone is { Length: > 1 } ? headphone[1] : 1f);
            return;
        }

        _master = (float)(AccessTools.Field(typeof(SoundCtrl), "_masterVolume")?.GetValue(ctrl) ?? 1f);
        setTarget?.Invoke(musicObj, [Enum.Parse(targetEnum, "Left")]);
        foreach (DictionaryEntry de in players)
        {
            var id = (int)de.Key;
            ctrl.SetAisac(id, SpeakerRight, 0f);
            ctrl.SetAisac(id, HeadphoneRight, 0f);
        }
    }

    private static bool OwnCue(ref Player playerID, ref int target)
    {
        if (!_mutedRight || playerID == Player.SystemStart) return true;
        if (target == 2) target = 0;
        if (target == 1) return false;
        return (int)playerID < (int)Player.Sound_Sepalate_Right;
    }

    private static bool OwnTarget(ref int target)
    {
        if (!_mutedRight) return true;
        if (target == 2) target = 0;
        return target == 0;
    }

    private static bool OwnHeadphone(int targerID) => !_mutedRight || targerID == 0;

    private static bool OnCtrlPlay(SoundCtrl __instance, SoundCtrl.PlaySetting setting)
    {
        if (!_mutedRight) return true;
        if (setting.SpekerTarget == 1) return false;
        if (setting.SpekerTarget == 2) setting.SpekerTarget = 0;
        __instance.SetAisac(setting.PlayerID, SpeakerRight, 0f);
        __instance.SetAisac(setting.PlayerID, HeadphoneRight, 0f);
        return true;
    }

    private static void KeepMaster(float ____masterVolume) => _master = ____masterVolume;
}