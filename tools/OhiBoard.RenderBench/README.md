# OhiBoard.RenderBench — 独立 GPU 白板渲染基准与原型

面向 **OhiBoard 低延迟白板渲染开发计划（阶段 0 & 阶段 1）** 的独立 Windows 基准与原型项目。本工具**不进入 `OhiBoard` 默认发行打包范围**，默认使用系统临时目录输出报告，绝不读写用户的真实板书、自动备份或配置文件。

## 对比后端

| 后端 | 实现 | 说明 |
|---|---|---|
| `Wpf` (A) | 现有 `InfiniteBoardCanvas` + 512px 空间瓦片 | WPF Retained Visual 对照组 |
| `D2D` (B) | 现有 `NativeD2DBoardRenderer` + `D3DImage` | 经 D3D9Ex 共享纹理桥接至 WPF |
| `SwapChain` (C) | **独立渲染线程 + Vortice.Windows (D3D11 + Direct2D 1.1 + DXGI `FLIP_DISCARD`)** | 可等待交换链（默认 `MaximumFrameLatency=1`，支持 `-IncludeLatency2` 对照 `L=2`），完全绕过 D3D9Ex、`D3DImage` 与逐笔强制 `Flush`，支持 3 帧延后 D3D11 GPU Timestamp Query |

## 新增依赖与许可（仅限本实验项目）

- `Vortice.Direct3D11` `3.9.0` — MIT License
- `Vortice.Direct2D1` `3.9.0` — MIT License
- `Vortice.DXGI` `3.9.0` — MIT License

## 复现命令（仓库根目录执行）

```powershell
# 1. 编译主程序与独立基准原型
dotnet build OhiBoard/OhiBoard.csproj -c Release -r win-x64
dotnet build tools/OhiBoard.RenderBench/OhiBoard.RenderBench.csproj -c Release -r win-x64

# 2. 运行阶段 0 笔迹点数边界与分段复用测试（24..512pt + 真正取消 + 5000pt + 撤销重做）
powershell -ExecutionPolicy Bypass -File tools/OhiBoard.RenderBench/run.ps1 -TestBoundaries

# 3. 运行阶段 1 三后端轮换对照（ABC / BCA / CAB，独立进程，内部画布统一 2560x1440）
powershell -ExecutionPolicy Bypass -File tools/OhiBoard.RenderBench/run.ps1 -Backends Wpf,D2D,SwapChain -Runs 3

# 4. 完整 30 秒持续交互验收（含 MaximumFrameLatency=2 对照组）
powershell -ExecutionPolicy Bypass -File tools/OhiBoard.RenderBench/run.ps1 -Backends Wpf,D2D,SwapChain -Runs 3 -DurationSec 30 -IncludeLatency2
```

## 输出产物

运行结束后在输出目录（默认 `%TEMP%\OhiBoard_RenderBench_<timestamp>\`）生成：
- `csv\<Backend>_r<n>_<Scenario>.csv`：逐事件/逐帧分段遥测原始数据
- `run_<Backend>_r<n>.json`：每轮独立进程的完整硬件环境与分场景统计
- `summary.json`：跨轮次中位数汇总 JSON
- `comparison.md`：按场景与后端排版的 Markdown 对照表
