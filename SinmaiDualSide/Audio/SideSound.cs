using System.Collections;
using System.Diagnostics.CodeAnalysis;
using DB;
using HarmonyLib;
using MAI2.Util;
using Manager;
using SinmaiDualSide.Sidecar;
using Player = Manager.SoundManager.PlayerID;
using Type = System.Type;

namespace SinmaiDualSide.Audio;

// Isolates process audio strictly to its owned side while split:
// Host keeps Left (seat 0) and mutes Right (seat 1); Sidecar always keeps Right (seat 1) and mutes Left (seat 0).
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class SideSound
{
    private const int Music = (int)Player.Music;
    private const int HeadphoneLeft = 2, HeadphoneRight = 3;
    private const int SpeakerLeft = 4, SpeakerRight = 5;

    private static float _master = 1f;
    private static bool _isolated;

    private static int OwnedSeat => SidecarRole.IsSidecar ? 1 : 0;
    private static int MutedSeat => SidecarRole.IsSidecar ? 0 : 1;
    private static int MutedSpeaker => SidecarRole.IsSidecar ? SpeakerLeft : SpeakerRight;
    private static int MutedHeadphone => SidecarRole.IsSidecar ? HeadphoneLeft : HeadphoneRight;

    internal static void Install(HarmonyLib.Harmony h)
    {
        _isolated = SidecarRole.IsSidecar;
        Pre(typeof(SoundManager), nameof(SoundManager.Play), nameof(OwnCue));
        Pre(typeof(SoundManager), nameof(SoundManager.PlayBGM), nameof(OwnTarget));
        Pre(typeof(SoundManager), nameof(SoundManager.StopBGM), nameof(OwnTarget));
        Pre(typeof(SoundManager), nameof(SoundManager.SetVoiceCue), nameof(OwnTarget));
        Pre(typeof(SoundManager), nameof(SoundManager.SetPartnerVoiceCue), nameof(OwnTarget));
        Pre(typeof(SoundCtrl), "Play", nameof(OnCtrlPlay), [typeof(SoundCtrl.PlaySetting)]);
        Pre(typeof(SoundCtrl), "SetHeadPhoneVolume", nameof(OwnHeadphone));
        if (!SidecarRole.IsSidecar)
        {
            foreach (var name in new[] { "SetMasterVolume", "ResetMasterVolume" })
                h.Patch(AccessTools.Method(typeof(SoundCtrl), name), postfix: new HarmonyMethod(typeof(SideSound), nameof(KeepMaster)));
        }
        return;

        void Pre(Type type, string name, string hook, Type[] args = null) =>
            h.Patch(AccessTools.Method(type, name, args) ?? throw new MissingMethodException(type.Name, name),
                prefix: new HarmonyMethod(typeof(SideSound), hook));
    }

    internal static void Split(bool split)
    {
        _isolated = SidecarRole.IsSidecar || split;
        if (!SidecarRole.IsSidecar) NativeAudioBridge.SetMixEnabled(split);
        try
        {
            var ctrl = Singleton<SoundCtrl>.Instance;
            var players = (IDictionary)AccessTools.Field(typeof(SoundCtrl), "_players")?.GetValue(ctrl);
            if (players == null || !players.Contains(Music)) return;

            var musicObj = players[Music];
            var targetEnum = AccessTools.Field(musicObj.GetType(), "TargetID").FieldType;
            var setTarget = AccessTools.Method(musicObj.GetType(), "SetTarget");

            if (!_isolated)
            {
                var headphone = (float[])AccessTools.Field(typeof(SoundCtrl), "_headPhoneVolume")?.GetValue(ctrl);
                setTarget?.Invoke(musicObj, [Enum.Parse(targetEnum, "All")]);
                foreach (DictionaryEntry de in players)
                {
                    var id = (int)de.Key;
                    if (id == 5) ctrl.SetAisac(id, SpeakerRight, 1f);
                    else if (id is <= 3 or 6 or >= 42) ctrl.SetAisac(id, SpeakerRight, _master);
                }

                var user2P = Singleton<UserDataManager>.Instance?.GetUserData(1);
                var vol2P = user2P is { IsEntry: true }
                    ? user2P.Option.HeadPhoneVolume.GetValue()
                    : headphone is { Length: > 1 } ? headphone[1] : 0f;
                ctrl.SetHeadPhoneVolume(1, vol2P);
                return;
            }

            if (!SidecarRole.IsSidecar)
                _master = (float)(AccessTools.Field(typeof(SoundCtrl), "_masterVolume")?.GetValue(ctrl) ?? 1f);

            setTarget?.Invoke(musicObj, [Enum.Parse(targetEnum, SidecarRole.IsSidecar ? "Right" : "Left")]);
            var mutedSpeaker = MutedSpeaker;
            var mutedHeadphone = MutedHeadphone;
            foreach (DictionaryEntry de in players)
            {
                var id = (int)de.Key;
                ctrl.SetAisac(id, mutedSpeaker, 0f);
                ctrl.SetAisac(id, mutedHeadphone, 0f);
            }

            var ownedUser = Singleton<UserDataManager>.Instance?.GetUserData(OwnedSeat);
            if (ownedUser is { IsEntry: true })
                ctrl.SetHeadPhoneVolume(OwnedSeat, ownedUser.Option.HeadPhoneVolume.GetValue());
        }
        catch (Exception ex)
        {
            if (SidecarRole.IsSidecar) SidecarRole.Warn($"SideSound.Split failed: {ex.Message}");
        }
    }

    private static bool OwnCue(Player playerID, ref int target)
    {
        if (!_isolated) return true;
        if (!SidecarRole.IsSidecar && playerID == Player.SystemStart) return true;
        if (target == 2) target = OwnedSeat;
        if (target == MutedSeat) return false;
        return SidecarRole.IsSidecar
            ? playerID is < Player.Sound_Sepalate_Left or >= Player.Sound_Sepalate_Right
            : (int)playerID < (int)Player.Sound_Sepalate_Right;
    }

    private static bool OwnTarget(ref int target)
    {
        if (!_isolated) return true;
        if (target == 2) target = OwnedSeat;
        return target == OwnedSeat;
    }

    private static bool OwnHeadphone(int targerID) => !_isolated || targerID == OwnedSeat;

    private static bool OnCtrlPlay(SoundCtrl __instance, SoundCtrl.PlaySetting setting)
    {
        if (!_isolated) return true;
        if (setting.SpekerTarget == MutedSeat) return false;
        if (setting.SpekerTarget == 2) setting.SpekerTarget = OwnedSeat;
        __instance.SetAisac(setting.PlayerID, MutedSpeaker, 0f);
        __instance.SetAisac(setting.PlayerID, MutedHeadphone, 0f);
        return true;
    }

    private static void KeepMaster(float ____masterVolume) => _master = ____masterVolume;
}