using System;
using System.Collections;
using HarmonyLib;
using MAI2.Util;
using Manager;
using Type = System.Type;
using Player = Manager.SoundManager.PlayerID;
using Acb = Manager.SoundManager.AcbID;

namespace SinmaiDualSide;

// Uses the stock unused PlayerID.SystemEnd / AcbID.Max slots for Side B's independent music stream.
internal static class SideSound
{
    private const int Music = (int)Player.Music, MusicB = (int)Player.SystemEnd;
    private const int MusicSheet = (int)Acb.Music, MusicSheetB = (int)Acb.Max;
    private const int SpeakerLeft = 4, SpeakerRight = 5, HeadphoneLeft = 2, HeadphoneRight = 3;
    private static readonly float[] Master = { 1f, 1f };

    internal static int[] MusicVoices => new[] { Music, MusicB };
    internal static int MusicVoice => DualSide.Current == 1 ? MusicB : Music;

    internal static void Install(HarmonyLib.Harmony h)
    {
        void Pre(Type type, string name, string hook, Type[] args = null) =>
            h.Patch(AccessTools.Method(type, name, args) ?? throw new MissingMethodException(type.Name, name),
                prefix: new HarmonyMethod(typeof(SideSound), hook));

        Pre(typeof(SoundManager), nameof(SoundManager.Play), nameof(OwnCue));
        Pre(typeof(SoundManager), nameof(SoundManager.Stop), nameof(OwnVoice));
        Pre(typeof(SoundManager), nameof(SoundManager.Pause), nameof(OwnVoice));
        Pre(typeof(SoundManager), nameof(SoundManager.IsPlaying), nameof(AskVoice), new[] { typeof(Player) });
        Pre(typeof(SoundManager), nameof(SoundManager.StopAll), nameof(StopOwn));
        Pre(typeof(SoundManager), nameof(SoundManager.PlayBGM), nameof(OwnTarget));
        Pre(typeof(SoundManager), nameof(SoundManager.StopBGM), nameof(OwnTarget));
        Pre(typeof(SoundManager), nameof(SoundManager.SetVoiceCue), nameof(OwnTarget));
        Pre(typeof(SoundManager), nameof(SoundManager.SetPartnerVoiceCue), nameof(OwnTarget));

        var ctrl = typeof(SoundCtrl);
        foreach (string name in new[] { "Stop", "Pause", "Seek", "SetVolume", "SetAisac", "ClearAisac", "ClearAisacAll" }) Pre(ctrl, name, nameof(OwnPlayer));
        foreach (string name in new[] { "GetPlayTiming", "IsPlaying", "IsPlayEnd" }) Pre(ctrl, name, nameof(AskPlayer));
        foreach (string name in new[] { "LoadCueSheet", "UnloadCueSheet" }) Pre(ctrl, name, nameof(OwnSheet));
        Pre(ctrl, "SetHeadPhoneVolume", nameof(OwnHeadphone));
        Pre(ctrl, "Play", nameof(OwnMaster));
        foreach (string name in new[] { "SetMasterVolume", "ResetMasterVolume" })
            h.Patch(AccessTools.Method(ctrl, name), postfix: new HarmonyMethod(typeof(SideSound), nameof(KeepMaster)));
    }

    internal static void Split(bool split)
    {
        var ctrl = Singleton<SoundCtrl>.Instance;
        var players = (IDictionary)AccessTools.Field(typeof(SoundCtrl), "_players").GetValue(ctrl);
        void Seat(int voice, object target, int speakerOff, int headphoneOff)
        {
            object player = players[voice] ?? throw new InvalidOperationException("no sound voice " + voice);
            AccessTools.Method(player.GetType(), "SetTarget").Invoke(player, new[] { target });
            ctrl.SetAisac(voice, speakerOff, 0f);
            ctrl.SetAisac(voice, headphoneOff, 0f);
        }

        var side = AccessTools.Field(players[Music].GetType(), "TargetID").FieldType;
        if (!split)
        {
            var headphone = (float[])AccessTools.Field(typeof(SoundCtrl), "_headPhoneVolume").GetValue(ctrl);
            AccessTools.Method(players[Music].GetType(), "SetTarget").Invoke(players[Music], new[] { Enum.Parse(side, "All") });
            ctrl.SetAisac(Music, SpeakerRight, Master[0]);
            ctrl.SetAisac(Music, HeadphoneRight, headphone[1]);
            return;
        }

        Seat(Music, Enum.Parse(side, "Left"), SpeakerRight, HeadphoneRight);
        Seat(MusicB, Enum.Parse(side, "Right"), SpeakerLeft, HeadphoneLeft);
        Master[0] = Master[1] = (float)AccessTools.Field(typeof(SoundCtrl), "_masterVolume").GetValue(ctrl);
    }

    private static int Owner(int voice)
    {
        if (voice == Music || voice == (int)Player.SystemAdvVoice0) return 0;
        if (voice == MusicB || voice == (int)Player.SystemAdvVoice1) return 1;
        if (voice < (int)Player.Sound_Sepalate_Start) return -1;
        return voice < (int)Player.Sound_Sepalate_Right ? 0 : 1;
    }

    private static bool Mine(int voice)
    {
        int owner = Owner(voice);
        return DualSide.Current < 0 || owner < 0 || owner == DualSide.Current;
    }

    private static bool OwnCue(ref Acb acbID, ref Player playerID, ref int target, int cueID, bool prepare, int startTime, float volume)
    {
        int side = DualSide.Current;
        if (side < 0 || playerID == Player.SystemStart) return true;
        if (playerID == Player.Music)
        {
            int mappedPlayer = MusicVoice;
            int mappedAcb = side == 1 && acbID == Acb.Music ? MusicSheetB : (int)acbID;
            // Write directly so SoundManager.Play's target+cueID dedup cannot drop MusicPrepare(cueID=0) behind a same-frame SE/Voice cue 0.
            SoundManager.PlayingCueInfoList[mappedPlayer] = new SoundManager.PlayCueInfo(mappedAcb, mappedPlayer, cueID, prepare, side, startTime, volume);
            return false;
        }
        if (target == 2) target = side;
        return target == side && Mine((int)playerID);
    }

    private static bool OwnVoice(ref Player playerID) { AskVoice(ref playerID); return Mine((int)playerID); }
    private static void AskVoice(ref Player playerID) { if (playerID == Player.Music) playerID = (Player)MusicVoice; }
    private static bool OwnPlayer(ref int playerID) { AskPlayer(ref playerID); return Mine(playerID); }
    private static void AskPlayer(ref int playerID) { if (playerID == Music) playerID = MusicVoice; }
    private static void OwnSheet(ref int id) { if (DualSide.Current == 1 && id == MusicSheet) id = MusicSheetB; }

    private static bool OwnTarget(ref int target)
    {
        if (DualSide.Current < 0) return true;
        if (target == 2) target = DualSide.Current;
        return target == DualSide.Current;
    }

    private static bool OwnHeadphone(int targerID) => DualSide.Current < 0 || targerID == DualSide.Current;

    private static bool StopOwn()
    {
        if (DualSide.Current < 0) return true;
        for (int voice = 0; voice < SoundManager.PlayingCueInfoList.Length; voice++)
            if (Owner(voice) == DualSide.Current) SoundManager.Stop((Player)voice);
        return false;
    }

    private static void KeepMaster(float ____masterVolume)
    {
        if (DualSide.Current != 1) Master[0] = ____masterVolume;
        if (DualSide.Current != 0) Master[1] = ____masterVolume;
    }

    private static void OwnMaster(SoundCtrl.PlaySetting setting, ref float ____masterVolume)
    {
        int owner = Owner(setting.PlayerID);
        if (DualSide.Seeded && owner >= 0) ____masterVolume = Master[owner];
    }
}