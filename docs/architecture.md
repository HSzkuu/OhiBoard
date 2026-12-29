# OhiBoard 技术架构说明

本文档深入介绍 OhiBoard 为 **9 代低压 i5 / Intel 核显 4K@60Hz 教室一体机** 所做的核心工程设计与性能优化。

---

## 1. 无限白板 O(1) 保留图层 GPU 渲染引擎

传统的 WPF `InkCanvas` 或每帧重绘全部 `Path` 的方案，在 4K 屏幕上写到几百笔后就会明显掉帧。[`InfiniteBoardCanvas.cs`](../OhiBoard/Controls/InfiniteBoardCanvas.cs) 采用**多层分离的 `DrawingVisual` 保留视觉树**：

```mermaid
flowchart TB
    Root["InfiniteBoardCanvas (VisualHost)"]
    Bg["1. BgVisual<br/>纯色 + GPU TileBrush 单次平铺底纹"]
    World["2. WorldTransformVisual (MatrixTransform)<br/>双指漫游/缩放仅修改矩阵，零重绘！"]
    ImgLayer["2a. ImageVisuals (贴图与展台快照)"]
    StaticLayer["2b. StaticStrokeVisuals<br/>每条落定笔迹独占独立 DrawingVisual"]
    LiveLayer["2c. LiveStrokeChunks (64点分块)<br/>书写中仅增量追加当前末端小块 O(1)"]
    HudLayer["3. OverlayVisual<br/>激光笔衰减轨迹 / 局部橡皮光标 / 选框"]

    Root --> Bg
    Root --> World
    Root --> HudLayer
    World --> ImgLayer
    World --> StaticLayer
    World --> LiveLayer
```

### 关键优化点
1. **书写阶段 O(1) 分块提交**：每 64 个点固化为一个不可变 `DrawingVisual` 块，避免单条长笔迹持续触发整条几何重建，同时支持真多指并发书写。
2. **双指漫游与缩放零重绘**：平移/缩放只更新 `WorldTransformVisual` 的 GPU `MatrixTransform`，即使画布上有 2000+ 笔迹依然稳锁 60fps。
3. **1€ 速度自适应微消抖（`MicroStabilizer`）**：
   - 慢速小字书写时过滤触屏传感器 ±1–2px 抖动，消除毛刺；
   - 快速运笔自动放宽截止频率实现 <1px 延迟；
   - 检测到 >65° 急转折角时立即放行原始点，保证汉字折钩、锐角 100% 忠实还原。
4. **Windows Ink 手势死区解除**：在 `MainWindow.WndProc` 拦截 `WM_TABLET_QUERYSYSTEMGESTURESTATUS` 返回 `0x00198119`，禁用长按圈、笔尖点击延迟与系统轻扫，彻底根治小范围写字丢笔迹。
5. **双指优先平移滞回（Pan-First Hysteresis）**：双指拖动时要求扩散距离同时超过绝对阈值（30px）、比例阈值（14%）与累计平移比（0.55×），杜绝平移时误触发缩放。

---

## 2. 零依赖原生 Media Foundation 4:3 展台管线

[`MediaFoundationCamera.cs`](../OhiBoard/Hardware/MediaFoundationCamera.cs) 直接通过 COM Interop 调用 Windows Media Foundation（不依赖 OpenCV / AForge / FFmpeg）：

- **单 MTA 线程生命周期**：所有 `IMFMediaSource` / `IMFSourceReader` / `IMFSample` 在同一 MTA 采集线程创建、读取与释放，彻底规避 WPF STA 线程跨套间 `E_NOINTERFACE` 异常。
- **4:3 原生纵横比优先**：`PickBestResolution` 优先锁定与请求比例（默认 `1600×1200` 4:3）一致的 ≥20fps MJPEG/硬件解码流，避免 4:3 A4 展台被误裁成 16:9。
- **三缓冲无锁交换 + 按需呈现**：
  - 采集线程写入 `_writeBuf` → 极短锁内交换指针至 `_readyBuf` → `DispatcherPriority.Render` 交换至 `_displayBuf` 并拷贝进 `WriteableBitmap`。
  - 切回白板或执行滑出过渡动画前，立即调用 `PausePresentationForTransition()` 停止 UI 线程锁帧上传，消除 4K 画面过渡掉帧与闪烁。
- **展台 360° 旋转笔迹随动**：`VideoImage` 与透明 `CamInkCanvas` 共同嵌套在 `CameraTransformLayer` 内共享 `Scale + Rotate + Translate` 变换，无论缩放、镜像还是自由旋转任意角度，批注笔迹与试卷画面始终像素级锁定。

---

## 3. 根目录零 DLL 分层部署架构

为了兼顾绿色清爽目录与零环境依赖，安装程序与便携版采用**四层隔离结构**：

1. 根目录仅保留原生 C# 启动器 `OhiBoard.exe`（零 DLL）。
2. `pack_payload.ps1` 自动修补 `runtime\OhiBoard.exe`（.NET 10 apphost）内嵌入口路径为 `../core/OhiBoard.dll`。
3. `OhiBoard.dll` 的 `[ModuleInitializer]`（[`App.xaml.cs`](../OhiBoard/App.xaml.cs)）在 WPF 初始化前向 `AssemblyLoadContext.Default.Resolving` 注册探测路径，自动从 `../libs/` 与 `../core/` 解析所有第三方程序集。
4. `plugins\` 目录与 `%LOCALAPPDATA%\OhiBoard\plugins\` 由 `PluginManager` 独立扫描加载。

---

## 4. ClassIsland 2.x 三层高可靠互联

教室场景下常存在 UAC 提权差异导致命名管道跨权限阻断，[`ClassIslandBridge.cs`](../OhiBoard/Services/ClassIslandBridge.cs) 与 [`OhiBoardLocalBridgeServer.cs`](../OhiBoard.ClassIslandPlugin/Services/OhiBoardLocalBridgeServer.cs) 协同提供三层自动降级：

1. **Layer 1 — 本地 WebSocket 推送 (`ws://127.0.0.1:41952/ws`)**：毫秒级实时推送课表/状态/倒计时，完全免疫 UAC 权限隔离。
2. **Layer 2 — 本地 HTTP JSON (`http://127.0.0.1:41952/api/status`)**：WS 异常中断时的平滑保底轮询。
3. **Layer 3 — 官方 `ClassIsland.Shared.IPC` 管道直连**：未安装插件时直接连接官方 ClassIsland 2.x 管道 `ClassIsland.IPC.v2.Server`（兼容 1.x）。

---

## 5. 隔离式插件宿主（`PluginManager`）

[`PluginManager.cs`](../OhiBoard/Plugins/PluginManager.cs) 为每个插件创建独立的 `isCollectible: true` 的 `PluginLoadContext`：
- 宿主接口程序集 `OhiBoard` 与 WPF 框架自动回落共享至 `AssemblyLoadContext.Default`，确保插件实现的 `IOhiBoardPlugin` 类型与宿主完全一致；
- 插件自有第三方依赖通过 `AssemblyDependencyResolver` 就近隔离解析，避免版本冲突；
- 每个插件的 `OnLoad`、`OnClick`、`OnUnload` 均带异常隔离保护，单个插件出错不会影响课堂主程序稳定性。
