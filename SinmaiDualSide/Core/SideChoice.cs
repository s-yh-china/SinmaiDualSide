using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using DB;
using HarmonyLib;
using MAI2.Util;
using Manager;
using Monitor;
using Monitor.MusicSelect.ChainList;
using Process;
using Process.AdvertiseCommercial;
using SinmaiDualSide.Sidecar;
using UnityEngine;
using UnityEngine.UI;
using Area = Manager.InputManager.TouchPanelArea;
using Cue = Mai2.Mai2Cue.Cue;
using Page = Process.MusicSelectProcess.SubSequence;

namespace SinmaiDualSide.Core;

// Bottom split/rejoin plate (E5/D5) on genre and song select pages plus FREEDOM remaining-time pill for both Host and Sidecar.
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class SideChoice
{
    private enum Offer { None, Apart, Together, Wait, Uneven }

    private static readonly Area[] Touch = [Area.E5, Area.D5];

    private static readonly FieldInfo Extra = Need("_extraSlotFlag"),
        SongSort = Need("_musicSortSetting"), PlayStatus = Need("_playStatusSetting"), Curtains = AccessTools.Field(typeof(FadeProcess), "fadeObject");
    private static readonly FieldInfo MusicChainListField = AccessTools.Field(typeof(MusicSelectMonitor), "_musicChainList");
    private static readonly FieldInfo CardCopyrightImageField = AccessTools.Field(typeof(MusicChainCardObejct), "_copyRightImage");
    private static readonly FieldInfo PleaseWaitMonitorsField = AccessTools.Field(typeof(PleaseWaitProcess), "_monitors");
    private static readonly FieldInfo MonitorMainField = AccessTools.Field(typeof(MonitorBase), "Main");
    private static readonly MethodInfo Category = AccessTools.Method(typeof(MusicSelectProcess), "GetSelectCategoryID") ?? throw new MissingMethodException("GetSelectCategoryID");

    private static readonly Plate[] Plates = new Plate[2];
    private static readonly IdlePlate[] IdlePlates = new IdlePlate[2];
    private static FadeProcess _curtain;
    private static Action _behind;

    private static FieldInfo Need(string name) => AccessTools.Field(typeof(MusicSelectProcess), name) ?? throw new MissingFieldException(nameof(MusicSelectProcess), name);

    internal static void Install(HarmonyLib.Harmony h)
    {
        h.Patch(AccessTools.DeclaredMethod(typeof(FadeProcess), nameof(FadeProcess.ProcessingProcess)),
            prefix: new HarmonyMethod(typeof(SideChoice), nameof(CurtainClosed)));
        var setCopyright = AccessTools.Method(typeof(MusicChainCardObejct), nameof(MusicChainCardObejct.SetCopyright), [typeof(Texture2D)]);
        if (setCopyright != null)
            h.Patch(setCopyright, postfix: new HarmonyMethod(typeof(SideChoice), nameof(HideCopyrightUnderPlate)));
        var setTimer = AccessTools.Method(typeof(CommonTimer), nameof(CommonTimer.SetTimerCount), [typeof(uint), typeof(bool)]);
        if (setTimer != null)
            h.Patch(setTimer, postfix: new HarmonyMethod(typeof(SideChoice), nameof(HideInfinityUnderPlate)));
    }

    internal static void Forget()
    {
        _curtain = null;
        _behind = null;
        HideIdlePlates();
    }

    private static void HideCopyrightUnderPlate(MusicChainCardObejct __instance, RawImage ____copyRightImage)
    {
        if (__instance == null || ____copyRightImage == null) return;
        var cardTransform = __instance.transform;
        for (var i = 0; i < Plates.Length; i++)
        {
            var plate = Plates[i];
            if (plate is not { SuppressBottomUi: true } || plate.MusicChainRoot == null) continue;
            if (!cardTransform.IsChildOf(plate.MusicChainRoot)) continue;
            var holder = ____copyRightImage.transform.parent;
            if (holder != null && holder.gameObject.activeSelf) holder.gameObject.SetActive(false);
            return;
        }
    }

    private static void HideInfinityUnderPlate(CommonTimer __instance, bool isInfinity, Image ____infinityImage)
    {
        if (!isInfinity || __instance == null || ____infinityImage == null) return;
        var side = __instance.MonitorIndex;
        if (side is 0 or 1 && Plates[side] is { SuppressBottomUi: true } && ____infinityImage.gameObject.activeSelf)
            ____infinityImage.gameObject.SetActive(false);
    }

    private static void CurtainClosed(FadeProcess __instance)
    {
        if (_curtain == null || !ReferenceEquals(__instance, _curtain)) return;
        var behind = _behind;
        _curtain = null;
        _behind = null;
        behind();
    }

    internal static void FrameHost(ProcessDataContainer boxA)
    {
        if (!DualProcessHost.IsSplit)
        {
            Together(boxA);
            return;
        }
        HideIdlePlates();
        if (SplitGuards.IsPartFading || DualProcessHost.IsPartPending)
        {
            Plates[0]?.Hide();
            Plates[1]?.Hide();
            return;
        }

        var peer = DualProcessHost.PeerState;
        var titleA = AtTitle(boxA, out var busyA);
        if (titleA && !busyA && peer is { AtTitle: true, BusyTitle: false })
        {
            DualProcessHost.AbortToSingle();
            return;
        }

        var select = Select(boxA);
        var eligible = select != null && select.IsEntry(0) && peer is { IsEntry: true }
            && !GameManager.IsCourseMode && !GameManager.IsEventMode && !GameManager.IsTutorial && !select.IsConnectionFolder();
        var here = eligible && Choosing(select, 0);
        var offer = ResolveSplitOffer(0, here, peer, out var even);
        Show(0, select, offer, suppressBottomUi: eligible && IsSelectPage(select, 0), allowClock: true);

        if (!here || _curtain != null || !Touched(0)) return;
        SoundManager.PlaySE(even ? Cue.SE_SYS_FIX : Cue.SE_ENTRY_AIME_ERROR, 0);
        if (!even) return;
        TriggerHostRejoin(boxA, select);
    }

    internal static void TriggerHostRejoinFromRemote(ProcessDataContainer boxA)
    {
        if (!DualProcessHost.IsSplit || _curtain != null) return;
        var select = Select(boxA);
        var peer = DualProcessHost.PeerState;
        if (select == null || !select.IsEntry(0) || !Choosing(select, 0) || select.IsConnectionFolder()
            || GameManager.IsCourseMode || GameManager.IsEventMode || GameManager.IsTutorial) return;
        if (peer is not { IsEntry: true, ChoosingMusic: true } || peer.IsFreedomMode != GameManager.IsFreedomMode) return;
        if (SidecarServiceProxy.IsDuplicatePeerUser(0, peer)) return;
        if (LocalTracks() != $"{peer.TrackNumber}/{peer.ScoreListCount}/{peer.MaxTrackCount}") return;
        SoundManager.PlaySE(Cue.SE_SYS_FIX, 0);
        TriggerHostRejoin(boxA, select);
    }

    private static void TriggerHostRejoin(ProcessDataContainer boxA, MusicSelectProcess select)
    {
        KeepPlace(select);
        var captured = select;
        DualProcessHost.RequestRejoin(() =>
        {
            var cur = Select(boxA) ?? captured;
            if (cur != null) Leave(cur, boxA, new MusicSelectProcess(boxA));
        });
    }

    internal static void FrameSidecar(ProcessDataContainer boxB, SideSnapshot.HeartbeatPayload peer)
    {
        var select = Select(boxB);
        var eligible = select != null && select.IsEntry(1) && peer is { IsEntry: true }
            && !GameManager.IsCourseMode && !GameManager.IsEventMode && !GameManager.IsTutorial && !select.IsConnectionFolder();
        var here = eligible && Choosing(select, 1);
        var offer = ResolveSplitOffer(1, here, peer, out var even);
        Show(1, select, offer, suppressBottomUi: eligible && IsSelectPage(select, 1), allowClock: true);

        if (!here || _curtain != null || !Touched(1)) return;
        SoundManager.PlaySE(even ? Cue.SE_SYS_FIX : Cue.SE_ENTRY_AIME_ERROR, 1);
        if (!even) return;
        KeepPlace(select);
        SidecarSession.RequestRejoin();
    }

    private static Offer ResolveSplitOffer(int localSeat, bool here, SideSnapshot.HeartbeatPayload peer, out bool even)
    {
        var peerChoosing = peer is { IsEntry: true, ChoosingMusic: true };
        var peerTracks = peer != null ? $"{peer.TrackNumber}/{peer.ScoreListCount}/{peer.MaxTrackCount}" : string.Empty;
        var both = here && peerChoosing;
        even = both && peer.IsFreedomMode == GameManager.IsFreedomMode
            && !SidecarServiceProxy.IsDuplicatePeerUser(localSeat, peer)
            && LocalTracks() == peerTracks;
        return !here ? Offer.None : even ? Offer.Together : both ? Offer.Uneven : Offer.Wait;
    }

    private static void Together(ProcessDataContainer box)
    {
        var select = Select(box);
        var bothEntered = select != null && select.IsEntry(0) && select.IsEntry(1);
        var eligible = DualProcessHost.IsSidecarReady && bothEntered
            && !GameManager.IsCourseMode && !GameManager.IsEventMode && !GameManager.IsTutorial && !select.IsConnectionFolder();
        var offer = eligible && Choosing(select, 0) && Choosing(select, 1);
        for (var player = 0; player < 2; player++)
            Show(player, select, offer ? Offer.Apart : Offer.None, suppressBottomUi: eligible && IsSelectPage(select, player), allowClock: bothEntered);

        if (offer && (Touched(0) || Touched(1)))
        {
            HideIdlePlates();
            for (var player = 0; player < 2; player++) SoundManager.PlaySE(Cue.SE_SYS_FIX, player);
            Behind(Leave(select, box, new MusicSelectProcess(box)), curtain =>
                DualSideRuntime.Part(curtain, ((GameObject[])Curtains.GetValue(curtain))[1].transform));
            return;
        }

        UpdateSoloIdleSplit(box, select);
    }

    private static void UpdateSoloIdleSplit(ProcessDataContainer box, MusicSelectProcess select)
    {
        var udm = Singleton<UserDataManager>.Instance;
        var entry0 = udm?.GetUserData(0)?.IsEntry ?? false;
        var entry1 = udm?.GetUserData(1)?.IsEntry ?? false;
        if (entry0 == entry1 || !DualProcessHost.IsSidecarReady || _curtain != null
            || GameManager.IsCourseMode || GameManager.IsEventMode || GameManager.IsTutorial)
        {
            HideIdlePlates();
            return;
        }

        var monitors = FindPleaseWaitMonitors(box);
        if (monitors is not { Length: >= 2 })
        {
            HideIdlePlates();
            return;
        }

        if (entry0)
        {
            // 1P solo -> idle right screen (2P) can open standalone 2P Advertise at any time without interrupting 1P.
            IdlePlates[0]?.Hide();
            var m = monitors[1];
            if (!IsIdleMonitorUsable(m))
            {
                IdlePlates[1]?.Hide();
                return;
            }
            ShowIdlePlate(1, m);
            if (!Touched(1)) return;
            SoundManager.PlaySE(Cue.SE_SYS_FIX, 1);
            HideIdlePlates();
            DualProcessHost.OpenSidecarStandalone();
            return;
        }

        // 2P solo -> idle left screen (1P) only offers split while 2P is on genre/music select so 2P can be handed off cleanly.
        IdlePlates[1]?.Hide();
        var leftMon = monitors[0];
        if (select == null || !Choosing(select, 1) || select.IsConnectionFolder() || !IsIdleMonitorUsable(leftMon))
        {
            IdlePlates[0]?.Hide();
            return;
        }
        ShowIdlePlate(0, leftMon);
        if (!Touched(0)) return;
        SoundManager.PlaySE(Cue.SE_SYS_FIX, 0);
        HideIdlePlates();
        Behind(Leave(select, box, new AdvertiseProcess(box)), curtain =>
            DualProcessHost.PartToHostAdvertise(curtain, ((GameObject[])Curtains.GetValue(curtain))[1].transform));
    }

    private static PleaseWaitMonitor[] FindPleaseWaitMonitors(ProcessDataContainer box)
    {
        if (box?.processManager == null || PleaseWaitMonitorsField == null) return null;
        foreach (var step in GameHandles.ProcessList(box.processManager))
        {
            if (step.State == ProcessManager.ProcessState.Released) continue;
            if (step.Process is PleaseWaitProcess pw)
                return PleaseWaitMonitorsField.GetValue(pw) as PleaseWaitMonitor[];
        }
        return null;
    }

    private static Transform GetPleaseWaitMain(PleaseWaitMonitor monitor) =>
        monitor == null ? null
        : (MonitorMainField?.GetValue(monitor) as Component)?.transform ?? monitor.transform.Find("Canvas/Main");

    private static bool IsIdleMonitorUsable(PleaseWaitMonitor monitor)
    {
        if (monitor == null || !monitor.gameObject.activeInHierarchy || monitor._isDispButton) return false;
        var main = GetPleaseWaitMain(monitor);
        return main != null && main.gameObject.activeSelf;
    }

    private static void ShowIdlePlate(int side, PleaseWaitMonitor monitor)
    {
        var plate = IdlePlates[side];
        if (plate == null || plate.Monitor != monitor)
            plate = IdlePlates[side] = new IdlePlate(monitor);
        plate.Show();
    }

    private static void HideIdlePlates()
    {
        IdlePlates[0]?.Hide();
        IdlePlates[1]?.Hide();
    }

    private static string LocalTracks() =>
        GameManager.MusicTrackNumber + "/" + Singleton<GamePlayManager>.Instance.GetScoreListCount() + "/" + GameManager.GetMaxTrackCount();

    private static bool Touched(int player)
    {
        foreach (var area in Touch) if (InputManager.GetTouchPanelAreaDown(player, area)) return true;
        return false;
    }

    private static MusicSelectProcess Select(ProcessDataContainer box)
    {
        if (box?.processManager == null) return null;
        foreach (var step in GameHandles.ProcessList(box.processManager))
            if (step.State == ProcessManager.ProcessState.Update && step.Process is MusicSelectProcess select)
                return GameHandles.MusicMainSeq.GetValue(select).ToString() == "Update" ? select : null;
        return null;
    }

    private static bool Choosing(MusicSelectProcess select, int player) =>
        IsSelectPage(select, player) && !select.IsInputLocking(player);

    private static bool IsSelectPage(MusicSelectProcess select, int player) =>
        select != null && ((Page[])GameHandles.MusicSubSeq.GetValue(select))[player] is Page.Music or Page.Genre;

    private static bool AtTitle(ProcessDataContainer box, out bool busy)
    {
        var title = GameHandles.ProcessList(box.processManager).Count == 0;
        busy = false;
        foreach (var step in GameHandles.ProcessList(box.processManager))
        {
            if (step.State == ProcessManager.ProcessState.Released) continue;
            switch (step.Process)
            {
                case FadeProcess:
                    busy = true;
                    break;
                case AdvertiseProcess or AdvDemoProcess or AdvertiseCommercialProcess:
                    title = true;
                    break;
            }
        }
        return title;
    }

    private static void Behind(FadeProcess curtain, Action<FadeProcess> what)
    {
        _curtain = curtain;
        _behind = () => what(curtain);
    }

    private static FadeProcess Leave(MusicSelectProcess select, ProcessDataContainer box, ProcessBase next)
    {
        KeepPlace(select);
        if (GameManager.IsFreedomMode) GameManager.PauseFreedomModeTimer(true);
        box.processManager.ClearTimeoutAction();
        box.processManager.IsTimeCounting(false);
        box.processManager.SetVisibleTimers(false);
        SoundManager.PreviewEnd();
        SoundManager.StopBGM(2);
        GameHandles.MusicMainSeq.SetValue(select, Enum.Parse(GameHandles.MusicMainSeq.FieldType, "Release"));
        var curtain = next != null ? new FadeProcess(box, select, next) : new FadeProcess(box, select);
        box.processManager.AddProcess(curtain);
        return curtain;
    }

    internal static void KeepPlace(MusicSelectProcess select)
    {
        if (select == null) return;
        GameManager.SortMusicSetting = (SortMusicID)SongSort.GetValue(select);
        GameManager.SortCategorySetting = select.CategorySortSetting;
        GameManager.PlayStatusSetting = (PlaystatusTabID)PlayStatus.GetValue(select);
        GameManager.CategoryIndex = (int)Category.Invoke(select, null);
        GameManager.MusicIndex = select.CurrentMusicSelect;
        GameManager.ExtraFlag = (int)Extra.GetValue(select);
        GameManager.SelectScoreType = (int)select.ScoreType;
        var song = select.GetCombineMusic(0);
        var id = song?.musicSelectData == null ? 0 : song.GetID(select.ScoreType);
        for (var player = 0; player < 2; player++)
        {
            var user = Singleton<UserDataManager>.Instance.GetUserData(player);
            if (!user.IsEntry) continue;
            user.Extend.SortMusicSetting = GameManager.SortMusicSetting;
            user.Extend.SortCategorySetting = GameManager.SortCategorySetting;
            user.Extend.PlayStatusSetting = GameManager.PlayStatusSetting;
            user.Extend.CategoryIndex = GameManager.CategoryIndex;
            user.Extend.MusicIndex = GameManager.MusicIndex;
            user.Extend.ExtraFlag = GameManager.ExtraFlag;
            user.Extend.SelectScoreType = GameManager.SelectScoreType;
            user.Extend.SelectDifficultyID = GameManager.SelectDifficultyID[player] = (int)select.CurrentDifficulty[player];
            if (id > 3) user.Extend.SelectMusicID = GameManager.SelectMusicID[player] = id;
        }
    }

    private static readonly Dictionary<Offer, Sprite> Faces = new();

    private static void Show(int player, MusicSelectProcess select, Offer offer, bool suppressBottomUi, bool allowClock)
    {
        var monitor = select?.MonitorArray[player];
        var plate = Plates[player];
        if (monitor == null) { plate?.Hide(); return; }
        var freedom = allowClock && GameManager.IsFreedomMode && GameManager.IsFreedomCountDown && GameManager.GetFreedomModeMSec() > 0;
        if (plate == null || plate.Monitor != monitor)
        {
            if (offer == Offer.None && !freedom && !suppressBottomUi) return;
            plate = Plates[player] = new Plate(monitor);
        }
        plate.SetSuppressBottomUi(suppressBottomUi);
        plate.Show(offer, allowClock);
    }

    private static Sprite Face(Offer offer)
    {
        if (Faces.TryGetValue(offer, out var face)) return face;
        using var from = typeof(SideChoice).Assembly.GetManifestResourceStream("side-" + offer.ToString().ToLowerInvariant() + ".png")
            ?? throw new FileNotFoundException(offer.ToString());
        var bytes = new byte[from.Length];
        for (var offset = 0; offset < bytes.Length;)
        {
            var read = from.Read(bytes, offset, bytes.Length - offset);
            if (read <= 0) break;
            offset += read;
        }
        var image = new Texture2D(2, 2, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
        image.LoadImage(bytes);
        image.filterMode = FilterMode.Point;
        face = Sprite.Create(image, new Rect(0, 0, image.width, image.height), new Vector2(0.5f, 0.5f));
        face.hideFlags = HideFlags.HideAndDontSave;
        return Faces[offer] = face;
    }

    private static Font _clockFont;

    private static Font ClockFont()
    {
        if (_clockFont != null) return _clockFont;
        _clockFont = Font.CreateDynamicFontFromOSFont(["Arial", "Segoe UI", "Bahnschrift"], 42);
        _clockFont.hideFlags = HideFlags.HideAndDontSave;
        return _clockFont;
    }

    private sealed class Plate
    {
        private const float AtY = -352f, ClockY = -480f;
        private static readonly Color32 NormalClockColor = new(255, 255, 255, 255);
        private static readonly Color32 OneMinuteClockColor = new(255, 178, 56, 255);
        private static readonly Color32 TenSecondClockColor = new(255, 72, 72, 255);

        internal readonly MusicSelectMonitor Monitor;
        internal readonly Transform MusicChainRoot;
        internal bool SuppressBottomUi { get; private set; }
        private readonly GameObject _root, _clock;
        private readonly Image _face;
        private readonly Text _time;
        private Offer _offer;
        private float _since;
        private int _second = -1;

        internal Plate(MusicSelectMonitor monitor)
        {
            Monitor = monitor;
            MusicChainRoot = (MusicChainListField?.GetValue(monitor) as Component)?.transform;
            var main = monitor.transform.Find("Canvas/Main") ?? throw new MissingMemberException("MusicSelectMonitor Canvas/Main");
            _root = Child(main, "SinmaiDualSide.PlateRoot", Vector2.zero);
            var front = _root.AddComponent<Canvas>();
            front.overrideSorting = true;
            front.sortingLayerID = main.GetComponentInParent<Canvas>().sortingLayerID;
            front.sortingOrder = 32000;
            _face = Child(_root.transform, "Plate", new Vector2(0, AtY)).AddComponent<Image>();
            _face.raycastTarget = false;
            _clock = Child(_root.transform, "Clock", new Vector2(0, ClockY));
            var pill = _clock.AddComponent<Image>();
            pill.color = new Color32(58, 16, 110, 235);
            pill.raycastTarget = false;
            ((RectTransform)_clock.transform).sizeDelta = new Vector2(176, 58);
            var timeGo = Child(_clock.transform, "Time", new Vector2(0, 1f));
            _time = timeGo.AddComponent<Text>();
            _time.font = ClockFont();
            _time.fontSize = 42;
            _time.fontStyle = FontStyle.Bold;
            _time.alignment = TextAnchor.MiddleCenter;
            _time.horizontalOverflow = HorizontalWrapMode.Overflow;
            _time.verticalOverflow = VerticalWrapMode.Overflow;
            _time.raycastTarget = false;
            var outline = timeGo.AddComponent<Outline>();
            outline.effectColor = new Color32(18, 6, 36, 220);
            outline.effectDistance = new Vector2(2f, -2f);
            ((RectTransform)_time.transform).sizeDelta = new Vector2(176, 58);
        }

        private static GameObject Child(Transform parent, string name, Vector2 at)
        {
            var child = new GameObject(name, typeof(RectTransform)) { layer = parent.gameObject.layer };
            var place = (RectTransform)child.transform;
            place.SetParent(parent, false);
            place.anchorMin = place.anchorMax = place.pivot = new Vector2(0.5f, 0.5f);
            place.anchoredPosition = at;
            return child;
        }

        internal void Hide()
        {
            SetSuppressBottomUi(false);
            if (_root) _root.SetActive(false);
        }

        internal void Show(Offer offer, bool allowClock)
        {
            var runs = allowClock && GameManager.IsFreedomMode && GameManager.IsFreedomCountDown;
            var left = runs ? GameManager.GetFreedomModeMSec() : 0;
            var showClock = left > 0;
            var showPlate = offer != Offer.None;
            if (!showPlate && !showClock)
            {
                _offer = Offer.None;
                if (_root) _root.SetActive(false);
                return;
            }

            _root.SetActive(true);
            _face.gameObject.SetActive(showPlate);
            if (showPlate)
            {
                if (_offer != offer)
                {
                    _offer = offer;
                    _since = Time.unscaledTime;
                    _face.sprite = Face(offer);
                    _face.SetNativeSize();
                }
                var grown = Mathf.Clamp01((Time.unscaledTime - _since) / 0.18f);
                _face.transform.localScale = Vector3.one * (0.7f + 0.3f * Mathf.Sin(grown * Mathf.PI * 0.62f) / Mathf.Sin(Mathf.PI * 0.62f));
            }
            else
            {
                _offer = Offer.None;
            }

            _clock.SetActive(showClock);
            if (!showClock) return;
            var totalSec = left * 0.001;
            var second = (int)totalSec;
            if (second == _second) return;
            _second = second;
            _time.text = $"{second / 60}:{second % 60:00}";
            _time.color = totalSec <= 11.0 ? TenSecondClockColor : totalSec <= 60.0 ? OneMinuteClockColor : NormalClockColor;
        }

        internal void SetSuppressBottomUi(bool suppress)
        {
            if (SuppressBottomUi == suppress) return;
            SuppressBottomUi = suppress;
            if (MusicChainRoot == null || CardCopyrightImageField == null) return;
            foreach (var card in MusicChainRoot.GetComponentsInChildren<MusicChainCardObejct>(true))
            {
                if (CardCopyrightImageField.GetValue(card) is not RawImage img) continue;
                var holder = img.transform.parent;
                if (holder == null) continue;
                var want = !suppress && img.texture != null;
                if (holder.gameObject.activeSelf != want) holder.gameObject.SetActive(want);
            }
        }
    }

    private sealed class IdlePlate
    {
        private const float AtY = -352f;
        internal readonly PleaseWaitMonitor Monitor;
        private readonly GameObject _root;
        private readonly Image _face;
        private bool _visible;
        private float _since;

        internal IdlePlate(PleaseWaitMonitor monitor)
        {
            Monitor = monitor;
            var main = GetPleaseWaitMain(monitor) ?? throw new MissingMemberException("PleaseWaitMonitor Main");
            _root = new GameObject("SinmaiDualSide.IdlePlateRoot", typeof(RectTransform)) { layer = main.gameObject.layer };
            var rt = (RectTransform)_root.transform;
            rt.SetParent(main, false);
            rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = Vector2.zero;

            var front = _root.AddComponent<Canvas>();
            front.overrideSorting = true;
            var parentCanvas = main.GetComponentInParent<Canvas>();
            if (parentCanvas != null) front.sortingLayerID = parentCanvas.sortingLayerID;
            front.sortingOrder = 32000;

            var go = new GameObject("Plate", typeof(RectTransform)) { layer = main.gameObject.layer };
            var pt = (RectTransform)go.transform;
            pt.SetParent(_root.transform, false);
            pt.anchorMin = pt.anchorMax = pt.pivot = new Vector2(0.5f, 0.5f);
            pt.anchoredPosition = new Vector2(0, AtY);
            _face = go.AddComponent<Image>();
            _face.raycastTarget = false;
            _face.sprite = Face(Offer.Apart);
            _face.SetNativeSize();
            _root.SetActive(false);
        }

        internal void Hide()
        {
            _visible = false;
            if (_root) _root.SetActive(false);
        }

        internal void Show()
        {
            if (!_root) return;
            if (!_visible)
            {
                _visible = true;
                _since = Time.unscaledTime;
                _root.SetActive(true);
            }
            var grown = Mathf.Clamp01((Time.unscaledTime - _since) / 0.18f);
            _face.transform.localScale = Vector3.one * (0.7f + 0.3f * Mathf.Sin(grown * Mathf.PI * 0.62f) / Mathf.Sin(Mathf.PI * 0.62f));
        }
    }
}