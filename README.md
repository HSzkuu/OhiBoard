# OhiBoard

**OhiBoard** 是一款面向教室一体机打造的高性能 **无限白板 + 高拍实物展台 + ClassIsland 2.x 深度互联** 教学套件（`.NET 10` WPF + ReadyToRun，专为 9 代低压 i5 / Intel 核显 4K@60Hz 深度优化）。

## 项目结构

```text
OhiBoard/
├── OhiBoard/                    # 主程序（.NET 10 WPF 无限白板 + Media Foundation 高拍展台 + ClassIsland IPC）
├── OhiBoard.ClassIslandPlugin/  # ClassIsland 2.x 原生插件（.cipx）：顶栏快捷组件、自动化行动、原生隐藏规则
├── CustomOneKeyStart/           # 独立 Windows 服务：凌阳 UVC 展台抬臂/合臂硬件检测与自定义自启
└── OhiBoardInstaller/           # 高 DPI 适配 Windows 安装向导与极速根目录启动器
```

## 核心特性

### 1. 无限白板（专为 4K@60Hz 低功耗一体机优化）
- **无限画布与多指书写**：单指/多指同时书写、双指捏合漫游缩放（可在设置开关）、手掌/三指并拢自动局部橡皮擦。
- **单次 GPU 硬件平铺底纹**：自定义 2D HSV 调色盘任意颜色 + 6 种底纹（无底纹 / 方格 / 点阵 / 米字格 / 四线格 / 坐标系）。
- **零卡顿 O(1) 保留图层书写引擎**：落笔按微段增量绘制、抬笔独占 GPU `DrawingVisual`（不重画整页）、双指漫游缩放仅更新 GPU `MatrixTransform`，静置 CPU 占用 `0.0ms`。
- **6 种 Procreate 风格笔触（白板 + 展台通用）**：钢笔（速度压感笔锋）、毛笔（书法粗细收锋）、单线（均匀矢量）、粉笔（确定性干湿颗粒）、铅笔（6B 石墨素描）、虚线（支持手绘与几何图形辅助线）。
- **16:9 实时页面缩略图画廊**：支持多页管理、一键复制/删除页面、插入本地图片、`Ctrl+V` 直接粘贴截图，一键导出当前屏 / 本页 / 全册 PNG。
- **课堂百宝箱**：悬浮计时器/倒计时、随机点名/抽号器（支持自定义 `roster.txt` 名单）、互动教学直尺、激光笔、聚光灯、教学遮幕、2/4 分屏多图对比。

### 2. 手势秒唤高拍展台
- **对称边缘手势**：屏幕右侧左滑/点击拉手，或底部边缘上滑即可秒切展台与返回白板（动画方向与手势完全一致）。
- **零依赖原生 Media Foundation 采集**：优先高帧率 30fps MJPEG、自动硬件解码转换、三缓冲零锁竞争上屏，支持分辨率切换、亮度/对比度/曝光/对焦调节、拍照相册、定格、旋转镜像、一键贴入无限白板批注。
- **展台抬臂自启直达展台**：支持 `--camera` 参数，配合 `CustomOneKeyStart` 服务在展开高拍展台时自动拉起并直达展台画面。

### 3. ClassIsland 原版双向深度互联（官方 2.0.x / 2.1.x 完全兼容）
- **OhiBoard 端（官方 NuGet `ClassIsland.Shared.IPC` 客户端）**：完全基于官方 `ClassIsland.Shared.IPC` 构建（无任何第三方魔改依赖），优先直连官方 ClassIsland 2.x 管道 `ClassIsland.IPC.v2.Server`（并自动回退兼容 1.x `ClassIsland.IPC.Server`），在白板与展台左上角显示实时时间/日期，右上角显示当前课程、下课/上课倒计时与下节预告（点击穿透，不干扰书写）。
- **ClassIsland 插件端（`OhiBoard.ClassIslandPlugin.cipx`，`apiVersion: 2.0.0.0`，兼容官方 2.0.x / 2.1.x）**：
  - 顶栏快捷组件：**白板 / 展台** 一键启动；
  - 原生自动化行动：**打开 OhiBoard 白板** / **打开 OhiBoard 展台**；
  - 原生隐藏规则（`ohiboard.isRunning`）+ 后台状态主动通知服务：在 ClassIsland 规则隐藏中添加后，即使安全软件弹窗抢焦点也能稳定隐藏 ClassIsland。

## 本地编译

### 1. 编译 OhiBoard 主程序（.NET 10 SDK）
```powershell
dotnet publish OhiBoard\OhiBoard.csproj -c Release -r win-x64 --self-contained true -p:PublishReadyToRun=true -o OhiBoard\dist-net10-win-x64
```

### 2. 编译 ClassIsland 插件（生成 `.cipx`）
```powershell
dotnet build OhiBoard.ClassIslandPlugin\OhiBoard.ClassIslandPlugin.csproj -c Release
# 输出：OhiBoard.ClassIslandPlugin\cipx\OhiBoard.ClassIslandPlugin.cipx
```

### 3. 编译抬臂自启服务与 Windows 安装包
```cmd
cd CustomOneKeyStart && build.bat
cd ..\OhiBoardInstaller && build_installer.bat
```

## License

[MIT License](LICENSE)
