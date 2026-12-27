# HubSMX

常驻 Windows 右下角系统托盘的桌面控制中枢：风扇温控、任务栏硬件信息条、DDC/CI 屏幕亮度调节三合一，用来替代 LiteMonitor 与 Twinkle Tray，开机只需常驻这一个工具。

![主面板](docs/screenshots/main-panel.png)

## 功能特性

- **硬件监控**：CPU / 显卡 / 主板 / VRM / PCH / 内存温度，CPU 负载功耗、显卡热点功耗与内存占用。
- **风扇控制**：主板 SuperIO 与显卡风扇自动 / 手动 / 曲线三种模式，内嵌曲线编辑器（加点、拖点、精确输入、迟滞/响应/步进/起转/停转/最低/回避高级调校），支持静音/均衡/性能/全速/全速 15 分一键预设、高温保护、渲染高负载自动场景与 Boost。
- **任务栏信息条**：不用 SetParent，直接用置顶无边框窗口按实时任务栏空档几何摆放；显示 CPU/GPU 温度、CPU 风扇转速与占空比、状态标签，以及 CPU/GPU 曲线缩略图和实时工作点；悬停展开主面板、点击激活，全屏应用时自动隐藏。
- **屏幕亮度调节**：通过 dxva2 DDC/CI 直接读写显示器背光亮度（0–100%），支持多显示器切换、读数为 0 时用上次值兜底、显示器热插拔自动刷新。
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

当前版本：`v1.0.0`

## 其他截图

![拉高窗口](docs/screenshots/tall-window.png)