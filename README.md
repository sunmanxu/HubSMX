# HubSMX

<p align="center">
  <img src="src/HubSMX/Assets/hubsmx.png" width="128" alt="HubSMX Logo">
</p>

常驻 Windows 右下角系统托盘的桌面控制中枢：风扇温控、任务栏硬件信息条、DDC/CI 屏幕亮度调节三合一，用来替代 LiteMonitor 与 Twinkle Tray，开机只需常驻这一个工具。

![主面板](docs/screenshots/main-panel.png)

## 功能特性

- **硬件监控**：CPU / 显卡温度、热点、负载、功耗、核心/显卡频率、CPU 电压、内存占用（GB / %）、GPU 显存、主板 / CPU 座 / VRM / PCH / 内存 / SSD 温度，支持网络上下行与磁盘读写速率。
- **趋势曲线**：主面板「近 10 分钟走势」可切换 温度 / 功率 / 网络 / 磁盘 / 内存 五个指标（双曲线 + 自动刻度）；任务栏信息条内嵌最近 90 个采样点的 C+G 功率（CPU+GPU）走势缩略图。
- **风扇控制**：主板 SuperIO 与显卡风扇自动 / 手动 / 曲线三种模式，内嵌曲线编辑器（加点、拖点、精确输入、迟滞/响应/步进/起转/停转/最低/回避高级调校），支持静音/均衡/性能/全速/全速 15 分一键预设、高温保护、渲染高负载自动场景与 Boost。
- **任务栏信息条**：与 LiteMonitor 同款方案，用 SetParent 把自绘窗口挂到 Shell_TrayWnd 成为任务栏子窗口，由任务栏自身合成，不会被任务栏或前台窗口压住；固定宽度 380 DIP、字体加大，两行三列排版，上排 `CPU: 温度 功率 | 读 | ↑上传`、下排 `GPU: 温度 功率 | 写 | ↓下载`，CPU/GPU 温度与功率统一字号，两行铺满任务栏上下空间，右侧内嵌 C+G 功率（CPU+GPU）走势缩略图；悬停展开主面板、点击激活，全屏应用时自动隐藏且拒绝悬停弹出（防游戏干扰）。
- **屏幕亮度调节**：通过 dxva2 DDC/CI 直接读写显示器背光亮度（0–100%），支持多显示器切换、冷启动读数为 0 时用上次值兜底（运行中明确 0% 如实显示）、失效句柄自动重新枚举并重试、显示器热插拔自动刷新；面板打开期间每约 1 秒回读硬件亮度，自动跟随 MovieSMX 等其它程序的 DDC/CI 亮度改动，拖动/待写入期间跳过回读、只更新界面不回写硬件。
- **桌面窗口基线**：无原生标题栏、深色圆角沉浸式面板，自绘顶栏带置顶/最小化/展开/隐藏，支持纵向拖拽拉高并记忆高度。
- **命令行接口**：`--status`、`--preset=quiet|balanced|performance|full|auto`、`--boost=分钟`、`--panel`、`--tray`。

![任务栏信息条](docs/screenshots/taskbar-strip.png)

## 运行环境

- Windows 10/11 x64
- .NET 8 Desktop Runtime
- 写入主板 SuperIO 需要管理员权限（程序 manifest 已设置 `requireAdministrator`）
- 主板 SuperIO 访问依赖 PawnIO 驱动（LibreHardwareMonitorLib）

## 构建与发布

```powershell
# 构建
& 'E:\Program Files\dotnet-sdk-8\dotnet.exe' build 'src\HubSMX\HubSMX.csproj' -c Release -v m

# 发布到安装目录
& 'E:\Program Files\dotnet-sdk-8\dotnet.exe' publish 'src\HubSMX\HubSMX.csproj' -c Release -r win-x64 --self-contained false -o 'E:\Program Files\HubSMX' -v m
```

默认安装位置：`E:\Program Files\HubSMX\HubSMX.exe`。配置与状态保存在 `%LOCALAPPDATA%\HubSMX\`。

## 文档与截图

- 完整使用说明：[docs/使用说明.md](docs/使用说明.md)
- 设置页：![设置页](docs/screenshots/settings.png)
- 展开全部接口：![展开全部接口](docs/screenshots/expanded.png)

## 版本

当前版本：`v1.0.1`

## 其他截图

![拉高窗口](docs/screenshots/tall-window.png)



