# Mod 适配与 API 说明

面向需要在双进程模式下与 `SinmaiDualSide` 协作的 Mod 开发者。玩家日常使用与 AquaMai 兼容清单见 [COMPATIBILITY.md](COMPATIBILITY.md)。

## 1. Sidecar 的 Mod 加载规则

为保证左右屏资源、曲库与视觉效果一致，Host 启动 2P 副进程（Sidecar）时会同步加载宿主 `Mods/` 与 `Plugins/` 中的全部程序集，**仅跳过显式标注 `[assembly: DualSideSupport(SidecarSupportMode.HostOnly)]` 的 Mod**。

常见 Mod 按场景分为三类：
- **纯资源 / 视觉 / 谱面类**：无需改动，两边同步加载即可。
- **仅主进程生效类**（如单人专用工具、不会在双人拆开后使用的功能）：声明 `HostOnly`，Sidecar 启动时直接跳过，零加载开销。
- **涉及硬件 IO、固定端口、窗口接管或局内状态的 Mod**：按席位与角色隔离，必要时通过 `DualSideApi` 迁移 2P 局内状态。

## 2. 引入依赖与声明方式

在 `.csproj` 中引用 `SinmaiDualSide.dll`（`<Private>false</Private>`，不要打包进目标 DLL）。

### 仅面向 SDEZ 的 Mod

可直接挂程序集特性声明支持模式：

```csharp
using MelonLoader;
using SinmaiDualSide;

[assembly: MelonOptionalDependencies("SinmaiDualSide")]
[assembly: DualSideSupport(SidecarSupportMode.HostAndSidecar)] // 若无需在 Sidecar 加载则改为 HostOnly
```

### 跨版本通用 Mod（同时跑在 SDGB / SDGA / SDEZ）

在没有安装 `SinmaiDualSide.dll` 的环境里，MelonLoader 或反射扫描程序集级特性时若遇到来自缺失程序集的 `DualSideSupportAttribute` 可能触发解析失败。这类 Mod 请：
1. 仅挂 `[assembly: MelonOptionalDependencies("SinmaiDualSide")]`，**不要**挂程序集级 `[assembly: DualSideSupport]`；
2. 将所有对 `DualSideApi` 的直接引用集中到独立嵌套类的 `[MethodImpl(MethodImplOptions.NoInlining)]` 方法中，调用前先检查 `AppDomain.CurrentDomain.GetAssemblies()` 是否已加载 `SinmaiDualSide`：

```csharp
internal static class DualSideBridge
{
    private static int _state; // 0 = unknown, 1 = available, -1 = unavailable

    public static bool IsAvailable
    {
        get
        {
            if (_state != 0) return _state > 0;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (string.Equals(asm.GetName().Name, "SinmaiDualSide", StringComparison.OrdinalIgnoreCase))
                {
                    _state = 1;
                    return true;
                }
            }
            _state = -1;
            return false;
        }
    }

    public static bool IsSidecar => IsAvailable && Impl.IsSidecar;
    public static bool OwnsSeat(int seat) => !IsAvailable || Impl.OwnsSeat(seat);

    private static class Impl
    {
        internal static bool IsSidecar
        {
            [MethodImpl(MethodImplOptions.NoInlining)]
            get => DualSideApi.IsSidecar;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool OwnsSeat(int seat) => DualSideApi.OwnsSeat(seat);
    }
}
```

## 3. 角色、席位归属与对端状态

`DualSideApi` 的进程角色解析是惰性幂等的，可在任意加载顺序（包括早于 `SinmaiDualSide` 初始化时）安全调用：

```csharp
DualSideRole role = DualSideApi.Role;      // Host / Sidecar
bool isHost = DualSideApi.IsHost;
bool isSidecar = DualSideApi.IsSidecar;
bool isSplit = DualSideApi.IsSplit;        // 是否处于拆开状态
bool ready = DualSideApi.IsSidecarReady;   // Sidecar 连接与 BootSync 是否就绪
int primary = DualSideApi.PrimarySeat;     // Host = 0, Sidecar = 1

// 席位归属（硬件输入、灯光、按玩家位记录的逻辑统一按此过滤）
// Host：未拆开拥有 0 和 1；拆开后仅拥有 0
// Sidecar：待机时不拥有任何席位；拆开激活时仅拥有 1
if (!DualSideApi.OwnsSeat(playerIndex)) return;

// 本端与对端阶段/心跳状态
DualSidePhase local = DualSideApi.GetLocalPhase(playerIndex);
DualSidePeerState peer = DualSideApi.PeerState; // 未拆开或尚无心跳时为 null
DualSidePhase peerPhase = DualSideApi.PeerPhase;
bool peerInSong = DualSideApi.PeerInSong;
bool peerChoosing = DualSideApi.PeerChoosingMusic;
```

## 4. 生命周期事件、局内状态迁移与自定义消息

```csharp
// 生命周期事件（均在 Unity 主线程触发，单个回调异常不会中断其他订阅者）
DualSideApi.SidecarReady += () => { /* Sidecar 就绪（BootSync 完成） */ };
DualSideApi.SplitEntered += () => { /* 进入拆开状态 */ };
DualSideApi.SplitExited += reason => { /* Rejoined / SideEnded / Aborted */ };

// 随 2P 席位在拆开 (Host -> Sidecar) 与合回 (Sidecar -> Host) 时自动双向迁移自定义数据
// 建议在 capture 时原子导出并清空本端该席位，在 restore 时写入接收端，保证全系统单一所有权
DualSideApi.RegisterSeatState(
    "YourMod.CreditState",
    capture: seat => ExportAndClearSeat(seat),
    restore: (seat, bytes) => ImportSeat(seat, bytes));

// Host <-> Sidecar 双向异步消息通道（连接就绪后即可收发）
DualSideApi.RegisterMessageHandler("YourMod.Sync", bytes => HandleSync(bytes));
DualSideApi.SendToPeer("YourMod.Sync", payloadBytes);
```

卸载时可调用 `DualSideApi.UnregisterSeatState(key)` 与 `DualSideApi.UnregisterMessageHandler(channel, handler)` 清理注册。

## 5. 常见接入注意事项

1. **硬件输入（按键 / 触屏）与灯光**：
   - Sidecar 内只打开 2P 设备，绝不碰 1P 设备；
   - 按键（`JvsSwitch.Execute`）、触屏（`NewTouchPanel.Start/Execute`）与灯光写入前均按 `DualSideApi.OwnsSeat(playerIndex)` 隔离，未拥有席位时不向硬件写灯光；
   - 拆合归属切换（`SplitEntered` / `SplitExited`）时清空设备输入锁存并触发一次灯光全量刷新；
   - `SinmaiDualSide` 在 Sidecar 内对 `JvsSwitch.Execute`、`NewTouchPanel.Start/Execute` 仅在 `Priority.Last` 做无 AMDaemon 兜底（且检查 `__runOriginal`），普通优先级的外部 HID Mod 可直接接管。
2. **Sidecar 跳过开机流程**：
   - Sidecar 跳过 `PowerOn` / `Startup` / `Advertise` / `Entry`，不会触发标题页或刷卡页的 Hook；依赖开机初始化的全局状态应在 `SidecarReady` 回调或 `RegisterSeatState` 载荷中补齐。
3. **固定端口、窗口与系统热键**：
   - `DualSideApi.IsSidecar` 为真时跳过本地监听端口、窗口分辨率/样式修改、整机级退出/Test/Service 热键及共享配置文件覆写，避免与 Host 冲突。