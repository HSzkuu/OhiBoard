# OhiBoard 开发者指南

本指南涵盖开发环境配置、仓库目录说明、各子项目编译打包命令、调试技巧与代码贡献规范。

---

## 1. 环境准备

| 依赖 | 最低要求 | 说明 |
| :--- | :--- | :--- |
| **操作系统** | Windows 10 21H2+ / Windows 11 (x64) | 需 WPF Desktop & Media Foundation 支持 |
| **.NET SDK** | **.NET 10.0 SDK** (`net10.0-windows`) | 编译主程序、示例插件与 ReadyToRun 发布 |
| **.NET Framework 4.x** | 系统自带 `csc.exe` (`.NET 4.0.30319`) | 编译轻量级根目录启动器 `OhiBoardLauncher.exe` 与安装包 `OhiBoard-Setup.exe` |
| **IDE（可选）** | Visual Studio 2022+ / JetBrains Rider / VS Code | 推荐搭配 C# Dev Kit |

> 若 `.NET 10 SDK` 安装在自定义路径，可设置环境变量 `DOTNET_SDK10_ROOT` 供 `OhiBoardInstaller/pack_payload.ps1` 自动定位运行时。

---

## 2. 项目模块总览

```text
OhiBoard/
├── OhiBoard/                       # 主程序（.NET 10 WPF）
│   ├── App.xaml / App.xaml.cs      # 全局扁平化样式系统（shadcn/Fluent 2）与子目录 DLL 探测初始化器
│   ├── MainWindow.xaml(.cs)        # 主窗口：真全屏防遮挡、手势切换、动态工具栏布局、自动保存、插件宿主
│   ├── Controls/
│   │   ├── InfiniteBoardCanvas.cs  # O(1) GPU 保留图层无限画布 + 6 笔触 + 1€ 消抖 + 局部擦除
│   │   ├── CameraStageControl.*    # 展台舞台：4:3 优先采集、360° 笔迹随动、画质控制、拍照相册
│   │   ├── SettingsOverlay.*       # 6 标签可视化定制设置中心（含 16:9 实时布局预览）
│   │   ├── OhibLibraryOverlay.*    # 软件内 .ohib 可视化文件库（读取封面与页数）
│   │   ├── ColorPickerPopup.*      # 极简二级选色 + 折叠三级 2D HSV 调色盘
│   │   ├── BrushPickerStrip.*      # 6 种 Procreate 风格笔刷选择器
│   │   ├── EraserPopover.*         # 可视化橡皮大小 + 滑动清屏
│   │   ├── ClassroomWidgetsOverlay.* # 悬浮计时器 / 随机点名 / 互动直尺
│   │   ├── TeachingToolsOverlay.*  # 聚光灯 / 教学遮幕 / 分屏对比
│   │   └── LucideIcon.cs           # 内置 MIT 开源 Lucide 24×24 矢量图标引擎
│   ├── Hardware/
│   │   ├── MediaFoundationCamera.cs # 零依赖原生 COM/MTA Media Foundation 采集器
│   │   └── SunplusUvcMonitor.cs    # 凌阳 UVC 展台抬臂/合臂与机身按键硬件监听
│   ├── Models/
│   │   ├── AppSettings.cs          # 原子防抖配置持久化（%LOCALAPPDATA%\OhiBoard\config\settings.json）
│   │   └── BoardModels.cs          # BoardPage / StrokeItem / BoardImageItem / BrushStyle
│   ├── Plugins/
│   │   ├── IOhiBoardPlugin.cs      # 公开插件 SDK 接口定义
│   │   └── PluginManager.cs        # 隔离 AssemblyLoadContext 插件发现、启停与热重载
│   └── Services/
│       ├── ClassIslandBridge.cs    # WS → HTTP → IPC 三层 ClassIsland 实时同步客户端
│       └── OhibDocumentService.cs  # .ohib ZIP 容器原子读写引擎
├── OhiBoard.ClassIslandPlugin/     # ClassIsland 2.0/2.1 官方兼容插件（.cipx）
├── CustomOneKeyStart/              # 独立 Windows 硬件监听服务（展台抬臂自启）
├── OhiBoardInstaller/              # 安装向导 + 根目录零 DLL 分层打包脚本
├── samples/OhiBoard.SamplePlugin/  # 官方 OhiBoard 插件开发模板
└── docs/                           # 技术架构、插件 SDK 与文件格式文档
```

---

## 3. 编译与打包命令

### 3.1 开发运行主程序

```powershell
dotnet run --project OhiBoard\OhiBoard.csproj
```

若需要直接进入展台调试，或指定打开某个 `.ohib` 文件：

```powershell
dotnet run --project OhiBoard\OhiBoard.csproj -- --camera
dotnet run --project OhiBoard\OhiBoard.csproj -- "C:\path\to\demo.ohib"
```

### 3.2 发布分层便携版与 Windows 安装包

```powershell
# 1. ReadyToRun 预编译发布（框架依赖模式，打包脚本会统一组装精简 runtime\）
dotnet publish OhiBoard\OhiBoard.csproj -c Release -r win-x64 --self-contained false -p:PublishReadyToRun=true -o OhiBoard\dist-net10-win-x64

# 2. 执行分层打包（生成 OhiBoard\dist-clean\ 便携版 + OhiBoardInstaller\output\OhiBoard-Setup-1.8.0.exe）
OhiBoardInstaller\build_installer.bat
```

打包完成后，`OhiBoard\dist-clean\` 与安装目标目录保持**根目录零 DLL**：

```text
OhiBoard/
├── OhiBoard.exe        # 极速原生启动器（仅拉起 runtime\OhiBoard.exe）
├── core/               # OhiBoard.dll + deps/runtimeconfig
├── libs/               # 第三方依赖（如 ClassIsland.Shared.IPC.dll）
├── runtime/            # 精简 .NET 10 WindowsDesktop 运行时 + 重定向 apphost
├── plugins/            # 第三方 OhiBoard 插件放置目录
├── service/            # CustomOneKeyStart 硬件自启服务
└── docs/               # 使用说明
```

### 3.3 编译 ClassIsland 2.x 互联插件

```powershell
dotnet build OhiBoard.ClassIslandPlugin\OhiBoard.ClassIslandPlugin.csproj -c Release
# 生成产物：OhiBoard.ClassIslandPlugin\cipx\OhiBoard.ClassIslandPlugin.cipx
```

### 3.4 编译官方示例插件

```powershell
dotnet build samples\OhiBoard.SamplePlugin\OhiBoard.SamplePlugin.csproj -c Release
# 将输出目录的 OhiBoard.SamplePlugin.dll 与 plugin.json 复制到 %LOCALAPPDATA%\OhiBoard\plugins\SamplePlugin\
```

---

## 4. 调试与日志排障

- **崩溃日志**：`%LOCALAPPDATA%\OhiBoard\logs\OhiBoard_crash.log`（所有未捕获 UI / AppDomain 异常均自动记录完整堆栈）。
- **配置文件**：`%LOCALAPPDATA%\OhiBoard\config\settings.json`（若安装目录下存在可写的 `config\` 文件夹，则自动切换为便携模式）。
- **便携测试**：每次修改 UI/XAML 后，建议直接运行 `OhiBoard\dist-clean\OhiBoard.exe` 验证分层加载与 `[ModuleInitializer]` 依赖探测是否正常。
- **高帧率性能红线**：
  - 严禁在 `MainDock`、`PageBar`、`CameraFullscreenHost` 等常驻或动画元素上使用 `DropShadowEffect`（4K 核显上软件阴影会严重拖慢帧率）。
  - 所有自定义控件样式集中在 `App.xaml` 统一维护，确保扁平一致与低开销。

---

## 5. 贡献规范

1. 从 `main` 拉取功能分支（如 `feat/my-feature` 或 `fix/bug-desc`）。
2. 遵循现有 C# 13 / .NET 10 风格，确保 `dotnet publish -c Release` 零警告、零错误。
3. 涉及窗口全屏、触屏输入或摄像头采集的改动，请在 Windows 真机触屏/高分屏下完成冒烟测试后再提交 Pull Request。
