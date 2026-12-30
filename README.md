<div align="center">
  <img src="OhiBoard/Assets/OhiBoard_256.png" width="108" height="108" alt="OhiBoard Logo" />

  <h1>OhiBoard</h1>

  <p>
    <strong>面向教室一体机的高性能无限白板 · 原生 4:3 高拍展台 · ClassIsland 2.x 实时互联 · 可扩展插件平台</strong>
  </p>

  <p>
    <a href="https://github.com/HSzkuu/OhiBoard/releases/latest">
      <img src="https://img.shields.io/badge/release-v1.14.00--20261230-2563EB?style=flat-square&logo=github" alt="Release v1.14.00-20261230" />
    </a>
    <img src="https://img.shields.io/badge/.NET-10.0%20ReadyToRun-512BD4?style=flat-square&logo=dotnet" alt=".NET 10" />
    <img src="https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D6?style=flat-square&logo=windows" alt="Windows x64" />
    <img src="https://img.shields.io/badge/Adaptive-720p~4K%20%7C%2030~240Hz%2B-16A34A?style=flat-square" alt="All-Config Adaptive" />
    <img src="https://img.shields.io/badge/ClassIsland-2.0%20%2F%202.1%20Compatible-0EA5E9?style=flat-square" alt="ClassIsland 2.x" />
    <a href="LICENSE">
      <img src="https://img.shields.io/badge/License-Apache%202.0-2563EB?style=flat-square" alt="Apache-2.0 License" />
    </a>
  </p>

  <p>
    <a href="#-快速安装">快速安装</a> ·
    <a href="#-核心特性">核心特性</a> ·
    <a href="#-文档中心">文档中心</a> ·
    <a href="#-插件扩展生态">插件开发</a> ·
    <a href="#-本地构建">本地构建</a>
  </p>
</div>

---

> **★ 项目第一优先级：书写流畅度（Writing Smoothness First）**
> 本项目的一切架构决策、功能迭代、展台渲染、插件扩展与 Debug 日志均以 **「丝滑、低延迟、绝不卡顿的触屏与压感笔书写体验」** 为最高优先级。无论在低功耗核显一体机还是 AMD / NVIDIA / Intel 独显设备上，任何后台任务、日志落盘、展台帧更新与动画都不得阻塞书写主线程。

> **设计初衷**：面向**全硬件配置、全屏幕分辨率（720p / 1080p / 2K / 4K）与原生高刷新率（60Hz / 120Hz / 144Hz / 240Hz+）**自适应优化——无论老旧低功耗 CPU / 核显教室一体机，还是 Intel Arc / AMD Radeon / NVIDIA 独显高刷主机，都能获得接近原生纸笔的跟手书写体验、零卡顿的高拍展台批注，以及干净克制的现代扁平化 UI（参考 **shadcn/ui + Radix UI + Fluent 2** 开源设计语言）。

## ✨ 核心特性

| 模块 | 亮点特性 |
| :--- | :--- |
| **🎨 极速无限白板（核心优先）** | 4ms 实时笔迹冲刷 + 整页 GPU `BitmapCache` 硬件合成（写满整屏依然满帧）· 1€ 速度自适应微消抖 · 6 种 Procreate 风格连续笔触（单线 / 钢笔 / 毛笔 / 粉笔 / 铅笔 / 虚线）· 双指优先平移防误缩放 · 手掌局部橡皮擦与滑动清屏 · 贴图支持自由 360° 旋转与置顶/置底图层切换 |
| **📷 原生 4:3 高拍展台** | 零第三方依赖 Windows Media Foundation 采集 · 全幅最高分辨率原生拍照与抽屉相册（自动保存至本地自定义目录）· 静止画面智能分块低功耗降帧（动笔/翻页 <33ms 秒级唤醒）· 对焦后整页文档凸包 + 最小外接矩形自动识纸满屏 · **360° 自由旋转且笔迹随动** |
| **🚀 全配置实测性能引擎与状态 HUD** | 自动探测本机 CPU/GPU/屏幕分辨率与原生刷新率，首次运行新设备自动弹出 **4 项 OhiBoard 真实算法实测**（写满笔迹 / 展台吞吐 / 识纸 / 多核打包）并按本机屏幕与硬件自适应调优 · **过渡动画不锁 60FPS**（原生跟随 60–240Hz+ 刷新率）· 可开关/可调大小的 **左下角实时性能状态栏**（FPS / 刷新率 / 书写耗时 / 展台帧率 / 内存）+ 无锁后台全量 Debug 日志 |
| **🌐 国内镜像一键自动更新** | 针对中国网络环境内置 **jsDelivr CDN + ghfast / gh-proxy / ghproxy / llkk** 多国内镜像并发测速优选与故障自动切换 · 支持 **SHA-256 完整性校验**防镜像错误页 · 支持自定义镜像站/校园内网更新源 · 标准安装版、绿色便携版（保留 `data\` 与插件）、单文件版均支持一键自更新 |
| **📁 统一 `data\` 目录（零 AppData 污染）** | 所有配置（`settings.json` / `ohidesktop.json`）、Debug 日志、用户导入插件与插件数据均集中保存在与 `core\` 同级的 **`data\`** 文件夹内（首次升级自动从旧 AppData 迁移），清晰可控、随目录迁移 |
| **💾 原生 `.ohib` 板书与文件库** | 无损多页 ZIP 容器（矢量笔迹 + 压感 + 贴图图层与旋转 + 16:9 封面 + 画笔配置）· 默认静默一键保存至 `文档\OhiBoard` · 定时自动保存与退出兜底备份 · 软件内可视化 **板书文件库**（`Ctrl+L`） |
| **🧩 Plugin SDK v2.0 插件平台** | 参考 ClassIsland 开放理念 · 独立 `AssemblyLoadContext` 隔离加载 · 支持底栏快捷按钮、顶部 HUD 组件、系统设置独立设置页、命令总线与 `.ohip` 一键安装热重载 |
| **🖥️ OhiDesktop 桌面栏** | 教室悬浮快捷桌面小组件 · 支持四角/双侧固定停靠 · 自定义应用快捷区 · 居中 **OhiBoard 白板开关 & 展台直达** · 一键打开「此电脑」· 实时 **U 盘插入检测 / 根目录课件直开 / 原生安全弹出** |
| **🔗 ClassIsland 2.x 互联** | 兼容官方原版 ClassIsland 2.0/2.1 · 三层高可靠通信（WebSocket → HTTP → 官方 IPC）· 实时同步 `IExactTimeService` 精确时间偏移 · 顶角穿透式时钟/课表/下课倒计时 · 原生隐藏规则 |

## 🏗️ 系统架构一览

```mermaid
flowchart LR
    subgraph Host["OhiBoard 主程序 (.NET 10 WPF ReadyToRun)"]
        Ink["无限白板 O(1) GPU 引擎<br/>6 笔触 · 1€ 微消抖 · .ohib 文件库"]
        Cam["Media Foundation 展台<br/>4:3 优先 · 3 缓冲 · 360° 笔迹随动"]
        Plg["PluginManager 插件宿主<br/>隔离 ALC · 百宝箱扩展 · 悬浮组件"]
        UI["现代扁平化 UI & 布局引擎<br/>shadcn/Fluent 2 控件 · 可视化定制"]
    end

    subgraph Companion["生态配套"]
        CI["OhiBoard.ClassIslandPlugin (.cipx)<br/>WS :41952 / HTTP / 隐藏规则"]
        SVC["CustomOneKeyStart 服务<br/>凌阳 UVC 展台抬臂自启"]
        EXT["第三方 OhiBoard 插件<br/>plugins/*.dll + plugin.json"]
    end

    CI <-->|"WS / HTTP / IPC"| Host
    SVC -->|"--camera 抬臂唤出"| Cam
    EXT -->|"IOhiBoardPlugin"| Plg
```

## 🚀 快速安装（多发行版任选）

前往 [**Releases**](https://github.com/HSzkuu/OhiBoard/releases/latest) 按教室/个人场景任选其一（全部内置 `.NET 10` 运行时，目标电脑**无需预装任何环境**）：

| 发行版本 | 文件名 | 适用场景 |
| :--- | :--- | :--- |
| 💿 **标准安装版（推荐）** | `OhiBoard-Setup-x.x.x.exe` | 教室一体机长期部署：含向导安装、`.ohib` 文件关联、可选安装 **OhiDesktop 桌面小组件** 与 **展台抬臂自启服务**、升级换目录自动迁移清理、根目录零 DLL |
| 🎒 **绿色便携版** | `OhiBoard-Portable-x.x.x-win-x64.zip` | 免安装 U 盘随身携带：解压即用，内置 `OhiBoard.exe` + `OhiDesktop.exe` + 与 `core\` 同级的 `data\` 统一数据目录（配置/日志/插件随身保存，不写入 AppData） |
| ⚡ **单文件独立版** | `OhiBoard-SingleFile-x.x.x-win-x64.exe` | 极简临时讲课/多机拷贝：仅一个 `.exe` 文件，双击直接打开白板与展台（数据自动保存在同目录 `data\`） |
| 🧩 **ClassIsland 插件** | `OhiBoard.ClassIslandPlugin-x.x.x.cipx` | 可选：在 ClassIsland「本地安装插件」导入，启用 WS/HTTP 实时课表、精确时间偏移同步与全屏自动隐藏规则 |

> 安装/打开后即可直接全屏书写；点击右侧边栏按钮、底部边缘上滑或抬起高拍仪展臂即可丝滑切换展台。详细操作手势、快捷键与课堂技巧请参阅 [**用户使用指南**](docs/user-guide.md)。

## 📚 文档中心

| 文档 | 内容说明 |
| :--- | :--- |
| 📖 [**用户使用指南**](docs/user-guide.md) | 触屏手势、快捷键、可视化工具栏布局、`.ohib` 自动保存与文件库、ClassIsland 互联配置 |
| 🛠️ [**开发者指南**](docs/development.md) | 环境准备、仓库目录结构、各子项目编译打包流程、调试技巧与贡献规范 |
| 🏛️ [**技术架构说明**](docs/architecture.md) | O(1) 渲染管线、1€ 微消抖算法、Media Foundation 采集线程模型、根目录零 DLL 原理、三层互联协议 |
| 🧩 [**插件开发指南**](docs/plugin-dev.md) | `IOhiBoardPlugin` / `IOhiBoardPluginContext` 完整 API 文档、从零开发示例与打包部署 |
| 📦 [**`.ohib` 文件格式规范**](docs/ohib-format.md) | 开放式 ZIP + JSON 多页板书容器结构、矢量点位压缩编码与第三方解析说明 |

## 🧩 插件扩展生态（Plugin SDK v2.0）

OhiBoard 自 v1.10.00-20261229 起提供参考 **ClassIsland** 开放理念设计的 **Plugin SDK v2.0**，支持白板完整读写、展台取帧、底部工具栏快捷按钮、顶部 HUD 实时组件、系统设置独立设置页、全局快捷键与命令总线：

- **一键安装插件**：在 **系统设置 → 插件扩展** 点击 **「安装插件 (.ohip / .dll)」** 即可直接导入 `.ohip` / `.zip` 插件包或单文件 `.dll` 并热重载生效。
- **官方示例插件**：参阅 [`samples/OhiBoard.SamplePlugin`](samples/OhiBoard.SamplePlugin)（完整演示 `OhiBoardPluginBase`、底栏按钮、顶栏 HUD、独立设置页与配置持久化），5 分钟即可上手开发自己的课堂插件！

## 📂 仓库目录结构

```text
OhiBoard/
├── OhiBoard/                    # 主程序（.NET 10 WPF 无限白板 + 展台 + 插件宿主）
├── OhiDesktop/                  # 教室桌面悬浮快捷栏（自定义应用 + 居中白板开关 + 此电脑 + 实时 U 盘检测与安全弹出）
├── OhiBoard.ClassIslandPlugin/  # ClassIsland 2.x 官方兼容插件（.cipx + WS/HTTP 桥接）
├── CustomOneKeyStart/           # Windows 服务：凌阳 UVC 展台抬臂/合臂检测与自启
├── OhiBoardInstaller/           # 高 DPI 安装向导、分层打包脚本与根目录零 DLL 启动器
├── samples/
│   └── OhiBoard.SamplePlugin/   # 官方 OhiBoard 插件开发模板与完整示例
└── docs/                        # 架构设计、开发指南、插件 SDK 文档与 .ohib 格式规范
```

## 🔧 本地构建

需要 **Windows 10/11 x64** 与 **.NET 10 SDK**：

```powershell
# 一键构建全部发行产物（标准安装版 Setup + 绿色便携版 ZIP + 单文件版 EXE + ClassIsland .cipx）
powershell -ExecutionPolicy Bypass -File OhiBoardInstaller\build_release_all.ps1

# 或单独编译官方示例插件
dotnet build samples\OhiBoard.SamplePlugin\OhiBoard.SamplePlugin.csproj -c Release
```

> 更多构建细节、离线运行时打包与调试技巧请查阅 [**docs/development.md**](docs/development.md)。

## 📄 开源协议

本项目基于 [**Apache License 2.0**](LICENSE) 开源；内置开源组件与模型归属：
- 矢量图标：[Lucide Icons](https://lucide.dev)（ISC / MIT License）
- 离线智能识纸四角定位模型：[DocsaidLab/DocAligner](https://github.com/DocsaidLab/DocAligner)（Apache-2.0 License）
- 离线文档方向分类模型：[PaddleOCR PP-LCNet_x1_0_doc_ori](https://github.com/PaddlePaddle/PaddleOCR)（Apache-2.0 License）
- 本地推理引擎：[ONNX Runtime](https://github.com/microsoft/onnxruntime)（MIT License）
