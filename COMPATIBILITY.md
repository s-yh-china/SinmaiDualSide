# 外部 Mod 兼容性说明

`SinmaiDualSide` 采用**主从双进程架构**（Host 主进程负责拼机与 1P，无 AMDaemon 的 Sidecar 副进程负责独立 2P）。为保证 1P 与 2P 画面、曲目、封面/PV、字体与功能配置左右同步，**Sidecar 默认加载宿主 `Mods/` 与 `Plugins/` 下的全部 Mod**，仅跳过显式声明 `[assembly: DualSideSupport(SidecarSupportMode.HostOnly)]` 的 Mod。

由于双进程会共享同一台机器的音频设备、窗口桌面、本地端口及 USB/串口硬件，部分未适配双进程的 Mod 功能可能会产生冲突。本文档列出整体支持策略、第三方 Mod（重点为 **AquaMai**）的逐项兼容性清单，以及可修改源码 Mod 的接入建议。

---

## 一、Mod 总体支持情况

| 类别 / Mod | 当前支持状态 | 说明 |
| --- | --- | --- |
| 视觉、字体、封面/PV、谱面、曲目全解类 Mod | 🟢 默认同步可用 | 两进程同时加载即可天然保持 1P/2P 表现一致 |
| **AquaMai**（以 `v1.9.45` 为审计基线） | 🟡 部分功能冲突 | 大多数核心修复/资源/UI 功能正常；涉及独占硬件、端口、单人模式、屏幕重构、进程优先级/强杀的功能**必须关闭**（见下文明细） |
| **MaiMaiCoreMod-V**（及其他自有源码 Mod） | 🔵 需显式接入 `DualSideApi` | 通过 `[assembly: DualSideSupport(...)]` 与 `DualSideApi` 隔离 Maimoller HID 1P/2P 归属、跳过 Sidecar 端固定端口（如 `42910`）与改窗逻辑 |
| **ReplayMod**（录制/回放类 Mod） | 🔵 需显式接入 `DualSideApi` | 需按 `DualSideApi.OwnsSeat(playerIndex)` 分侧录制，避免跨进程状态混写或文件写锁冲突 |

---

## 二、AquaMai 功能兼容性清单

以下结论基于对 `AquaMai`（`v1.9.45`）模块源码的逐项核查。

### 1. 一定会出问题 / 必须关闭的功能

| `AquaMai.toml` 配置节 | 冲突机理 | 表现与处理 |
| --- | --- | --- |
| `[GameSystem.SinglePlayer]` | 在 `GameMain.LateInitialize` 将相机左移 `-540` 并隐藏 `RightMonitor`（`localScale = 0`），`autoSkip` 还会直接跳过 `WaitPartner` | 破坏双人模式与 Sidecar 右半屏坐标；**必须关闭** |
| `[GameSystem.MaimollerIO]` | Host 与 Sidecar 两进程同时打开 1P/2P 两块 Maimoller HID/WinUSB 设备并读写 LED，无 `OwnsSeat` 隔离 | 句柄抢占、输入双倍触发或串边、灯光互相覆盖；**必须关闭**（应改用接入 `DualSideApi` 的独立 IO Mod） |
| `[GameSystem.AdxHidInput]` | 两进程同时抢占同一 ADX/NPRO HID 设备，且都尝试创建单实例命名管道 `AquaMai.AdxHidInput` | Sidecar 管道报错、HID 与 LED 双进程冲突；**有 ADX/NPRO 硬件时必须关闭** |
| `[GameSystem.PdxTouch]` | `ExclusiveTouchHost` 以独占模式打开 `path1p`/`path2p` 触摸设备 | Sidecar 无法获取 2P 独占触摸句柄并陷入 1 秒重连循环；**必须关闭** |
| `[GameSystem.LightBoardPort]` / `[GameSystem.OldCabLightBoardSupport]` / `[GameSystem.TouchPanelPort]` / `[GameSystem.TouchPanelBaudRate]` / `[Fix.LedBoardReconnect]` | Windows 串口（COM 口）为操作系统独占资源，无法被两个进程同时打开 | Sidecar 串口打开失败或反复重连刷错；**串口直连硬件无法直接跨进程共享** |
| `[GameSystem.VirtualCoin]` | 两进程同时用 `HttpListener` 监听同一 `Port`（默认 `7654`），且虚拟币数存在各自进程内存中不会跨进程回写 | Sidecar 端 HTTP 端口冲突报错、2P 侧虚拟投币不同步；**建议关闭** |
| `[Utils.ScreenPositionAdjust]` | 接管主相机并改用内部全双屏 `RenderTexture` 重新裁剪渲染，且会回写配置 | 彻底破坏 Sidecar `9:16` 右半屏投影与窗口精准叠加，并引入额外渲染开销；**必须关闭** |
| `[Utils.InstantQuit]` | 拦截 `Application.Quit()` 并直接 `Process.Kill()` 强杀进程，跳过 `GameMain.OnApplicationQuit()` | Host 退出时跳过向 Sidecar 发送 `Shutdown` 与正常收尾；**必须关闭** |
| `[Utils.AntiLag]` | 在 `Awake` 将进程优先级强设为 `High`，并每 10 秒通过 `keybd_event(VK_CONTROL)` 注入全局 `Ctrl` 按键 | 直接破坏 `SinmaiDualSide` 的动态进程优先级调度（打歌 `High` / 非打歌对端 `BelowNormal`），导致非打歌端抢占打歌端 CPU；**必须关闭** |
| `[GameSystem.Window]` 中的 `Orientation != 0`（屏幕旋转） | 旋转主相机并接管 `ScreenClipSetter` 裁切逻辑 | 与 Sidecar 的右半屏叠加布局与裁切修复直接冲突；**必须保持不旋转**（注：未旋转的普通窗口化下，`SinmaiDualSide` 已在 Sidecar 侧拦截 `Screen.SetResolution` 与全屏切换作为兜底） |
| `[GameSystem.Sound]` 中的 `EnableExclusive = true` | WASAPI 独占模式仅允许单一进程占用音频端点 | 第二进程将无声或音频初始化失败；`SinmaiDualSide` 已在底层 Hook `CriAtomUserExtension.SetAudioClientShareMode` 强制降为 `Shared` 兜底，但**仍建议配置保持 `EnableExclusive = false`** |
| `[GameSystem.CustomCameraId]` | Sidecar 主动禁用 `WebCamManager` 以防止 3102 摄像头冲突 | 在 Sidecar 侧不生效；Host 拆开后也会暂停拍照摄像头 |

### 2. 存在隐患 / 需谨慎使用的功能

| `AquaMai.toml` 配置节 | 潜在问题 | 建议 |
| --- | --- | --- |
| `[UX.ImmediateSave]` | 每次单曲结束直接上传成绩并跳过标准 `StateULUserAime` 曲目上传；拆开期间 Sidecar 独立上传与 Rejoin 合回的交互未经真卡压测 | 真卡实机验证前**建议关闭** |
| `[UX.PracticeMode]` | 变速、区间复读状态与快捷键监听保存在各自进程内，不随 Part/Rejoin 迁移，且全局按键可能误触或无焦点失效 | 拆开期间谨慎使用 |
| `[Utils.FreedomTimer]` | 初始时长与 `InfinityTime` 两边同步生效，但**热键加时**只修改命中的单个进程，拆开后两边时间不同步 | 仅修改初始时长/无限时间安全，慎用热键加时 |
| `[Fancy.Triggers]` | 挂在 `AdvertiseProcess` / `EntryProcess` / `MusicSelectProcess` 启动事件；拆开进入 Sidecar 选歌页会再次触发 `ExecOnEntry`，2P 退标题会再次触发 `ExecOnIdle` | 若配置了有副作用的外部脚本，建议关闭 |
| `[GameSystem.SoundRouting]` | 修改 8Ch 音频矩阵；若将 1P 与 2P 声道交叉混音到同一输出，会破坏左右声道隔离 | 切勿把 1P/2P 交叉路由到同一声道 |
| `[Tweaks.LockFrameRate]` | 启动时写死 `targetFrameRate` 并关闭 VSync；Sidecar 待机/激活时会动态切换 `targetFrameRate`（`10` / `-1`） | 除非确有必要，建议关闭并交由显示器刷新率控制 |
| `[UX.JudgeAccuracyInfo]` | 若开启落盘日志，两进程并发写入同一路径存在文件锁竞争风险；单局累计数据不随 Rejoin 迁移 | 注意关闭落盘或仅作局内参考 |
| `[GameSystem.KeyMap]` / `[GameSystem.ExteraMouseInput]` / `[UX.OneKeyRetrySkip]` / `[UX.QuickEndPlay]` / `[UX.OneKeyEntryEnd]` / `[Tweaks.TimeSaving.ExitToSave]` | 纯键鼠输入未按 `DualSideApi.OwnsSeat` 隔离；拆开时 Sidecar 无焦点窗收不到前景键盘输入 | 实机使用 HID 触摸/按钮时不受影响；桌面调试用键鼠时注意焦点所在窗口 |
| `[Fancy.RandomBgm]` | AquaMai 自身已声明不支持 2P 模式 | 保持关闭 |
| `[Enhancement.ServerResources]` | 两进程启动时可能并发下载写入同一本地缓存目录 | 极低概率写锁冲突，异常时重进即可 |

### 3. 已知兼容良好 / 可正常开启的功能

以下模块在双进程下可安全同时运行，确保 1P/2P 体验一致：
- **底层修复与联网**：`[Fix.*]`（`Common`、`DisableReboot`、`FixCheckAuth`、`FixLevelDisplay`、`FixLongMusicRestart`、`FixSlideAutoPlay`、`FixMissingCharaCrash`、`FixMissingDifficultyCrash`、`SanitizeUserData`）、`[GameSystem.OptionLoadFix]`、`[GameSystem.RemoveEncryption]`、`[Tweaks.IgnoreAimeServerError]`、`[Tweaks.SkipUserVersionCheck]`、`[Tweaks.TimeSaving.*]`（跳过警告、延迟、活动页、告别页等）。
- **资源、内容与界面**：`[GameSystem.Assets.*]`（`Fonts`、`IgnoreLoadFailedAssetBundle`、`LoadAssetBundleWithoutManifest`、`LoadLocalImages`、`MovieLoader`）、`[GameSystem.Unlock]`、`[GameSystem.SongConstantSort]`、`[GameSettings.JudgeAdjust]`、`[GameSettings.TouchSensitivity]`、`[UX.JudgeDisplayPro]`、`[UX.SelectionDetail]`、`[UX.DontRuinMyAccount]`，以及绝大多数 `[Fancy.*]` 视觉/谱面美化模块。

---

## 三、原生 IO4 / Segatools 输入兜底说明

`SinmaiDualSide` 内置了 64 字节共享内存输入桥（`SidecarInputBridge`）：拆开后 Host 会自动把经由 `amdaemon` / Segatools 采集到的 2P 原生 IO4 按钮与触摸位图实时转发给 Sidecar，并与 Sidecar 侧独立直连 HID 输入按位或合并（零冲突）。

> [!NOTE]
> 该转发仅用于桌面 sgt 键盘调试或无独立 2P HID 时的兜底兼容。由于原生 `AMDaemon.Core.Execute()` 运行在 Host 主线程，1P 切歌/GC 卡顿时转发给 2P 的原生 IO4 输入会受 Host 帧率波动影响；**真机追求 0 延迟与跨边零干扰，仍应使用按 `DualSideApi.OwnsSeat` 直连 2P 硬件的独立 IO（如适配后的 Maimoller HID）**。

---

## 四、可自改源码 Mod 的适配要点（如 `MaiMaiCoreMod-V`）

对拥有源码的 Mod，推荐直接引用 `SinmaiDualSide.dll`（`Private=false`），配合 `[assembly: MelonOptionalDependencies("SinmaiDualSide")]` 与 `[assembly: DualSideSupport(...)]`：

1. **硬件输入与 LED（如 Maimoller HID）**：在读取/写入各侧设备时按 `DualSideApi.OwnsSeat(playerIndex)` 归属过滤（未拆开时 Host 拥有 0 和 1、Sidecar 待机不拥有任何席位；拆开后 Host 仅拥有 0、Sidecar 仅拥有 1），并在 `SplitEntered` / `SplitExited` 事件中刷新设备归属。
2. **固定端口与全局服务（如 LauncherIPC `42910`）**：在 `DualSideApi.IsSidecar` 时跳过启动监听，避免端口冲突。
3. **窗口与全屏接管（如 `WindowMode`）**：在 `DualSideApi.IsSidecar` 时跳过改窗，交由 `SinmaiDualSide` 管理右半屏叠加窗。
4. **纯 Host 端插件/Mod**：若完全不需要在 Sidecar 中运行，直接标注 `[assembly: DualSideSupport(SidecarSupportMode.HostOnly)]`，Host 启动 Sidecar 时会自动跳过该程序集。
5. **跨进程 2P 局内自定义状态**：使用 `DualSideApi.RegisterSeatState(key, capture, restore)`，拆开与合回时会自动随 `SeatPayload` 双向迁移。