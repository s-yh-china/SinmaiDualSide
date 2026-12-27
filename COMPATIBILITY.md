# Mod 兼容性说明

为了保证 1P 和 2P 拆开后曲库、封面、PV、字体和游戏体验完全一致，**2P 副进程默认会同时加载 `Mods/` 和 `Plugins/` 里的所有 Mod**（只有明确声明自己“只在主进程运行”的 Mod 会被自动跳过）。

绝大多数改画面、改字体、读封面/PV、全解曲目的 Mod 两边一起跑完全没问题；会打架的主要是那些**抢硬件、抢端口、改窗口、抢全屏、改进程优先级**的功能。

下面以最常用的 **AquaMai** 为例，列出具体哪些功能不能开、哪些要小心、哪些可以放心开。

---

## AquaMai 功能兼容清单

> 以 `AquaMai v1.9.45` 为准，配置项名称对应 `AquaMai.toml`。

### 1. 不能开 / 一定会出问题的功能

这些功能开启后会直接和双进程冲突，请务必关闭：

- **单人模式 `[GameSystem.SinglePlayer]`**：会把画面强行切回单人 1P、隐藏 2P，和本 Mod 目标完全冲突。
- **Maimoller IO `[GameSystem.MaimollerIO]`**：两个进程会同时抢占 1P 和 2P 两块板子，导致按键乱触发、灯效互相覆盖甚至连接失败。使用 Maimoller 手台时，请关闭本项并删除 `ADXHIDIOMod.dll`，改用 Release 附带的独立伴生 Mod `SinmaiDualSide.MaimollerIO.dll`（或其他已适配席位隔离的 IO 方案）。
- **ADX / NPRO HID `[GameSystem.AdxHidInput]`**：两个进程会抢占同一块 HID 设备和内部通信管道，有该硬件时必须关闭。
- **PDX / FL 独占触摸 `[GameSystem.PdxTouch]`**：独占触摸只能被一个进程打开，2P 进程永远拿不到触摸句柄，会一直报错重连。
- **串口直连触摸 / 灯板**（`[GameSystem.LightBoardPort]`、`[GameSystem.OldCabLightBoardSupport]`、`[GameSystem.TouchPanelPort]`、`[GameSystem.TouchPanelBaudRate]`、`[Fix.LedBoardReconnect]`）：Windows 的 COM 串口只能被一个程序打开，无法由两个进程同时直连。
- **虚拟投币 `[GameSystem.VirtualCoin]`**：两个进程会抢占同一个 HTTP 端口（默认 `7654`），而且两边币数各自记各自的，不会同步。
- **屏幕位置调整 `[Utils.ScreenPositionAdjust]`**：会接管整个双屏画面重新裁切渲染，直接把 2P 的半屏对齐窗口搞乱，还会拖慢性能。
- **屏幕旋转 `[GameSystem.Window]` 里的 `Orientation`**：开启旋转后会破坏 2P 窗口的画面对齐和裁切，请保持不旋转（`0`）。
- **狂暴引擎 `[Utils.AntiLag]`**：会强行把两个进程都拉到高优先级，还会每 10 秒模拟按一次全局 `Ctrl` 键。这会破坏本 Mod “打歌这边优先、没打歌那边让路”的调度机制，导致没打歌的一边反过来抢 CPU。
- **瞬间退出 `[Utils.InstantQuit]`**：会直接强杀游戏进程，导致退出时来不及通知 2P 副进程正常关闭和保存设置。
- **练习模式 `[UX.PracticeMode]`**：这个功能是按单人 1P 写死的：
  - 呼出面板固定画在 1P 位置，2P 窗口里会画偏甚至看不见；
  - 默认用键盘快捷键呼出，2P 无焦点窗口收不到前景键盘输入；
  - 触摸暂停/调速不区分 1P/2P，拼机时一个人点会影响整局；
  - 选歌页调曲速是全局共用的，拆开/合回时不会同步。

### 2. 建议关闭或调整的功能

- **音频独占 `[GameSystem.Sound]` 里的 `EnableExclusive`**：独占音频只能给一个进程发声，请改成 `EnableExclusive = false`（就算忘记关，本 Mod 也会在底层自动改成共享模式兜底，不会没声音，但建议配置和实际保持一致；`Enable8Channel = true` 8 声道配置本身会完整保留）。
- **窗口化 `[GameSystem.Window]`**：虽然本 Mod 会拦住 2P 进程里的分辨率修改，但 AquaMai 的窗口模块会在启动 2 秒后补一次窗口样式，可能导致后台待机的 2P 窗口在第 2 秒闪一下。如果已经通过启动参数 `-popupwindow` 或其他支持双进程的窗口工具管理窗口，建议关掉这一项。
- **打一首存一首 `[UX.ImmediateSave]`**：会把上传成绩的时机提前到每首歌结束，拆开期间和合回时的交互未经真卡实测，稳妥起见建议关闭。
- **自定义摄像头 `[GameSystem.CustomCameraId]`**：为避免双进程抢摄像头报 3102 错，拆开后以及 2P 进程内会禁用拍照摄像头，该项在 2P 侧不生效。

### 3. 要注意用法的功能

- **自由模式改时间 `[Utils.FreedomTimer]`**：只改初始时间（比如改成 900 秒）或开无限时间是完全正常的；但如果用热键临时加时间，只会加到当前按中的那一边，不会两边一起加。
- **事件触发器 `[Fancy.Triggers]`**：拆开进 2P 选歌页时会再次触发“进游戏命令”，2P 打完退回标题时会再次触发“待机命令”。如果绑了会改亮度、切音频之类有副作用的脚本，建议关掉。
- **8 声道音频路由 `[GameSystem.SoundRouting]`**：只调音量没问题，但**不要把 1P 和 2P 的声音混到同一个声道里**，否则左右两边声音会串在一起。
- **强制锁帧 `[Tweaks.LockFrameRate]`**：会关掉垂直同步并强改帧率上限，非必要建议关闭，交给显示器刷新率即可。
- **判定详情统计 `[UX.JudgeAccuracyInfo]`**：拆开和合回时单局内的统计不会跟着跨进程迁移；如果开了写日志文件，两个进程同时写同一个文件可能撞车。
- **键鼠输入和快捷键类**（`[GameSystem.KeyMap]`、`[GameSystem.ExteraMouseInput]`、`[UX.OneKeyRetrySkip]`、`[UX.QuickEndPlay]`、`[UX.OneKeyEntryEnd]`、`[Tweaks.TimeSaving.ExitToSave]`）：真机用手台 HID 不受影响；在电脑桌面用键盘测试时，2P 窗口默认不抢焦点，所以键盘只对当前点中的那个窗口生效。
- **随机 BGM `[Fancy.RandomBgm]`**：AquaMai 本身就写明了不支持 2P。

### 4. 可以放心开的功能

以下功能实测或核对下来都能两边同步正常运行：

- **各类基础修复和省时间项**：所有 `[Fix.*]` 修复、Opt 加载修复、去加密、忽略 Aime/版本检查、跳过启动警告/延迟/活动页/告别页等。
- **画面、资源和曲库同步**：自定义字体、本地封面/PV、`.ab` 容错与无 Manifest 加载、全解曲目/活动、定数排序、判定偏移、触摸灵敏度、判定显示增强、大部分 `[Fancy.*]` 视觉与谱面美化功能。

---

## 关于原生 IO4 / Segatools 输入

本 Mod 内置了极轻量的跨进程输入转发：拆开后，主进程收到的 2P 原生 IO4 按钮和触摸会自动转一份给 2P 进程，用来在电脑桌面拿键盘/sgt 测试拆合流程没问题，也不会和独立 HID 手台冲突。

但要注意：**这只是兜底方案，不推荐真机打歌依赖**。因为原生 IO4 输入必须先经过主进程再转给 2P，一旦 1P 那边切歌或结算卡顿，转发给 2P 的原生按键也会跟着卡住。真机要做到完全 0 掉帧、0 延迟、互不干扰，还是需要 1P/2P 各自直连独立手台硬件（由接入了本 Mod API 的 IO Mod 按席位接管）。

---

## 给其他 Mod 作者的适配建议

如果你的 Mod 涉及以下几类行为，建议引用 `SinmaiDualSide.dll`（设为可选依赖）并调用 `DualSideApi` 做一下区分（具体写法见 [MOD_API.md](MOD_API.md)）：

1. **硬件输入与灯光**：读写 1P/2P 设备前先查 `DualSideApi.OwnsSeat(playerIndex)`，只读写当前进程负责的那一侧；2P 副进程只打开 2P 设备，不要去碰 1P。
2. **本地端口、外部联动、全局快捷键**：在 `DualSideApi.IsSidecar` 为真时跳过监听固定端口、外部工具联动或整机级退出热键，避免和主进程撞车。
3. **改分辨率 / 切全屏 / 改窗口样式**：在 `DualSideApi.IsSidecar` 为真时跳过，把 2P 窗口交给本 Mod 自己对齐。
4. **完全不需要在 2P 副进程运行的功能**：在程序集上标一行 `[assembly: DualSideSupport(SidecarSupportMode.HostOnly)]`，2P 启动时就会自动跳过它。
5. **需要跟着 2P 一起拆开、合回的自定义局内数据**：用 `DualSideApi.RegisterSeatState` 注册打包与还原回调即可。