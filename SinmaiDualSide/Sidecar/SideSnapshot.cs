using System.Collections;
using System.Reflection;
using AMDaemon;
using AMDaemon.Allnet;
using DB;
using HarmonyLib;
using MAI2.Util;
using Manager;
using Manager.Achieve;
using Manager.Operation;
using Net;
using Net.VO.Mai2;
using Util;

namespace SinmaiDualSide.Sidecar;

// Serializes and restores BootSync (auth/operation config) and SeatSnapshot (2P credit state at MusicSelect checkpoint).
internal static class SideSnapshot
{
    private static readonly HashSet<string> MachineGameManagerFields =
    [
        "StreamingAssetsPath", "IsGotoSystemTest", "IsGotoReboot", "IsException", "IsGotoSystemError", "IsErrorMode",
        "IsGameProcMode", "IsInitializeEnd", "_gameMasterPreTime", "_gameMasterTime", "_gameMasterFrame",
        "_gameMasterAddFrame", "_gameMasterPreRealTime", "_gameMasterTimeD", "_gameMasterPreTimeD"
    ];

    private static readonly string[] MapMasterFieldNames =
    [
        "RefUserMapList", "RefExistMapIDList", "IsCallAwake", "IsNeedAwake", "RefConvertUserMapList",
        "IsConvertMapDistance", "TicketID", "<IsCreateMapData>k__BackingField"
    ];

    private static readonly FieldInfo UserDataArrayField = AccessTools.Field(typeof(UserDataManager), "_userData");
    private static readonly FieldInfo NetUserDataArrayField = AccessTools.Field(typeof(NetDataManager), "_netUserData");
    private static readonly FieldInfo NetLoginVosField = AccessTools.Field(typeof(NetDataManager), "_loginVOs");
    private static readonly FieldInfo OpDataField = AccessTools.Field(typeof(OperationManager), "_operationData");
    private static readonly FieldInfo OpDownloadDataField = AccessTools.Field(typeof(OperationManager), "_downloadData");
    private static readonly FieldInfo OpAuthGoodField = AccessTools.Field(typeof(OperationManager), "<IsAuthGood>k__BackingField");
    private static readonly FieldInfo OpDownloaderField = AccessTools.Field(typeof(OperationManager), "_dataDownloader");
    private static readonly FieldInfo OpAuthDataField = AccessTools.Field(typeof(OperationManager), "_authData");
    private static readonly FieldInfo DlIsOnlineField = AccessTools.Field(typeof(DataDownloader), "_isOnline");
    private static readonly FieldInfo DlWasSuccessField = AccessTools.Field(typeof(DataDownloader), "<WasDownloadSuccessOnce>k__BackingField");
    private static readonly FieldInfo PlayBaseTimeField = AccessTools.Field(typeof(TimeManager), "<PlayBaseTime>k__BackingField");
    private static readonly FieldInfo ScoreListsField = AccessTools.Field(typeof(GamePlayManager), "_scoreLists");

    internal sealed class BootSyncPayload
    {
        internal bool AuthIsGood;
        internal string ServerUri;
        internal string ServerHost;
        internal uint LocationId;
        internal string LocationName;
        internal int RegionCode;
        internal string CountryCode;
        internal string AuthData;
        internal string Keychip;
        internal string BoardId;
        internal string GameId;
        internal string OptionMountRootPath;
        internal uint AppVersionRaw;
        internal string NetClientId;
        internal bool IsOnline;
        internal bool WasDownloadSuccessOnce;
        internal bool IsAliveAime;
        internal int CreditNow, CreditRemain, CoinToCredit;
        internal bool CreditFreePlay;
        internal int AdvVol;
        internal bool IsStandardSettingMachine;
        internal int MachineGroupID;
        internal bool IsEventMode;
        internal int EventModeTrack;
        internal bool IsContinue;
        internal bool IsDressCode;
        internal int GuestPlayTrack;
        internal OperationData OperationData;
        internal int HostX, HostY, HostW, HostH;
    }

    internal sealed class SeatPayload
    {
        internal UserData UserData;
        internal NetUserData NetUserData;
        internal UserLoginResponseVO LoginVo;
        internal string AccessToken;
        internal long PlayBaseTime;
        internal Dictionary<string, object> GameManagerFields;
        internal List<GameScoreList> TrackScores;
        internal Dictionary<string, object> GhostFields;
        internal Dictionary<string, object> MissionFields;
        internal Dictionary<string, object> TicketFields;
        internal Dictionary<string, object> CourseFields;
        internal Dictionary<string, object> MagicalPassFields;
        internal Dictionary<string, object> MapMasterFields;
        internal string[] ModStateKeys;
        internal byte[][] ModStateValues;
        internal int HostX, HostY, HostW, HostH;
    }

    internal sealed class HeartbeatPayload
    {
        internal int Phase;
        internal uint TrackNumber;
        internal int ScoreListCount;
        internal uint MaxTrackCount;
        internal long FreedomMs;
        internal bool InSong;
        internal bool ChoosingMusic;
        internal bool AtTitle;
        internal bool BusyTitle;
        internal bool IsEntry;
        internal bool IsFreedomMode;
        internal ulong ActiveUserId;
        internal bool IsOnline;
        internal int CreditNow, CreditRemain, CoinToCredit;
        internal bool CreditFreePlay;
        internal byte HoldProgress;

        internal byte[] ToBytes()
        {
            using var ms = new MemoryStream(56);
            using (var w = new BinaryWriter(ms))
            {
                w.Write(Phase);
                w.Write(TrackNumber);
                w.Write(ScoreListCount);
                w.Write(MaxTrackCount);
                w.Write(FreedomMs);
                w.Write(ActiveUserId);
                w.Write(CreditNow);
                w.Write(CreditRemain);
                w.Write(CoinToCredit);
                byte flags = 0;
                if (InSong) flags |= 1 << 0;
                if (ChoosingMusic) flags |= 1 << 1;
                if (AtTitle) flags |= 1 << 2;
                if (BusyTitle) flags |= 1 << 3;
                if (IsEntry) flags |= 1 << 4;
                if (IsFreedomMode) flags |= 1 << 5;
                if (IsOnline) flags |= 1 << 6;
                if (CreditFreePlay) flags |= 1 << 7;
                w.Write(flags);
                w.Write(HoldProgress);
            }
            return ms.ToArray();
        }

        internal static HeartbeatPayload FromBytes(byte[] data)
        {
            if (data == null || data.Length < 45) return null;
            using var ms = new MemoryStream(data, false);
            using var r = new BinaryReader(ms);
            var hb = new HeartbeatPayload
            {
                Phase = r.ReadInt32(),
                TrackNumber = r.ReadUInt32(),
                ScoreListCount = r.ReadInt32(),
                MaxTrackCount = r.ReadUInt32(),
                FreedomMs = r.ReadInt64(),
                ActiveUserId = r.ReadUInt64(),
                CreditNow = r.ReadInt32(),
                CreditRemain = r.ReadInt32(),
                CoinToCredit = r.ReadInt32()
            };
            var flags = r.ReadByte();
            hb.InSong = (flags & 1 << 0) != 0;
            hb.ChoosingMusic = (flags & 1 << 1) != 0;
            hb.AtTitle = (flags & 1 << 2) != 0;
            hb.BusyTitle = (flags & 1 << 3) != 0;
            hb.IsEntry = (flags & 1 << 4) != 0;
            hb.IsFreedomMode = (flags & 1 << 5) != 0;
            hb.IsOnline = (flags & 1 << 6) != 0;
            hb.CreditFreePlay = (flags & 1 << 7) != 0;
            hb.HoldProgress = data.Length > 45 ? r.ReadByte() : (byte)0;
            return hb;
        }
    }

    internal sealed class RemoteInputPayload
    {
        internal int Kind; // 1=Button, 2=Touch, 3=TrackSkip
        internal int Code;
        internal int Frames;

        internal byte[] ToBytes()
        {
            var buf = new byte[12];
            Buffer.BlockCopy(BitConverter.GetBytes(Kind), 0, buf, 0, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(Code), 0, buf, 4, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(Frames), 0, buf, 8, 4);
            return buf;
        }

        internal static RemoteInputPayload FromBytes(byte[] data) =>
            data is { Length: >= 12 }
                ? new RemoteInputPayload
                {
                    Kind = BitConverter.ToInt32(data, 0),
                    Code = BitConverter.ToInt32(data, 4),
                    Frames = BitConverter.ToInt32(data, 8)
                }
                : null;
    }

    internal static byte[] PackRect(SidecarWindow.Rect rc)
    {
        var buf = new byte[16];
        Buffer.BlockCopy(BitConverter.GetBytes(rc.Left), 0, buf, 0, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(rc.Top), 0, buf, 4, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(rc.Width), 0, buf, 8, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(rc.Height), 0, buf, 12, 4);
        return buf;
    }

    internal static bool TryUnpackRect(byte[] data, out int x, out int y, out int w, out int h)
    {
        if (data is not { Length: >= 16 })
        {
            x = y = w = h = 0;
            return false;
        }
        x = BitConverter.ToInt32(data, 0);
        y = BitConverter.ToInt32(data, 4);
        w = BitConverter.ToInt32(data, 8);
        h = BitConverter.ToInt32(data, 12);
        return true;
    }

    internal static byte[] CaptureBootSync(int hostX, int hostY, int hostW, int hostH)
    {
        var op = Singleton<OperationManager>.Instance;
        var am = SingletonStateMachine<AmManager, AmManager.EState>.Instance;
        var verRaw = am != null ? (uint)am.VersionNo.majorNo << 16 | (uint)am.VersionNo.minorNo << 8 | am.VersionNo.releaseNo : 1u << 16 | 70u << 8;

        var payload = new BootSyncPayload
        {
            AuthIsGood = op is { IsAuthGood: true },
            ServerUri = SafeRead(() => Auth.GameServerUri, string.Empty),
            ServerHost = SafeRead(() => Auth.GameServerHost, string.Empty),
            LocationId = SafeRead(() => Auth.LocationId, 1u),
            LocationName = SafeRead(() => Auth.LocationName, string.Empty),
            RegionCode = SafeRead(() => Auth.RegionCode, 1),
            CountryCode = SafeRead(() => Auth.CountryCode, "JPN"),
            AuthData = SafeRead(() => Auth.AuthData, string.Empty),
            Keychip = SafeRead(() => AMDaemon.System.KeychipId.Value, "A63E-01E88888888"),
            BoardId = SafeRead(() => AMDaemon.System.BoardId.Value, "A63E-01E88888888"),
            GameId = SafeRead(() => AMDaemon.System.GameId, "SDEZ"),
            OptionMountRootPath = SafeRead(() => AppImage.OptionMountRootPath, string.Empty),
            AppVersionRaw = verRaw,
            NetClientId = NetConfig.ClientId ?? string.Empty,
            IsOnline = op is { IsAliveServer: true },
            WasDownloadSuccessOnce = op is { WasDownloadSuccessOnce: true },
            IsAliveAime = op is { IsAliveAime: true },
            CreditNow = SafeRead(() => am?.Credit?.NowCredit ?? 0, 0),
            CreditRemain = SafeRead(() => am?.Credit?.Remain ?? 0, 0),
            CoinToCredit = SafeRead(() => am?.Credit?.CoinToCredit ?? 1, 1),
            CreditFreePlay = SafeRead(() => am?.Credit?.IsFreePlay() ?? false, false),
            AdvVol = SafeRead(() => (int)(am?.Backup?.gameSetting?.AdvVol ?? AdvertiseVolumeID._100), (int)AdvertiseVolumeID._100),
            IsStandardSettingMachine = SafeRead(() => am?.Backup?.gameSetting?.IsStandardSettingMachine ?? false, false),
            MachineGroupID = SafeRead(() => (int)(am?.Backup?.gameSetting?.MachineGroupID ?? 0), 0),
            IsEventMode = SafeRead(() => am?.Backup?.gameSetting?.IsEventMode ?? false, false),
            EventModeTrack = SafeRead(() => (int)(am?.Backup?.gameSetting?.EventModeTrack ?? EventModeMusicCountID._1), (int)EventModeMusicCountID._1),
            IsContinue = SafeRead(() => am?.Backup?.gameSetting?.IsContinue ?? true, true),
            IsDressCode = SafeRead(() => am?.Backup?.gameSetting?.IsDressCode ?? false, false),
            GuestPlayTrack = SafeRead(() => am?.Backup?.gameSetting?.GuestPlayTrack ?? 3, 3),
            OperationData = op != null ? OpDataField?.GetValue(op) as OperationData : null,
            HostX = hostX, HostY = hostY, HostW = hostW, HostH = hostH
        };
        return ObjectGraphCodec.Serialize(payload);
    }

    internal static BootSyncPayload ApplyBootSync(byte[] bytes)
    {
        var p = (BootSyncPayload)ObjectGraphCodec.Deserialize(bytes);
        var a = SidecarAmDaemonStub.AuthState;
        a.IsGood = p.AuthIsGood;
        a.GameServerUri = p.ServerUri ?? string.Empty;
        a.GameServerHost = p.ServerHost ?? string.Empty;
        a.LocationId = p.LocationId;
        a.LocationName = p.LocationName ?? string.Empty;
        a.RegionCode = p.RegionCode;
        a.CountryCode = p.CountryCode ?? "JPN";
        a.AuthData = p.AuthData ?? string.Empty;
        if (!string.IsNullOrEmpty(p.Keychip)) a.Keychip = p.Keychip;
        if (!string.IsNullOrEmpty(p.BoardId)) a.BoardId = p.BoardId;
        if (!string.IsNullOrEmpty(p.GameId)) a.GameId = p.GameId;
        if (!string.IsNullOrEmpty(p.OptionMountRootPath)) a.OptionMountRootPath = p.OptionMountRootPath;
        if (p.AppVersionRaw != 0) a.AppVersionRaw = p.AppVersionRaw;
        if (!string.IsNullOrEmpty(p.NetClientId)) NetConfig.ClientId = p.NetClientId;

        a.IsOnline = p.IsOnline;
        a.CreditNow = p.CreditNow;
        a.CreditRemain = p.CreditRemain;
        a.CoinToCredit = p.CoinToCredit;
        a.CreditFreePlay = p.CreditFreePlay;

        var backup = SingletonStateMachine<AmManager, AmManager.EState>.Instance?.Backup?.gameSetting;
        if (backup != null)
        {
            backup.AdvVol = (AdvertiseVolumeID)p.AdvVol;
            backup.IsStandardSettingMachine = p.IsStandardSettingMachine;
            backup.MachineGroupID = (MachineGroupID)p.MachineGroupID;
            backup.IsEventMode = p.IsEventMode;
            backup.EventModeTrack = (EventModeMusicCountID)p.EventModeTrack;
            backup.IsContinue = p.IsContinue;
            backup.IsDressCode = p.IsDressCode;
            backup.GuestPlayTrack = p.GuestPlayTrack > 0 ? p.GuestPlayTrack : 3;
        }

        var op = Singleton<OperationManager>.Instance;
        if (op != null)
        {
            OpAuthGoodField?.SetValue(op, p.AuthIsGood);
            if (p.OperationData != null)
            {
                OpDataField?.SetValue(op, p.OperationData);
                OpDownloadDataField?.SetValue(op, p.OperationData);
            }
            if (op.ShopData != null)
            {
                op.ShopData.ShopName = p.LocationName ?? string.Empty;
                op.ShopData.RegionCode = p.RegionCode;
                op.ShopData.LocationId = p.LocationId;
                op.ShopData.CountryCode = p.CountryCode ?? "JPN";
            }
            var authObj = OpAuthDataField?.GetValue(op);
            if (authObj != null && !string.IsNullOrEmpty(p.AuthData))
                AccessTools.Method(authObj.GetType(), "SetAuthData", [typeof(string)])?.Invoke(authObj, [p.AuthData]);

            var dl = OpDownloaderField?.GetValue(op);
            if (dl != null)
            {
                DlIsOnlineField?.SetValue(dl, p.IsOnline);
                DlWasSuccessField?.SetValue(dl, p.WasDownloadSuccessOnce);
            }
            RefreshOperationManagers(includeScoreRanking: true);
        }
        return p;
    }

    internal static void SyncSidecarOnlineState(bool isOnline)
    {
        var op = Singleton<OperationManager>.Instance;
        var dl = op != null ? OpDownloaderField?.GetValue(op) : null;
        if (dl != null) DlIsOnlineField?.SetValue(dl, isOnline);
    }

    internal static void RefreshOperationManagers(bool includeScoreRanking)
    {
        Singleton<EventManager>.Instance?.UpdateEvent();
        Singleton<FestaManager>.Instance?.Initalize();
        Singleton<CollectionAchieve>.Instance?.Initialize();
        Singleton<SpecialEffectManager>.Instance?.Initialize();
        Singleton<MusicRankingManager>.Instance?.Initialize();
        if (includeScoreRanking)
        {
            try { Singleton<ScoreRankingManager>.Instance?.UpdateData(); }
            catch (Exception ex) { SidecarRole.Warn($"ScoreRankingManager.UpdateData skipped: {ex.Message}"); }
        }
    }

    internal static byte[] CaptureSeat(int seat, int hostX, int hostY, int hostW, int hostH)
    {
        var udArr = UserDataArrayField?.GetValue(Singleton<UserDataManager>.Instance) as UserData[];
        var netArr = NetUserDataArrayField?.GetValue(Singleton<NetDataManager>.Instance) as NetUserData[];
        var loginArr = NetLoginVosField?.GetValue(Singleton<NetDataManager>.Instance) as UserLoginResponseVO[];

        var trackScores = new List<GameScoreList>();
        if (ScoreListsField?.GetValue(Singleton<GamePlayManager>.Instance) is IList scoreLogs)
        {
            foreach (var entry in scoreLogs)
                trackScores.Add(AccessTools.Field(entry.GetType(), "_score")?.GetValue(entry) is GameScoreList[] arr && seat < arr.Length ? arr[seat] : null);
        }

        var modStates = DualSideApi.CaptureModStates(seat);
        string[] modKeys = null;
        byte[][] modVals = null;
        if (modStates is { Count: > 0 })
        {
            modKeys = new string[modStates.Count];
            modVals = new byte[modStates.Count][];
            var idx = 0;
            foreach (var kv in modStates)
            {
                modKeys[idx] = kv.Key;
                modVals[idx] = kv.Value;
                idx++;
            }
        }

        var payload = new SeatPayload
        {
            UserData = udArr != null && seat < udArr.Length ? udArr[seat] : null,
            NetUserData = netArr != null && seat < netArr.Length ? netArr[seat] : null,
            LoginVo = loginArr != null && seat < loginArr.Length ? loginArr[seat] : null,
            AccessToken = Singleton<OperationManager>.Instance?.GetAccessToken(seat) ?? string.Empty,
            PlayBaseTime = PlayBaseTimeField != null ? (long)PlayBaseTimeField.GetValue(null) : 0L,
            GameManagerFields = CaptureGameManager(seat),
            TrackScores = trackScores,
            GhostFields = CaptureManagerSeat(Singleton<GhostManager>.Instance, seat),
            MissionFields = CaptureManagerSeat(Singleton<MissionManager>.Instance, seat),
            TicketFields = CaptureManagerSeat(Singleton<TicketManager>.Instance, seat),
            CourseFields = CaptureManagerSeat(Singleton<CourseManager>.Instance, seat),
            MagicalPassFields = CaptureManagerSeat(Singleton<MagicalPassManager>.Instance, seat),
            MapMasterFields = CaptureSelectedFields(Singleton<MapMaster>.Instance, MapMasterFieldNames, seat),
            ModStateKeys = modKeys,
            ModStateValues = modVals,
            HostX = hostX, HostY = hostY, HostW = hostW, HostH = hostH
        };
        return ObjectGraphCodec.Serialize(payload);
    }

    internal static SeatPayload ApplySeat(byte[] bytes, int seat, bool overwriteScalars)
    {
        var p = (SeatPayload)ObjectGraphCodec.Deserialize(bytes);
        if (UserDataArrayField?.GetValue(Singleton<UserDataManager>.Instance) is UserData[] udArr && seat < udArr.Length && p.UserData != null)
            udArr[seat] = p.UserData;
        if (NetUserDataArrayField?.GetValue(Singleton<NetDataManager>.Instance) is NetUserData[] netArr && seat < netArr.Length && p.NetUserData != null)
            netArr[seat] = p.NetUserData;
        if (NetLoginVosField?.GetValue(Singleton<NetDataManager>.Instance) is UserLoginResponseVO[] loginArr && seat < loginArr.Length && p.LoginVo != null)
            loginArr[seat] = p.LoginVo;

        if (!string.IsNullOrEmpty(p.AccessToken))
            Singleton<OperationManager>.Instance?.SetAccessToken(seat, p.AccessToken);

        if (overwriteScalars && PlayBaseTimeField != null && p.PlayBaseTime != 0)
            PlayBaseTimeField.SetValue(null, p.PlayBaseTime);

        RestoreGameManager(p.GameManagerFields, seat, overwriteScalars);
        RestoreTrackScores(p.TrackScores, seat);
        RestoreManagerSeat(Singleton<GhostManager>.Instance, p.GhostFields, seat, overwriteScalars);
        RestoreManagerSeat(Singleton<MissionManager>.Instance, p.MissionFields, seat, overwriteScalars);
        RestoreManagerSeat(Singleton<TicketManager>.Instance, p.TicketFields, seat, overwriteScalars);
        RestoreManagerSeat(Singleton<CourseManager>.Instance, p.CourseFields, seat, overwriteScalars);
        RestoreManagerSeat(Singleton<MagicalPassManager>.Instance, p.MagicalPassFields, seat, overwriteScalars);
        RestoreSelectedFields(Singleton<MapMaster>.Instance, p.MapMasterFields, seat, overwriteScalars);
        if (p.ModStateKeys != null && p.ModStateValues != null)
        {
            var count = Math.Min(p.ModStateKeys.Length, p.ModStateValues.Length);
            if (count > 0)
            {
                var dict = new Dictionary<string, byte[]>(count, StringComparer.Ordinal);
                for (var i = 0; i < count; i++)
                    if (!string.IsNullOrEmpty(p.ModStateKeys[i])) dict[p.ModStateKeys[i]] = p.ModStateValues[i];
                DualSideApi.RestoreModStates(seat, dict);
            }
        }
        return p;
    }

    private static Dictionary<string, object> CaptureGameManager(int seat)
    {
        var dict = new Dictionary<string, object>(64, StringComparer.Ordinal);
        foreach (var f in typeof(GameManager).GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
        {
            if (f.IsLiteral || f.IsInitOnly || ObjectGraphCodec.IsSkippedType(f.FieldType)) continue;
            var key = f.Name[0] == '<' ? f.Name.Substring(1, f.Name.IndexOf('>') - 1) : f.Name;
            if (MachineGameManagerFields.Contains(key)) continue;
            var val = f.GetValue(null);
            if (val is Array { Rank: 1, Length: >= 2 } arr)
                dict[f.Name] = arr.GetValue(seat);
            else
                dict[f.Name] = val;
        }
        return dict;
    }

    private static void RestoreGameManager(Dictionary<string, object> dict, int seat, bool overwriteScalars)
    {
        if (dict == null) return;
        foreach (var f in typeof(GameManager).GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
        {
            if (f.IsLiteral || f.IsInitOnly || !dict.TryGetValue(f.Name, out var incoming)) continue;
            var cur = f.GetValue(null);
            if (cur is Array { Rank: 1, Length: >= 2 } arr)
            {
                var elem = arr.GetType().GetElementType();
                if (incoming == null || elem.IsInstanceOfType(incoming))
                    arr.SetValue(incoming, seat);
            }
            else if (overwriteScalars)
            {
                if (incoming == null || f.FieldType.IsInstanceOfType(incoming))
                    f.SetValue(null, incoming);
            }
            else if (f.Name == "_freedomTime" && GameManager.IsFreedomMode && incoming is long incomingMs && incomingMs > GameManager.GetFreedomModeMSec())
            {
                f.SetValue(null, incomingMs);
            }
        }
    }

    private static void RestoreTrackScores(List<GameScoreList> incoming, int seat)
    {
        if (incoming == null || ScoreListsField?.GetValue(Singleton<GamePlayManager>.Instance) is not IList scoreLogs) return;
        var itemType = scoreLogs.GetType().GetGenericArguments()[0];
        var scoreArrField = AccessTools.Field(itemType, "_score");
        while (scoreLogs.Count < incoming.Count)
            scoreLogs.Add(Activator.CreateInstance(itemType));
        for (var i = 0; i < incoming.Count; i++)
        {
            if (incoming[i] == null) continue;
            if (scoreArrField?.GetValue(scoreLogs[i]) is GameScoreList[] arr && seat < arr.Length)
                arr[seat] = incoming[i];
        }
    }

    private static Dictionary<string, object> CaptureManagerSeat(object mgr, int seat)
    {
        if (mgr == null) return null;
        var dict = new Dictionary<string, object>(16, StringComparer.Ordinal);
        for (var t = mgr.GetType(); t != null && t != typeof(object); t = t.BaseType)
        {
            foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (f.IsStatic || ObjectGraphCodec.IsSkippedType(f.FieldType)) continue;
                var val = f.GetValue(mgr);
                if (val is Array { Rank: 1, Length: >= 2 } arr)
                    dict[f.Name] = arr.GetValue(seat);
                else
                    dict[f.Name] = val;
            }
        }
        return dict;
    }

    private static void RestoreManagerSeat(object mgr, Dictionary<string, object> dict, int seat, bool overwriteScalars)
    {
        if (mgr == null || dict == null) return;
        for (var t = mgr.GetType(); t != null && t != typeof(object); t = t.BaseType)
        {
            foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (f.IsStatic || !dict.TryGetValue(f.Name, out var incoming)) continue;
                var cur = f.GetValue(mgr);
                if (cur is Array { Rank: 1, Length: >= 2 } arr)
                {
                    var elem = arr.GetType().GetElementType();
                    if (incoming == null || elem.IsInstanceOfType(incoming))
                        arr.SetValue(incoming, seat);
                }
                else if (overwriteScalars && (incoming == null || f.FieldType.IsInstanceOfType(incoming)))
                {
                    f.SetValue(mgr, incoming);
                }
            }
        }
    }

    private static Dictionary<string, object> CaptureSelectedFields(object obj, string[] names, int seat)
    {
        if (obj == null) return null;
        var dict = new Dictionary<string, object>(names.Length, StringComparer.Ordinal);
        foreach (var n in names)
        {
            var f = AccessTools.Field(obj.GetType(), n);
            if (f == null) continue;
            var val = f.GetValue(obj);
            if (val is Array { Rank: 1, Length: >= 2 } arr) dict[n] = arr.GetValue(seat);
            else dict[n] = val;
        }
        return dict;
    }

    private static void RestoreSelectedFields(object obj, Dictionary<string, object> dict, int seat, bool overwriteScalars)
    {
        if (obj == null || dict == null) return;
        foreach (var kv in dict)
        {
            var f = AccessTools.Field(obj.GetType(), kv.Key);
            if (f == null) continue;
            var cur = f.GetValue(obj);
            if (cur is Array { Rank: 1, Length: >= 2 } arr)
            {
                var elem = arr.GetType().GetElementType();
                if (kv.Value == null || elem.IsInstanceOfType(kv.Value))
                    arr.SetValue(kv.Value, seat);
            }
            else if (overwriteScalars && (kv.Value == null || f.FieldType.IsInstanceOfType(kv.Value)))
            {
                f.SetValue(obj, kv.Value);
            }
        }
    }

    private static T SafeRead<T>(Func<T> getter, T fallback)
    {
        try { return getter(); }
        catch { return fallback; }
    }
}