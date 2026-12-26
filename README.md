# SinmaiDualSide

给 **SDEZ** 加单进程 1P/2P 独立分边：默认正常拼机，在分类页或选歌页随时拆开各打各的，也能再合回同一局；同时解锁双人 FREEDOM 模式。

逻辑移植自 [amelauncher (`dual-side`)](https://github.com/TOTO-git-q/amelauncher/tree/dual-side) 的纯托管运行时部分，去掉了它的自定义启动内核依赖，直接跑在原生 AMDaemon + Segatools + 2160×1920 双屏下。

## 用法

两人照常刷卡登录、选普通模式或 FREEDOM 模式。进入分类页或选歌页后，圆屏底部中间会出现提示牌，触摸 **E5 或 D5**：

| 牌子 | 说明 |
| --- | --- |
| 各玩各的 | 当前是拼机，任意一人按下后拉幕拆成左右两套独立流程 |
| 拼机 | 当前已拆开，两边都在选歌且曲数一致时按下合回同一局 |
| 拼机 等对方 | 对方还在打歌或结算 |
| 拼机 曲数不同 | 两边已打首数不同，本局各自打完 |

拆开后两边选歌、打歌、结算、退回标题互不等待；两边都退回标题后自动合回一台机。段位、活动、教程与店内联机不显示该牌。

## 安装

1. 下载 Release 中的产物或 [自行构建](#自行构建)。
2. 将 `SinmaiDualSide.dll` 放到游戏根目录的 `Mods` 文件夹。

## 给其他 Mod 的按侧隔离约定

`SinmaiDualSide` 启动时会扫描所有已加载程序集里标记了 `PerSideAttribute`（按特性名匹配，不要求引用本 DLL）的静态字段，在每帧切边时自动热交换。其他 Mod 只需自行声明一个同名的内部特性（可选 `public bool Credit;` 属性表示局中拆合时随 2P 席位迁移）并标在按局静态字段上即可接入。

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