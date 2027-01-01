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
- 主面板「近 1 小时走势」可切换 功率 / 磁盘 / 内存 / 温度 / 电压 / 网络 / 心率 七种指标，曲线从左向右铺满，点击曲线可查看该时刻的 CPU / GPU 负载或对应指标 Top 5；保留约 65 分钟历史数据。
- 支持小米手环 9 Pro 等蓝牙心率广播（BLE Heart Rate Service `0x180D`），任务栏信息条和顶部悬浮看板统一显示心率，可在设置页填写设备过滤码并重连。

### 风扇控制

- 支持主板 SuperIO 风扇接口与显卡风扇：自动、手动、曲线三种模式。
- 曲线编辑器内嵌在主面板卡片中，支持加点、拖点、精确输入，以及迟滞、响应、步进、起转、停转、最低占空比、回避共振区间等高级调校。
- 预设内置于风扇控制标题行：静音 / 低速 / 高速三档。默认按风扇独立维护曲线：选中 CPU Fan 调整节点后点「保存预设」，只更新 CPU Fan 当前预设，不影响其他风扇；每个风扇可各自选择静音 / 低速 / 高速。拖动或用输入框修改节点后编辑器右侧「保存预设」会亮起，点击即可覆盖保存到当前已选预设。另有「全局控制」按钮：启用后一套曲线统一控制全部风扇，按 CPU 封装与显卡核心的较高温度调节，并在曲线盘内同时显示两个实时温度点。内置默认曲线覆盖静音到高负载，85°C 保底拉满。另支持全速 15 分钟 Boost，到点自动恢复原配置。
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
- 可在设置页逐项开关显示内容；鼠标悬停展开主面板，双击信息条打开主面板。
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
HubSMX.exe --preset=quiet|low|high|auto
HubSMX.exe --boost=15
HubSMX.exe --tray
```

## 下载与安装

### 标准安装版（推荐）

前往 [Releases](https://github.com/sunmanxu/HubSMX/releases/latest) 下载 `HubSMX-Setup-v*-win-x64.exe`，双击按向导安装即可：

- 默认安装到 `E:\Program Files\HubSMX`（也可在安装向导中修改目录），无需单独安装 .NET 运行时。
- 自动创建开始菜单快捷方式、桌面快捷方式和卸载程序，可在「设置 → 应用」中正常卸载。
- 安装时可选是否开启「登录 Windows 后自动在托盘运行」。
- 覆盖安装会自动结束正在运行的 HubSMX；配置与状态仍保存在 `%LOCALAPPDATA%\HubSMX\`，升级不丢配置。
- 程序需要管理员权限以访问主板 SuperIO；首次使用若缺少 PawnIO 驱动，请按程序提示或参考 LibreHardwareMonitor 说明安装。

### 免安装便携版

1. 前往 [Releases](https://github.com/sunmanxu/HubSMX/releases/latest) 下载最新版 `HubSMX-v*-win-x64.zip`。
2. 解压到任意目录，运行 `HubSMX.exe`（发布包为 x64 自包含版本，无需单独安装 .NET 运行时）。
3. 首次使用若缺少 PawnIO 驱动，请按程序提示或参考 LibreHardwareMonitor 说明安装。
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

# 生成增量更新包（旧版完整包 → 新版完整包，随 GitHub Release 一同上传）
powershell -ExecutionPolicy Bypass -File tools\make-delta.ps1 `
  -OldZip .\HubSMX-v1.0.3-win-x64.zip `
  -NewZip .\HubSMX-v1.0.4-win-x64.zip

# 生成标准安装程序（Inno Setup 6，默认安装 E:\Program Files\HubSMX）
powershell -ExecutionPolicy Bypass -File tools\build-installer.ps1
```

`build-installer.ps1` 会自动读取 `HubSMX.csproj` 的版本号、执行自包含发布，并输出 `dist-installer\HubSMX-Setup-v版本-win-x64.exe`。Inno Setup 默认路径为 `E:\Program Files\Inno Setup 6\ISCC.exe`，可用 `-IsccPath` 指定。

新版 Release 同时上传完整包 `HubSMX-v*-win-x64.zip` 和增量包 `HubSMX-delta-v旧版-to-v新版-win-x64.zip` 后，客户端会自动识别并使用匹配当前版本的增量包；找不到匹配的增量包时回退下载完整包。增量更新仍需退出并重启 HubSMX，不是不重启的热更新。

## 文档

- 完整使用说明：[docs/使用说明.md](docs/使用说明.md)
- 最新发布：[GitHub Releases](https://github.com/sunmanxu/HubSMX/releases)

## 版本

当前版本：`v1.0.4`