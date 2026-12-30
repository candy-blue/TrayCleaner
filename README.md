<p align="center">
  <img src="docs/icon.png" width="96" alt="TrayCleaner Icon" />
</p>

<h1 align="center">TrayCleaner</h1>

<p align="center">
  轻量级 <strong>Windows 10 / 11 系统托盘图标管理工具</strong>（PS Tray Factory 极简平替）<br />
  A lightweight Windows 10/11 system tray icon manager to hide unwanted icons from both the taskbar and tray area.
</p>

<p align="center">
  <a href="https://github.com/candy-blue/TrayCleaner/releases"><img alt="Release" src="https://img.shields.io/github/v/release/candy-blue/TrayCleaner?style=flat-square" /></a>
  <img alt="Platform" src="https://img.shields.io/badge/platform-Windows%2010%20%7C%2011%20x64-0078D4?style=flat-square" />
  <img alt="License" src="https://img.shields.io/badge/license-MIT-green?style=flat-square" />
</p>

---

## 功能特性 / Features

- **彻底隐藏托盘图标**：在列表中查看当前活跃的系统托盘图标，打开开关即可将指定图标从**任务栏和托盘区彻底隐藏**，关闭开关立即恢复。
- **状态持久保持**：即使目标程序后续更新图标或提示文字（`NIM_MODIFY`），仍会保持隐藏状态；`explorer.exe` 重启后自动重连并恢复你手动勾选的隐藏项。
- **无自动隐藏规则干扰**：仅记住你手动勾选隐藏的图标，配置保存在 `%AppData%\TrayCleaner\config.json`。
- **双语界面实时切换**：内置 **中文 / English**，首次启动自动跟随系统语言，右上角 `中 / EN` 一键即时切换。
- **清爽现代界面**：支持 **列表 / 网格布局切换**（记住上次选择）、**全部 / 显示中 / 已隐藏** 分段筛选、关键词搜索与一键清空、一键全部恢复、悬停查看完整提示与程序路径。
- **自动检查与一键更新**：启动时静默检查 GitHub Releases 最新版本，支持在底部或托盘右键手动“检查更新”，自动匹配 `standalone` / `portable` 安装包并校验 SHA256，下载后自动替换并重启。
- **安全退出与开机自启**：默认开启“退出时恢复隐藏图标”，退出时干净卸载 `TrayHook.dll`；支持开机自启。

## 下载与使用 / Download & Usage

前往 [Releases](https://github.com/candy-blue/TrayCleaner/releases) 下载对应压缩包（解压后确保 `TrayCleaner.exe` 与 `TrayHook.dll` 在同一目录）：

| 安装包 | 特点 | 适用场景 |
| :--- | :--- | :--- |
| `TrayCleaner-v1.0.4-win-x64-standalone.zip` | 内置 .NET 运行时，开箱即用 | 未安装 .NET 8 Desktop Runtime 的电脑 |
| `TrayCleaner-v1.0.4-win-x64-portable.zip` | 体积小巧（依赖系统运行时） | 已安装 .NET 8 Desktop Runtime 的电脑 |

1. 解压压缩包到任意固定目录。
2. 双击运行 `TrayCleaner.exe`。
3. 在列表中打开不需要的图标右侧开关即可隐藏，随时关闭恢复。
4. 关闭主窗口后程序会最小化到系统托盘后台守护，右键托盘图标可重新打开、全部恢复或退出。

> **说明**：请保持 `TrayHook.dll` 与 `TrayCleaner.exe` 位于同一目录，勿将其删除或移动。

## 架构说明 / Architecture

采用 **原生 C++20 x64 Hook DLL + .NET 8 WPF x64 界面** 双层设计，避免依赖易失效的 XAML / PDB 符号偏移：

- **`src/TrayHook`（`TrayHook.dll`）**
  - 通过 `SetWindowsHookExW(WH_GETMESSAGE)` 挂载并子类化 `explorer.exe` 的 `Shell_TrayWnd` UI 线程。
  - 拦截通用的 `WM_COPYDATA`（`dwData = 1`、`dwSignature = 0x34753423`、`cbData = 1484` 字节完整协议包），实时记录图标并维护 `NIS_HIDDEN` 状态。
  - 通过命名管道 `\\.\pipe\TrayCleanerPipe_<SessionId>` 与主程序通信，所有 UI 线程操作经注册消息派发，含 SEH 异常保护与严格边界校验。
  - 退出时支持通过 `FreeLibraryAndExitThread` 从 `explorer.exe` 中干净卸载。
- **`src/TrayCleaner`（`TrayCleaner.exe`）**
  - **Windows 10 / Win11 21H2**：通过 `ITrayNotifyWin8` COM 接口预扫描当前已存在的托盘图标并注入 `TrayHook.dll`。
  - **Windows 11 22H2+**：依赖实时 `WM_COPYDATA` 拦截与按需 `TaskbarCreated` 广播重捕。
  - 监听 `TaskbarCreated` 消息实现 Explorer 重启自动重连，并自动排除 TrayCleaner 自身进程以防误隐藏。
  - 图标资源位于 `src/TrayCleaner/Assets/TrayCleaner.ico`（由 `scripts/generate_icon.ps1` 生成 16–256px 多分辨率 ICO）。
- **`src/TrayHookTest`（`TrayHookTest.exe`）**
  - 自动化端到端自测工具：创建临时测试托盘图标，验证预存与实时图标捕获、从任务栏和托盘区彻底隐藏、更新提示文字后保持隐藏、恢复显示、以及干净卸载且 `explorer.exe` PID 不变。

## 从源码构建 / Build

环境要求：
- Visual Studio 2022/2026（含 C++ 桌面开发工具集与 Windows SDK）
- .NET 8 SDK

```powershell
# 编译原生 DLL、主程序与自测工具
powershell -ExecutionPolicy Bypass -File .\build.ps1

# 运行端到端自测（建议仅在测试环境运行）
.\src\TrayHookTest\bin\Release\net8.0-windows\TrayHookTest.exe

# 生成发布压缩包到 dist\ 目录
powershell -ExecutionPolicy Bypass -File .\package.ps1 -Version 1.0.0
```

## 兼容性与注意事项 / Compatibility & Notes

- **Windows 10（Build 19045）**：已通过 `TrayHookTest.exe` 完整实机验证（预存/实时图标隐藏、提示更新保持隐藏、恢复、DLL 干净卸载、`explorer.exe` 稳定性）。
- **Windows 11（22H2 / 23H2 / 24H2+）**：采用相同的通用 `WM_COPYDATA` 托盘协议设计，建议在目标 Win11 机器上运行一次自测或手动验证。
- **权限隔离（UIPI）**：若某个托盘图标所属程序以管理员权限运行，普通权限启动的 TrayCleaner 可能无法读取或控制该图标，需要时请以管理员身份运行。
- **安全软件提示**：由于核心功能需要向 `explorer.exe` 挂载窗口子类化 DLL，部分安全软件可能会发出提示或拦截，如遇连接失败请检查拦截日志或添加信任。

## 许可证 / License

本项目采用 [MIT License](LICENSE) 开源。
