using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text;
using HarmonyLib;
using MAI2.Util;
using Manager;
using MelonLoader;
using SinmaiDualSide.Core;
using Type = System.Type;
using Player = Manager.SoundManager.PlayerID;
using Acb = Manager.SoundManager.AcbID;

namespace SinmaiDualSide.Audio;

// Routes Side B's music stream to unused PlayerID.SystemEnd / AcbID.Max with L/R AISAC split and unlocks dual preview in ACF.
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class SideSound
{
    private const int Music = (int)Player.Music, MusicB = (int)Player.SystemEnd;
    private const int MusicSheet = (int)Acb.Music, MusicSheetB = (int)Acb.Max;
    private const int SpeakerLeft = 4, SpeakerRight = 5, HeadphoneLeft = 2, HeadphoneRight = 3;
    private static readonly float[] Master = [1f, 1f];
    private static bool _patchingAcf;
    private static GCHandle _pinnedAcf;

    internal static int[] MusicVoices => [Music, MusicB];
    internal static int MusicVoice => DualSideRuntime.Current == 1 ? MusicB : Music;

    internal static void Install(HarmonyLib.Harmony h)
    {
        Pre(typeof(SoundManager), nameof(SoundManager.Play), nameof(OwnCue));
        Pre(typeof(SoundManager), nameof(SoundManager.Stop), nameof(OwnVoice));
        Pre(typeof(SoundManager), nameof(SoundManager.Pause), nameof(OwnVoice));
        Pre(typeof(SoundManager), nameof(SoundManager.IsPlaying), nameof(AskVoice), [typeof(Player)]);
        Pre(typeof(SoundManager), nameof(SoundManager.StopAll), nameof(StopOwn));
        Pre(typeof(SoundManager), nameof(SoundManager.PlayBGM), nameof(OwnTarget));
        Pre(typeof(SoundManager), nameof(SoundManager.StopBGM), nameof(OwnTarget));
        Pre(typeof(SoundManager), nameof(SoundManager.SetVoiceCue), nameof(OwnTarget));
        Pre(typeof(SoundManager), nameof(SoundManager.SetPartnerVoiceCue), nameof(OwnTarget));

        var ctrl = typeof(SoundCtrl);
        foreach (var name in new[] { "Pause", "Seek", "SetVolume", "SetAisac", "ClearAisac", "ClearAisacAll" }) Pre(ctrl, name, nameof(OwnPlayer));
        foreach (var name in new[] { "GetPlayTiming", "IsPlaying", "IsPlayEnd" }) Pre(ctrl, name, nameof(AskPlayer));
        Pre(ctrl, "Stop", nameof(OnStop), [typeof(int), typeof(bool)]);
        Pre(ctrl, "LoadCueSheet", nameof(OnLoadCueSheet), [typeof(int), typeof(string)]);
        Pre(ctrl, "UnloadCueSheet", nameof(OnUnloadCueSheet), [typeof(int)]);
        Pre(ctrl, "Play", nameof(OnPlay), [typeof(SoundCtrl.PlaySetting)]);
        Pre(ctrl, "SetHeadPhoneVolume", nameof(OwnHeadphone));
        foreach (var name in new[] { "SetMasterVolume", "ResetMasterVolume" })
            h.Patch(AccessTools.Method(ctrl, name), postfix: new HarmonyMethod(typeof(SideSound), nameof(KeepMaster)));

        // Patch Mai2.acf Preview category CueLimit=1 -> none so both sides can preview songs simultaneously.
        h.Patch(AccessTools.Method(typeof(CriAtomEx), nameof(CriAtomEx.RegisterAcf), [typeof(CriFsBinder), typeof(string)]),
            prefix: new HarmonyMethod(typeof(SideSound), nameof(PatchAcfFile)) { priority = Priority.Low });
        h.Patch(AccessTools.Method(typeof(CriAtomEx), nameof(CriAtomEx.RegisterAcf), [typeof(byte[])]),
            prefix: new HarmonyMethod(typeof(SideSound), nameof(PatchAcfData)) { priority = Priority.Low });
        return;

        void Pre(Type type, string name, string hook, Type[] args = null) =>
            h.Patch(AccessTools.Method(type, name, args) ?? throw new MissingMethodException(type.Name, name),
                prefix: new HarmonyMethod(typeof(SideSound), hook));
    }

    internal static void Split(bool split)
    {
        var ctrl = Singleton<SoundCtrl>.Instance;
        var players = (IDictionary)AccessTools.Field(typeof(SoundCtrl), "_players").GetValue(ctrl);
        var side = AccessTools.Field(players[Music].GetType(), "TargetID").FieldType;
        if (!split)
        {
            var headphone = (float[])AccessTools.Field(typeof(SoundCtrl), "_headPhoneVolume").GetValue(ctrl);
            AccessTools.Method(players[Music].GetType(), "SetTarget").Invoke(players[Music], [Enum.Parse(side, "All")]);
            ctrl.SetAisac(Music, SpeakerRight, Master[0]);
            ctrl.SetAisac(Music, HeadphoneRight, headphone[1]);
            return;
        }

        Seat(Music, Enum.Parse(side, "Left"), SpeakerRight, HeadphoneRight);
        Seat(MusicB, Enum.Parse(side, "Right"), SpeakerLeft, HeadphoneLeft);
        Master[0] = Master[1] = (float)AccessTools.Field(typeof(SoundCtrl), "_masterVolume").GetValue(ctrl);
        return;

        void Seat(int voice, object target, int speakerOff, int headphoneOff)
        {
            var player = players[voice] ?? throw new InvalidOperationException("no sound voice " + voice);
            AccessTools.Method(player.GetType(), "SetTarget").Invoke(player, [target]);
            ctrl.SetAisac(voice, speakerOff, 0f);
            ctrl.SetAisac(voice, headphoneOff, 0f);
        }
    }

    private static int Owner(int voice)
    {
        if (voice is Music or (int)Player.SystemAdvVoice0) return 0;
        if (voice is MusicB or (int)Player.SystemAdvVoice1) return 1;
        if (voice < (int)Player.Sound_Sepalate_Start) return -1;
        return voice < (int)Player.Sound_Sepalate_Right ? 0 : 1;
    }

    private static bool Mine(int voice)
    {
        var owner = Owner(voice);
        return DualSideRuntime.Current < 0 || owner < 0 || owner == DualSideRuntime.Current;
    }

    private static bool OwnCue(ref Acb acbID, ref Player playerID, ref int target, int cueID, bool prepare, int startTime, float volume)
    {
        var side = DualSideRuntime.Current;
        if (side < 0 || playerID == Player.SystemStart) return true;
        if (playerID == Player.Music)
        {
            var mappedPlayer = MusicVoice;
            var mappedAcb = side == 1 && acbID == Acb.Music ? MusicSheetB : (int)acbID;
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
    private static void MapSheet(ref int id) { if (DualSideRuntime.Current == 1 && id == MusicSheet) id = MusicSheetB; }

    private static bool OnStop(ref int playerID)
    {
        AskPlayer(ref playerID);
        if (!Mine(playerID)) return false;
        AsyncCueSheet.OnStop(playerID);
        return true;
    }

    private static bool OnLoadCueSheet(SoundCtrl __instance, ref int id, string filePath, ref bool __result)
    {
        MapSheet(ref id);
        return AsyncCueSheet.OnLoad(__instance, id, filePath, ref __result);
    }

    private static bool OnUnloadCueSheet(SoundCtrl __instance, ref int id)
    {
        MapSheet(ref id);
        return AsyncCueSheet.OnUnload(__instance, id);
    }

    private static bool OnPlay(SoundCtrl.PlaySetting setting, ref float ____masterVolume)
    {
        var owner = Owner(setting.PlayerID);
        if (DualSideRuntime.Seeded && owner >= 0) ____masterVolume = Master[owner];
        return AsyncCueSheet.OnPlay(setting);
    }

    private static bool OwnTarget(ref int target)
    {
        if (DualSideRuntime.Current < 0) return true;
        if (target == 2) target = DualSideRuntime.Current;
        return target == DualSideRuntime.Current;
    }

    private static bool OwnHeadphone(int targerID) => DualSideRuntime.Current < 0 || targerID == DualSideRuntime.Current;

    private static bool StopOwn()
    {
        if (DualSideRuntime.Current < 0) return true;
        for (var voice = 0; voice < SoundManager.PlayingCueInfoList.Length; voice++)
            if (Owner(voice) == DualSideRuntime.Current) SoundManager.Stop((Player)voice);
        return false;
    }

    private static void KeepMaster(float ____masterVolume)
    {
        if (DualSideRuntime.Current != 1) Master[0] = ____masterVolume;
        if (DualSideRuntime.Current != 0) Master[1] = ____masterVolume;
    }

    // CRIWARE retains the raw pointer passed to RegisterAcf(byte[]); keep it pinned for the process lifetime.
    private static void PinAcf(byte[] data)
    {
        var next = GCHandle.Alloc(data, GCHandleType.Pinned);
        if (_pinnedAcf.IsAllocated) _pinnedAcf.Free();
        _pinnedAcf = next;
    }

    private static bool PatchAcfFile(CriFsBinder binder, string acfPath)
    {
        if (_patchingAcf || binder != null || string.IsNullOrEmpty(acfPath) || !File.Exists(acfPath)) return true;
        try
        {
            var bytes = File.ReadAllBytes(acfPath);
            if (!TryDisablePreviewCueLimit(bytes)) return true;
            PinAcf(bytes);
            _patchingAcf = true;
            try { CriAtomEx.RegisterAcf(bytes); }
            finally { _patchingAcf = false; }
            MelonLogger.Msg("[DualSide] Patched ACF Preview category cue limit");
            return false;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[DualSide] ACF patch failed ({acfPath}): {ex.Message}");
            return true;
        }
    }

    private static bool PatchAcfData(byte[] acfData)
    {
        if (_patchingAcf || acfData == null) return true;
        try
        {
            if (TryDisablePreviewCueLimit(acfData))
            {
                PinAcf(acfData);
                MelonLogger.Msg("[DualSide] Patched ACF Preview category cue limit (memory)");
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[DualSide] ACF memory patch failed: {ex.Message}");
        }
        return true;
    }

    private static bool TryDisablePreviewCueLimit(byte[] data)
    {
        if (data == null || data.Length < 32 || data[0] != '@' || data[1] != 'U' || data[2] != 'T' || data[3] != 'F')
            return false;

        const int b = 8;
        int rowsOff = ReadU16(data, b + 2), strOff = ReadI32(data, b + 4), dataOff = ReadI32(data, b + 8);
        int numCols = ReadU16(data, b + 16), numRows = ReadI32(data, b + 20);
        if (numRows < 1) return false;

        int p = b + 24, rp = b + rowsOff, catOff = -1;
        for (var i = 0; i < numCols; i++)
        {
            var flags = data[p++];
            int ct = flags & 0x0F, st = flags & 0xF0, nameOff = ReadI32(data, p);
            p += 4;
            var sz = UtfColSize(ct);
            if (sz < 0) return false;
            switch (st)
            {
                case 0x30:
                    p += sz;
                    break;
                case 0x50:
                    if (ct == 11 && ReadCString(data, b + strOff + nameOff) == "CategoryTable")
                        catOff = b + dataOff + ReadI32(data, rp);
                    rp += sz;
                    break;
            }
        }
        if (catOff < 0 || catOff + 32 > data.Length || data[catOff] != '@' || data[catOff + 1] != 'U' || data[catOff + 2] != 'T' || data[catOff + 3] != 'F')
            return false;

        var cb = catOff + 8;
        int cRowsOff = ReadU16(data, cb + 2), cStrOff = ReadI32(data, cb + 4);
        int cNumCols = ReadU16(data, cb + 16), cRowLen = ReadU16(data, cb + 18), cNumRows = ReadI32(data, cb + 20);

        int cp = cb + 24, idCol = -1, cmdCol = -1, cursor = 0;
        for (var i = 0; i < cNumCols; i++)
        {
            var flags = data[cp++];
            int ct = flags & 0x0F, st = flags & 0xF0, nameOff = ReadI32(data, cp);
            cp += 4;
            var sz = UtfColSize(ct);
            if (sz < 0) return false;
            switch (st)
            {
                case 0x30:
                    cp += sz;
                    break;
                case 0x50:
                {
                    var name = ReadCString(data, cb + cStrOff + nameOff);
                    if (name == "Id" && ct == 4) idCol = cursor;
                    else if (name == "CommandIndex" && ct == 2) cmdCol = cursor;
                    cursor += sz;
                    break;
                }
            }
        }
        if (idCol < 0 || cmdCol < 0) return false;

        for (var r = 0; r < cNumRows; r++)
        {
            var rowStart = cb + cRowsOff + r * cRowLen;
            if (rowStart + cRowLen > data.Length) break;
            if (ReadI32(data, rowStart + idCol) != 1) continue;
            var cmdPos = rowStart + cmdCol;
            if (ReadU16(data, cmdPos) == 0xFFFF) return false;
            data[cmdPos] = 0xFF;
            data[cmdPos + 1] = 0xFF;
            return true;
        }
        return false;
    }

    private static int UtfColSize(int ct) => ct switch
    {
        0 or 1 => 1,
        2 or 3 => 2,
        4 or 5 or 8 or 10 => 4,
        6 or 7 or 9 or 11 => 8,
        _ => -1
    };

    private static int ReadU16(byte[] d, int o) => d[o] << 8 | d[o + 1];
    private static int ReadI32(byte[] d, int o) => d[o] << 24 | d[o + 1] << 16 | d[o + 2] << 8 | d[o + 3];

    private static string ReadCString(byte[] d, int o)
    {
        var end = o;
        while (end < d.Length && d[end] != 0) end++;
        return Encoding.ASCII.GetString(d, o, end - o);
    }
}