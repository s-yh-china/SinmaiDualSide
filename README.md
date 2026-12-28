# SinmaiDualSide

给 **SDEZ** 增加 1P / 2P 独立分边：默认正常拼机，在分类页或选歌页随时拆开各打各的（互不等待、互不掉帧），也能在同一局内随时合回拼机；同时解锁双人 FREEDOM 模式。

> 运行在原生 AMDaemon + Segatools + 2160×1920 双屏下。拆开时会在后台用独立副进程运行 2P，请先阅读 [兼容性说明](COMPATIBILITY.md)。

## 用法

两人照常刷卡登录、选普通模式或 FREEDOM 模式。进入分类页或选歌页后，圆屏底部中间会出现提示牌，触摸 **E5 或 D5**：

| 牌子 | 说明 |
| --- | --- |
| 各玩各的 | 拆开，1P 与 2P 各自独立选歌、打歌、结算 |
| 拼机 | 两边都在选歌，且模式与已打曲数一致，按下后合回同一局 |
| 拼机 等对方 | 对方还在打歌或结算 |
| 拼机 曲数不同 | 两边已打曲数或模式不同，本局各自打完 |

单人游玩时，空闲屏底部也会显示「各玩各的」（1P 单刷时右屏随时可用，2P 单刷时在选歌或分类页左屏可用），按下即可让空闲侧进入标题页独立登录。拆开后任意一边先结束都能在标题页独立重新登录；两边都退回标题后会自动合回一台机。段位、活动、教程与店内联机不显示该牌。

## 安装

1. 下载 Release 中的产物或 [自行构建](#自行构建)。
2. 将 `SinmaiDualSide.dll` 复制到游戏根目录的 `Mods` 文件夹。
3. 使用 Maimoller 手台时，可同时放入附带的 `SinmaiDualSide.MaimollerIO.dll`（并关闭 AquaMai 的 `[GameSystem.MaimollerIO]`、移除 `ADXHIDIOMod.dll`）。
4. 使用 AquaMai 等第三方 Mod 时，按 [兼容性说明](COMPATIBILITY.md) 关闭会冲突的功能。

> 其他 Mod 如需适配双进程，见 [Mod 适配与 API 说明](MOD_API.md)。

## 自行构建

### 前置要求

- .NET SDK 8.0 及以上
- .NET Framework 4.8
- 路边捡的游戏与 MelonLoader 依赖 DLL

### 依赖

将所需 DLL 放入 `SinmaiDualSide\Libs` 文件夹中。

### 构建

```bash
dotnet build -c Release -p:Platform=x64
```

构建产物会输出到 `Build/` 目录：

```text
Build/SinmaiDualSide.dll
Build/SinmaiDualSide.MaimollerIO.dll
```

## 致谢与许可

- 本项目主体源码以 **MIT License** 开源，独立伴生子项目 `SinmaiDualSide.MaimollerIO` 源自 [AquaMai](https://github.com/MewoLab/AquaMai) 并以 **Apache-2.0** 开源，具体适用范围见 [LICENSE](LICENSE)、[LICENSE-SCOPE](LICENSE-SCOPE) 及 `SinmaiDualSide.MaimollerIO/` 下的许可文件。
- 选歌页交互思路与四张按钮牌贴图（`side-apart.png`、`side-together.png`、`side-wait.png`、`side-uneven.png`）来自 [TOTO-git-q/amelauncher](https://github.com/TOTO-git-q/amelauncher/tree/dual-side)（MIT License, Copyright (c) 2026 TOTO-git-q）。