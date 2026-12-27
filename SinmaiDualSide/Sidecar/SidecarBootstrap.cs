using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using HarmonyLib;
using IO;
using MAI2.Util;
using MAI2System;
using Main;
using Manager;
using Manager.Achieve;
using Process;
using UnityEngine;
using Util;
using Type = System.Type;

namespace SinmaiDualSide.Sidecar;

// Boots the Sidecar process directly into a hidden, local-data-loaded standby state without PowerOn/Startup checks.
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class SidecarBootstrap
{
    private static readonly FieldInfo ProcessManagerField = AccessTools.Field(typeof(GameMain), "_processManager");
    private static readonly FieldInfo ContainerField = AccessTools.Field(typeof(GameMain), "_container");
    private static readonly FieldInfo IsInitField = AccessTools.Field(typeof(GameMain), "_isInitialize");

    internal static ProcessDataContainer Container { get; private set; }
    internal static bool IsReady { get; private set; }

    internal static void Install(HarmonyLib.Harmony h)
    {
        h.Patch(AccessTools.Method(typeof(GameMainObject), "Awake", Type.EmptyTypes),
            prefix: new HarmonyMethod(typeof(SidecarBootstrap), nameof(BeforeAwake)),
            finalizer: new HarmonyMethod(typeof(SidecarBootstrap), nameof(AfterAwake)));
        h.Patch(AccessTools.Method(typeof(GameMain), nameof(GameMain.LateInitialize), [typeof(MonoBehaviour), typeof(Transform), typeof(Transform)]),
            prefix: new HarmonyMethod(typeof(SidecarBootstrap), nameof(OnLateInitialize)));
        h.Patch(AccessTools.Method(typeof(GameMain), nameof(GameMain.OnApplicationQuit), Type.EmptyTypes),
            prefix: new HarmonyMethod(typeof(SidecarBootstrap), nameof(OnQuit)));
    }

    private static void BeforeAwake()
    {
        Application.runInBackground = true;
        if (!SidecarRole.StartVisible)
        {
            SidecarWindow.ApplyOverlayStyle();
            SidecarWindow.Hide();
        }
        SidecarRole.Log("GameMainObject.Awake enter");
    }

    private static void AfterAwake(Exception __exception)
    {
        if (__exception != null) SidecarRole.Error($"GameMainObject.Awake exception: {__exception}");
    }

    private static void OnQuit() => SidecarSession.Shutdown();

    private static bool OnLateInitialize(GameMain __instance, MonoBehaviour gameMainObject, Transform left, Transform right)
    {
        try
        {
            if (left != null) left.localScale = Vector3.zero;
            Singleton<OptionDataManager>.Instance.CheckStreamingAssets();
            SoundManager.Initialize();
            var pm = (ProcessManager)ProcessManagerField.GetValue(__instance);
            var box = (ProcessDataContainer)ContainerField.GetValue(__instance);
            box.monoBehaviour = gameMainObject;
            box.processManager = pm;
            box.assetManager = new AssetManager(gameMainObject);
            box.LeftMonitor = left;
            box.RightMonitor = right;
            Container = box;
            AssetManager.SetInstance(box.assetManager);

            pm.AddProcess(new SidecarBootProcess(box));
            IsInitField.SetValue(__instance, true);
            SidecarRole.Log($"LateInitialize hijacked -> SidecarBootProcess (left={left?.position} right={right?.position})");
            return false;
        }
        catch (Exception ex)
        {
            SidecarRole.Error($"OnLateInitialize failed: {ex}");
            return true;
        }
    }

    internal static void ConfigureRightHalfCamera(Transform left, Transform right)
    {
        if (left != null) left.localScale = Vector3.zero;
        var cam = Camera.main;
        if (cam == null) return;
        var pos = cam.transform.position;
        var rx = right != null ? right.position.x : 540f;
        cam.transform.position = new Vector3(rx, pos.y, pos.z);
        cam.orthographicSize = Screen.width > 0 && Screen.height > 0
            ? Mathf.Max(960f, 540f * Screen.height / Screen.width)
            : 960f;
        SidecarRole.Log($"Camera aligned: pos={cam.transform.position} ortho={cam.orthographicSize:0.##} aspect={cam.aspect:0.###} screen={Screen.width}x{Screen.height}");
    }

    private sealed class SidecarBootProcess(ProcessDataContainer dataContainer) : ProcessBase(dataContainer)
    {
        private enum BootPhase { InitLocal, WaitData, Standby }

        private BootPhase _phase = BootPhase.InitLocal;
        private readonly Stopwatch _bootSw = Stopwatch.StartNew();
        private float _nextParentCheckAt;

        public override void OnAddProcess() { }
        public override void OnRelease() { }
        public override void OnLateUpdate() { }
        public override void OnStart() { }

        public override void OnUpdate()
        {
            CheckHostAlive();
            switch (_phase)
            {
                case BootPhase.InitLocal:
                    InitLocalSystems();
                    _phase = BootPhase.WaitData;
                    break;
                case BootPhase.WaitData:
                    if (!Singleton<DataManager>.Instance.IsLoaded()) return;
                    if (!container.assetManager.IsDone()) return;
                    if (Singleton<SlideManager>.Instance.IsActiveThread()) return;
                    FinishBoot();
                    _phase = BootPhase.Standby;
                    break;
                case BootPhase.Standby:
                    SidecarSession.Tick();
                    break;
            }
        }

        private void InitLocalSystems()
        {
            GameManager.StreamingAssetsPath = Application.streamingAssetsPath;
            container.assetManager.Initialize();
            Singleton<SlideManager>.Instance.Initialize(Application.streamingAssetsPath + "/Table/slide/");
            GameNoteImageContainer.Initialize();
            GameParticleContainer.Initialize();
            GameNotePrefabContainer.Initialize();
            InputManager.Initialize();
            Singleton<SystemConfig>.Instance.initializeAfterAMDaemonReady();

            var initParam = new MechaManager.InitParam();
            for (var i = 0; i < 2; i++)
            {
                initParam.LedParam[i].ComName = string.Empty;
                initParam.LedParam[i].Dummy = true;
                initParam.LedParam[i].index = i;
            }
            MechaManager.Initialize(initParam);

            var generic = new GenericProcess(container);
            container.processManager.AddProcess(generic, 51);
            container.processManager.SetMessageManager(generic);

            Singleton<DataManager>.Instance.Load();
        }

        private void FinishBoot()
        {
            Singleton<CollectionAchieve>.Instance.Configure();
            Singleton<MapMaster>.Instance.Initialize();
            TimeManager.MarkGameStartTime();
            Singleton<EventManager>.Instance.UpdateEvent();
            Singleton<CollectionAchieve>.Instance.Initialize();
            Singleton<SpecialEffectManager>.Instance.Initialize();
            Singleton<MusicRankingManager>.Instance.Initialize();
            Singleton<DataManager>.Instance.LoadDLMusicScore();
            Singleton<FestaManager>.Instance.Initalize();
            GameManager.Initialize();
            GameManager.IsInitializeEnd = true;
            GameManager.IsGameProcMode = true;

            ConfigureRightHalfCamera(container.LeftMonitor, container.RightMonitor);
            IsReady = true;

            var musicCount = Singleton<DataManager>.Instance.GetMusics().Count;
            SidecarRole.Log($"READY in {_bootSw.ElapsedMilliseconds}ms (musics={musicCount})");
            SidecarSession.StartLink(container);
        }

        private void CheckHostAlive()
        {
            if (SidecarRole.HostPid <= 0 || Time.unscaledTime < _nextParentCheckAt) return;
            _nextParentCheckAt = Time.unscaledTime + 1.0f;
            try
            {
                using var p = System.Diagnostics.Process.GetProcessById(SidecarRole.HostPid);
                if (!p.HasExited) return;
            }
            catch { /* process already gone */ }

            SidecarRole.Log($"Host pid={SidecarRole.HostPid} exited; shutting down Sidecar");
            Application.Quit();
        }
    }
}