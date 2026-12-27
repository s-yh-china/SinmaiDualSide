# SinmaiDualSide

给 **SDEZ** 加主从双进程（Host + 无 AMDaemon 热备 Sidecar）1P/2P 独立分边：默认正常拼机，在分类页或选歌页随时拆开各打各的（1P 留在 Host、2P 无缝迁移至 Sidecar，物理进程隔离避免 GC/加载相互掉帧），也能在同一局内随时合回拼机；同时解锁双人 FREEDOM 模式。

部分 UI 交互逻辑参考自 [amelauncher (`dual-side`)](https://github.com/TOTO-git-q/amelauncher/tree/dual-side) 的托管层设计，跑在原生 AMDaemon + Segatools + 2160×1920 双屏下。

## 用法

两人照常刷卡登录、选普通模式或 FREEDOM 模式。进入分类页或选歌页后，圆屏底部中间会出现提示牌，触摸 **E5 或 D5**：

| 牌子 | 说明 |
| --- | --- |
| 各玩各的 | 当前是拼机，任意一人按下后拉幕将 2P 无缝移交至 Sidecar 独立游玩 |
| 拼机 | 当前已拆开，两边都在选歌且曲数一致时按下将 2P 合回 Host 同一局 |
| 拼机 等对方 | 对方还在打歌或结算 |
| 拼机 曲数不同 | 两边已打首数不同，本局各自打完 |

拆开后两边选歌、打歌、结算、退回标题互不等待；两边都退回标题后自动合回一台机。段位、活动、教程与店内联机不显示该牌。

## 安装

1. 下载 Release 中的产物或 [自行构建](#自行构建)。
2. 将 `SinmaiDualSide.dll` 放到游戏根目录的 `Mods` 文件夹。
3. 使用 AquaMai 或其他第三方 Mod 时，请先阅读 [外部 Mod 兼容性说明](COMPATIBILITY.md) 关闭会冲突的功能项。

## 给其他 Mod 的显式依赖 API

为保证左右屏视觉、资源与曲目配置一致，Sidecar 默认会同步加载宿主 `Mods/` 与 `Plugins/` 下的全部 Mod，仅自动跳过显式声明了 `[assembly: DualSideSupport(SidecarSupportMode.HostOnly)]` 的程序集。

对于涉及硬件 IO、固定端口、窗口接管或局内自定义状态的 Mod，建议显式引用 `SinmaiDualSide.dll`（`Private=false`）接入强类型 `DualSideApi`：

### 1. 声明依赖与双进程模式

```csharp
using MelonLoader;
using SinmaiDualSide;

[assembly: MelonOptionalDependencies("SinmaiDualSide")]
[assembly: DualSideSupport(SidecarSupportMode.HostAndSidecar)] // 若仅需在 Host 运行则改为 HostOnly
```

### 2. 查询角色、席位归属与对端状态

`DualSideApi` 的角色解析是惰性幂等的，可在任何初始化顺序下安全读取：

```csharp
// 进程角色与拆合状态
DualSideRole role = DualSideApi.Role;          // Host / Sidecar
bool isHost = DualSideApi.IsHost;
bool isSidecar = DualSideApi.IsSidecar;
bool isSplit = DualSideApi.IsSplit;            // 是否处于拆开状态
bool ready = DualSideApi.IsSidecarReady;       // Sidecar 连接与 BootSync 是否就绪

// 席位归属（输入、HID、LED、按侧 Hook 推荐直接用此判断）
// Host：未拆开拥有 0 和 1；拆开后仅拥有 0
// Sidecar：待机时不拥有任何席位；会话激活时仅拥有 1
if (!DualSideApi.OwnsSeat(playerIndex)) return;

// 本端与对端强类型阶段/状态
DualSidePhase local = DualSideApi.GetLocalPhase(playerIndex);
DualSidePeerState peer = DualSideApi.PeerState; // 未拆开或尚无心跳时为 null
DualSidePhase peerPhase = DualSideApi.PeerPhase;
bool peerInSong = DualSideApi.PeerInSong;
```

### 3. 生命周期事件、跨进程状态迁移与自定义消息

```csharp
// 生命周期事件（均在 Unity 主线程触发，单个订阅者异常不影响其他订阅者）
DualSideApi.SidecarReady += () => { /* Sidecar 就绪 */ };
DualSideApi.SplitEntered += () => { /* 进入拆开状态 */ };
DualSideApi.SplitExited += reason => { /* Rejoined / SideEnded / Aborted */ };

// 随 2P 席位在 Part (Host -> Sidecar) 与 Rejoin (Sidecar -> Host) 时自动双向搬运自定义状态
DualSideApi.RegisterSeatState(
    "YourMod.CreditState",
    capture: seat => SerializeMyState(seat),
    restore: (seat, bytes) => RestoreMyState(seat, bytes));

// Host <-> Sidecar 双向自定义异步消息通道（只要已连接即可收发）
DualSideApi.RegisterMessageHandler("YourMod.Sync", bytes => HandleSync(bytes));
DualSideApi.SendToPeer("YourMod.Sync", payloadBytes);
```

更多与 AquaMai 等第三方 Mod 的兼容细节见 [COMPATIBILITY.md](COMPATIBILITY.md)。

## 自行构建

### 前置要求

- .NET SDK 8.0 及以上
- .NET Framework 4.8
- 路边捡的 `Assembly-CSharp.dll`、`Assembly-CSharp-firstpass.dll`、`AMDaemon.NET.dll`

### 依赖

将上述游戏 DLL 放到 `SinmaiDualSide\Libs` 文件夹中。

### 构建

```
dotnet build -c Release
```

构建产物会输出到 `Build/` 目录：

```
Build/SinmaiDualSide.dll
```

## 致谢与素材说明

核心实现与内嵌的四张选歌页按钮牌贴图（`side-apart.png`、`side-together.png`、`side-wait.png`、`side-uneven.png`）来自 [TOTO-git-q/amelauncher](https://github.com/TOTO-git-q/amelauncher/tree/dual-side)（MIT License, Copyright (c) 2026 TOTO-git-q）。