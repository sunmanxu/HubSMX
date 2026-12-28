# HubSMX

<p align="center">
  <img src="src/HubSMX/Assets/hubsmx.png" width="112" alt="HubSMX Logo">
</p>

<p align="center">
  Windows 桌面控制中枢：硬件监控、风扇调速、任务栏信息条、全屏悬浮数据看板、DDC/CI 屏幕亮度与外设电量，一个常驻托盘的小工具全部搞定。
</p>

<p align="center">
  <a href="https://github.com/sunmanxu/HubSMX/releases/latest">下载最新版</a> ·
  <a href="docs/使用说明.md">完整使用说明</a>
</p>

## 界面预览

### 主面板

<p align="center">
  <img src="docs/screenshots/main-panel.png" width="420" alt="HubSMX 主面板">
</p>

CPU / GPU 双卡片、屏幕亮度、多指标趋势图、内嵌式风扇曲线编辑器和外设电量列表都在一个深色圆角面板里。

### 顶部悬浮看板

<p align="center">
  <img src="docs/screenshots/dashboard.png" width="580" alt="HubSMX 顶部悬浮看板">
</p>

固定在屏幕顶部居中的双行紧凑看板：左侧 `FPS / 1% low`，右侧 `CPU / GPU` 温度、功率、频率，以及内存、显存、磁盘读写和网络上下行。适合全屏看视频或玩游戏时一眼扫完关键数据。

### 任务栏信息条

<p align="center">
  <img src="docs/screenshots/taskbar-strip.png" width="760" alt="HubSMX 任务栏信息条">
</p>

真正嵌入 Windows 任务栏空白段的两行硬件信息条：CPU/GPU 温度、功率、利用率、电压，内存/显存，磁盘读写，网络上下行，以及 CPU+GPU 总功率走势缩略图。启用后替代 LiteMonitor 的数值条。

### 设置页

<p align="center">
  <img src="docs/screenshots/settings.png" width="420" alt="HubSMX 设置页">
</p>

## 核心功能

### 硬件监控

- CPU / GPU 温度、热点、负载、功耗、核心频率与显卡频率、CPU 电压。
- 内存占用（GB / %）、显存占用、网络上下行、磁盘读写速率。
- 主板、CPU 座、VRM、PCH、内存、SSD 温度。
- 主面板「近 10 分钟走势」可切换温度 / 功率 / 网络 / 磁盘 / 内存五种指标，双曲线自动刻度。

### 风扇控制

- 支持主板 SuperIO 风扇接口与显卡风扇：自动、手动、曲线三种模式。
- 曲线编辑器内嵌在主面板卡片中，支持加点、拖点、精确输入，以及迟滞、响应、步进、起转、停转、最低占空比、回避共振区间等高级调校。
- 一键预设：静音 / 均衡 / 性能 / 全速，以及「全速 15 分钟」临时 Boost，到点自动恢复原配置。
- 高温保护：超过设定阈值自动全速并提醒，温度回落自动恢复。
- 主板 SuperIO 控制依赖 PawnIO 驱动（LibreHardwareMonitorLib），程序需要管理员权限运行。

### 顶部悬浮数据看板

- 固定在屏幕顶部居中，贴顶显示、宽度固定，不会随数值长短左右跳动。
- 两行布局：`FPS / 1% low` 独立成列，CPU/GPU 温度、功率、频率对齐显示；内存与显存、磁盘读写、网络上下行按列排布。
- FPS 与 1% low 通过 PresentMon 读取系统帧呈现事件，仅在开启看板时启动采集，不向游戏进程注入代码。
- 可在设置页独立开关，不影响主面板和任务栏信息条。

### 任务栏信息条

- 使用 `SetParent` 将自绘信息条挂入任务栏成为子窗口，由任务栏自身合成，不会被前台窗口盖住。
- 固定宽度、两行排版：CPU / GPU 状态、内存 / 显存、磁盘读写、网络上下行、C+G 功率曲线；空间不足时自动切换紧凑模式或隐藏。
- 可在设置页逐项开关显示内容；鼠标悬停展开主面板，点击激活。
- 前台全屏应用时自动隐藏并拒绝悬停展开，避免游戏或全屏视频被打扰。

### 屏幕亮度调节

- 通过 dxva2 DDC/CI 直接读写显示器背光亮度（0–100%），可替代 Twinkle Tray。
- 支持多显示器切换，记住上次使用的显示器；面板打开期间自动回读硬件亮度，跟随其它程序的亮度调整。
- 写入失败时自动重新枚举显示器并重试。

### 外设卡片

- 自动识别键盘、鼠标、麦克风、耳机、扬声器等常见外设，并显示电量或供电状态。
- 针对不同品牌使用对应电量路径：雷蛇 HID 原始等级换算、罗技 HID++ 电量、Windows 蓝牙与 PnP 电池节点等；未知或无法读取电量的设备会明确显示状态，不伪造数值。
- 支持在卡片行尾编辑外设的显示名称、设备类型和连接方式，也可恢复自动识别结果。
- 设置页提供「显示外设卡片」开关，不需要时可整体隐藏。

### 界面与更新

- 深色圆角沉浸式窗口，自绘标题栏提供置顶、最小化、最大化、关闭；设置页沿用同一套窗口外观。
- 点击主页面或设置页左上角的 Logo / 软件名可直接跳转到 GitHub 仓库。
- 设置页「软件更新」卡片显示 GitHub 下载次数，支持检查更新并在启动时自动检查新版本。
- 支持拖动底部边缘拉高窗口并记住高度。

### 命令行接口

```powershell
HubSMX.exe --panel
HubSMX.exe --status
HubSMX.exe --preset=quiet|balanced|performance|full|auto
HubSMX.exe --boost=15
HubSMX.exe --tray
```

## 下载与安装

1. 前往 [Releases](https://github.com/sunmanxu/HubSMX/releases/latest) 下载最新版 `HubSMX-v*-win-x64.zip`。
2. 解压到任意目录，运行 `HubSMX.exe`（发布包为 x64 自包含版本，无需单独安装 .NET 运行时）。
3. 程序需要管理员权限以访问主板 SuperIO；首次使用若缺少 PawnIO 驱动，请按程序提示或参考 LibreHardwareMonitor 说明安装。
4. 配置与状态保存在 `%LOCALAPPDATA%\HubSMX\`。

### 系统要求

- Windows 10 / 11 x64
- 写入主板 SuperIO 需要管理员权限，并依赖 PawnIO 驱动（LibreHardwareMonitorLib）

## 从源码构建

需要 .NET 8 SDK：

```powershell
# 调试构建
dotnet build src\HubSMX\HubSMX.csproj -c Release

# 本机运行目录发布
dotnet publish src\HubSMX\HubSMX.csproj -c Release -r win-x64 --self-contained false -o dist

# 自包含单包发布（GitHub Release 同款）
dotnet publish src\HubSMX\HubSMX.csproj -c Release -r win-x64 --self-contained true -o dist-standalone
```

## 文档

- 完整使用说明：[docs/使用说明.md](docs/使用说明.md)
- 最新发布：[GitHub Releases](https://github.com/sunmanxu/HubSMX/releases)

## 版本

当前版本：`v1.0.1`