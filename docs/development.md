# OhiBoard 开发者指南

本指南涵盖开发环境配置、核心架构原则、仓库目录说明、编译打包流程与调试排障规范。更多面向协作者与 AI 助手的硬性开发约束请同步参阅仓库根目录的 [`AGENTS.md`](../AGENTS.md)。

---

## 1. 核心架构与产品原则

1. **书写流畅度为第一优先级（Writing Smoothness First）**
   - 任何新功能、缓存机制、展台渲染、插件回调、调试日志或自动更新，均不得阻塞 UI/触控主线程。
   - 活笔热路径采用按屏幕刷新率动态适配的同步直刷间隔（`>=120Hz` 为 `2.5ms`，`60Hz` 为 `4.0ms`，低配节能档为 `5.5ms`）；已提交笔迹使用 GPU `BitmapCache` 硬件合成，写满整屏保持 O(1) 渲染开销。
   - 严禁在常驻或动画容器（`MainDock`、`PageBar`、`CameraFullscreenHost` 等）上使用软件 `DropShadowEffect`。
2. **面向终端用户的极简 UI 文案**
   - 终端用户为教室一线教师而非开发者：所有设置项、开关、弹窗文字保持简短直观，避免在界面上堆砌技术术语（如 `WS/HTTP/IPC`、`SHA-256`、`ReadyToRun`、`QSV/VCN/NVDEC`、`BitmapCache` 等）或大段解释说明，技术原理统一沉淀在本文档与 `AGENTS.md`。
3. **全配置 / 全分辨率 / 原生高刷自适应**
   - 不预设 4K 或 60Hz：通过 Win32 `EnumDisplaySettings` + DXGI 1.1 自动识别本机分辨率（720p~4K）、DPI 与原生刷新率（60~240Hz+）。
   - `App.xaml.cs` 在启动时将 WPF `Timeline.DesiredFrameRateProperty` 覆写为显示器原生刷新率，解除 WPF 默认的 60FPS 动画上限。
   - 性能实测引擎（`OhiBoardBenchmarkEngine`）包含 6 项真实工作负载（实时书写 1€ 构图、500 笔矢量构建与局部擦除、真实 DirectX GPU 合成与显存能力、展台帧吞吐/静止检测/对焦清晰度、完整识纸视觉、多核并行与 `.ohib` 压缩）。注意不可使用 WPF `RenderTargetBitmap` 测试 GPU，因其走单线程 CPU 软件光栅化。
4. **统一 `data\` 数据目录（零 AppData 污染）**
   - 所有配置、日志、用户插件、插件持久化数据及更新缓存均统一保存在与 `core\` 同级的 `<InstallRoot>\data\` 目录下；仅当程序所在介质只读时回退 `%LOCALAPPDATA%\OhiBoard`。
   - 安装器（`InstallerProgram.cs`）在安装后自动对 `data\` 与 `plugins\` 授予 `BUILTIN\Users` 读写权限（`icacls *S-1-5-32-545:(OI)(CI)M`），确保 `Program Files` 下普通账户无障碍写入。

5. **版本号规范（`x.xx.xx-hash`）**
   - 自 **`1.20.00`** 起采用 `MAJOR.MINOR.PATCH-<git 短 hash>` 格式（第 2、3 段固定两位补零）：
     - 第 1 段（`x`）：整体较大修改
     - 第 2 段（`xx`）：大功能
     - 第 3 段（`xx`）：Bugfix 与小功能
     - `-hash`：Git 提交短 hash（7 位），由构建自动生成
   - `OhiBoard.csproj` 的 `SetGitHashVersion` target 在构建时生成 `InformationalVersion`（`<IncludeSourceRevisionInInformationalVersion>false</IncludeSourceRevisionInInformationalVersion>`），由 `UpdateService.CurrentVersionString` 作为运行时唯一版本号来源；更新比较只比较前三段数字。

---

## 2. 环境准备

| 依赖 | 最低要求 | 说明 |
| :--- | :--- | :--- |
| **操作系统** | Windows 10 1809 (LTSC 2019) / 1903 / 1909+ / Windows 11 (x64) | 兼容老旧教室 Win10 机与 Win11，全部原生 API 均不依赖 Win11 特性 |
| **.NET SDK** | **.NET 10.0 SDK** (`net10.0-windows`) | 编译主程序、OhiDesktop、示例插件与 ReadyToRun 发布 |
| **.NET Framework 4.x** | 系统自带 `csc.exe` (`.NET 4.0.30319`) | 编译轻量根目录启动器 `OhiBoardLauncher.exe` 与安装包向导 |
| **IDE（可选）** | Visual Studio 2022+ / JetBrains Rider / VS Code | 推荐搭配 C# Dev Kit |

> 若 `.NET 10 SDK` 安装在自定义路径，可设置环境变量 `DOTNET_SDK10_ROOT` 供打包脚本自动定位运行时。

---

## 3. 项目模块总览

```text
OhiBoard/
├── AGENTS.md                       # 项目级架构约束与编码/UI 规范
├── update.json                     # 发行版本清单（含体积与 SHA-256，供国内 CDN 镜像更新）
├── OhiBoard/                       # 主程序（.NET 10 WPF）
│   ├── App.xaml / App.xaml.cs      # 全局扁平样式、子目录 DLL 探测、原生高刷动画解锁
│   ├── MainWindow.xaml(.cs)        # 主窗口：真全屏、手势切换、左下角实时 FPS HUD、插件宿主
│   ├── Controls/
│   │   ├── InfiniteBoardCanvas.cs  # O(1) GPU 缓存无限画布 + 6 笔触 + 1€ 消抖 + 局部擦除
│   │   ├── CameraStageControl.*    # 展台：4:3 优先、360° 笔迹随动、全幅拍照相册、静止节能
│   │   ├── SettingsOverlay.*       # 6 标签设置中心（布局预览 / 画笔 / 展台 / 课表 / 性能调试更新 / 插件）
│   │   ├── BenchmarkOverlay.*      # 6 项真实算法性能实测向导
│   │   ├── UpdateOverlay.*         # 国内多镜像自动更新弹窗
│   │   ├── OhibLibraryOverlay.*    # 软件内 .ohib 可视化文件库
│   │   └── ...                     # 颜色/笔刷/橡皮弹窗、课堂小工具、教学遮幕、Lucide 图标引擎
│   ├── Hardware/
│   │   ├── SystemPerformanceProfiler.cs # DXGI 1.1 + Display Hz/DPI 全硬件与屏幕画像
│   │   ├── OhiBoardBenchmarkEngine.cs   # 6 项真实工作负载性能评估引擎
│   │   ├── PaperAutoFitDetector.cs      # 形态学闭运算 + 凸包 + 旋转卡壳识纸满屏
│   │   ├── MediaFoundationCamera.cs     # 零依赖原生 COM/MTA Media Foundation 采集器
│   │   └── SunplusUvcMonitor.cs         # 凌阳 UVC 展台抬臂/合臂监听
│   ├── Models/
│   │   ├── AppSettings.cs          # 配置持久化（<InstallRoot>\data\config\settings.json）
│   │   └── BoardModels.cs          # BoardPage / StrokeItem / BoardImageItem / BrushStyle
│   ├── Plugins/                    # Plugin SDK v2.0 与隔离 AssemblyLoadContext 宿主
│   └── Services/
│       ├── OhiBoardDebugLogger.cs  # 无锁异步后台全量调试日志（写入 data\logs\）
│       ├── UpdateService.cs        # 国内多镜像测速、自动故障切换、SHA-256 校验与三版本自更新
│       ├── ClassIslandBridge.cs    # WS → HTTP → IPC 三层 ClassIsland 实时同步
│       └── OhibDocumentService.cs  # .ohib ZIP 容器原子读写引擎
├── OhiDesktop/                     # 教室桌面悬浮小组件（配置同落 <InstallRoot>\data\config\）
├── OhiBoard.ClassIslandPlugin/     # ClassIsland 2.0/2.1 官方兼容插件（.cipx）
├── CustomOneKeyStart/              # 独立 Windows 硬件监听服务（展台抬臂自启）
├── OhiBoardInstaller/              # 高 DPI 安装向导、根目录零 DLL 分层打包与全版本构建脚本
├── samples/OhiBoard.SamplePlugin/  # 官方 Plugin SDK v2.0 示例插件模板
└── docs/                           # 架构、开发、插件 SDK 与 .ohib 格式规范文档
```

---

## 4. 编译与一键打包

### 4.1 开发运行主程序

```powershell
dotnet run --project OhiBoard\OhiBoard.csproj
# 直接进入展台或打开指定 .ohib：
dotnet run --project OhiBoard\OhiBoard.csproj -- --camera
dotnet run --project OhiBoard\OhiBoard.csproj -- "C:\path\to\demo.ohib"
```

### 4.2 一键构建全套 4 个发行产物 + `update.json`

```powershell
powershell -ExecutionPolicy Bypass -File OhiBoardInstaller\build_release_all.ps1
```

该脚本会依次编译并输出至 `OhiBoardInstaller\output\`：
1. `OhiBoard.ClassIslandPlugin-<ver>.cipx`（ClassIsland 2.x 互联插件）
2. `OhiBoard-Setup-<ver>.exe`（标准安装版：含 OhiBoard + OhiDesktop + 抬臂服务 + `data\` 权限初始化）
3. `OhiBoard-Portable-<ver>-win-x64.zip`（绿色便携版：根目录零 DLL，内置 `data\` 目录）
4. `OhiBoard-SingleFile-<ver>-win-x64.exe`（单文件独立版）
5. `update.json`（自动计算全部包体大小与 SHA-256 并同步到仓库根目录）

安装/便携目录结构（根目录零 DLL）：

```text
OhiBoard/
├── OhiBoard.exe        # 极速原生启动器（仅拉起 runtime\OhiBoard.exe）
├── OhiDesktop.exe      # 可选教室桌面小组件
├── core/               # OhiBoard.dll / OhiDesktop.dll + deps/runtimeconfig
├── data/               # 统一用户数据目录（config/ logs/ plugins/ plugin-configs/ updates/）
├── libs/               # 第三方依赖库（通过 ModuleInitializer 探测加载）
├── plugins/            # 程序级第三方插件目录
├── runtime/            # 精简 .NET 10 WindowsDesktop 运行时 + 重定向 apphost
├── service/            # CustomOneKeyStart 硬件自启服务
└── docs/               # 使用说明
```

---

## 5. 调试、日志与自动更新协议

- **全量调试日志**：在设置开启「开启调试日志」后，无锁异步写入 `<InstallRoot>\data\logs\OhiBoard_debug_yyyyMMdd.log`（含启动、硬件、落笔/活笔冲刷/抬笔耗时、GPU 缓存状态、展台分辨率/节能/识纸/拍照与更新记录；单文件 20MB 软轮转）。
- **崩溃日志**：`<InstallRoot>\data\logs\OhiBoard_crash.log`。
- **实时性能状态栏**：开启「左下角性能状态栏」后挂载 `CompositionTarget.Rendering` 实测渲染 FPS、帧耗时、活笔/抬笔延迟、GPU 缓存状态、展台实时帧率与内存；关闭时自动解绑确保零开销。
- **国内多镜像更新协议**：
  - 版本检查依次尝试 `fastly.jsdelivr.net`、`gcore.jsdelivr.net`、`testingcf.jsdelivr.net` 与多个国内代理镜像读取 `update.json`，最后回退 GitHub Releases API。
  - 二进制下载支持并发测速择优、自动剔除代理 HTML 错误页、强制 SHA-256 校验及失败自动切下一个镜像；绿色便携版自更新时仅覆盖程序目录并完整保留 `data\` 与用户 `plugins\`。
