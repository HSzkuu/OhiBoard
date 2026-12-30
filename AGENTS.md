# OhiBoard Project Guidelines (`AGENTS.md`)

This document defines mandatory engineering, UX, and architecture rules for all contributors and AI coding agents working on OhiBoard.

---

## 1. Core Priority #1 — Writing Smoothness (`书写流畅度始终为第一优先级`)

- **Every architectural decision prioritizes ultra-low-latency, zero-stutter ink & touch/stylus writing.**
- **Never block the UI / input thread**:
  - Zero synchronous disk I/O on touch/stylus/ink paths.
  - Debug logging (`OhiBoardDebugLogger`) must remain lock-free (`ConcurrentQueue` + `BelowNormal` background writer) with a single `volatile bool` check (0 allocations) when disabled.
  - Background update checks (`UpdateService`) must run asynchronously after startup delay (8s+).
  - Live FPS HUD (`CompositionTarget.Rendering`) must ONLY subscribe when enabled and immediately unsubscribe when disabled.
- **No `DropShadowEffect` on permanent/animated UI**: software blur shadows severely degrade frame pacing across integrated and low-power GPUs.
- **Keep GPU ink acceleration intact**:
  - Active live strokes flush synchronously within the monitor-adaptive budget (`2.5ms` on `>=120Hz`, `4.0ms` on `60Hz`, `5.5ms` on UltraLight) so MIL composites them in the current VSync frame.
  - Committed strokes use `BitmapCache` with VRAM-safe scaling (`CommittedCacheMaxDimPx`) so full-board handwriting remains O(1).
  - Never use WPF `RenderTargetBitmap` to benchmark GPU performance — `RenderTargetBitmap` runs single-threaded CPU software rasterization (`MilCore`).

---

## 2. User-Facing UI Copy Principle (`面向终端用户，精简克制`)

- **Users are classroom teachers, NOT developers.**
- Keep all in-app labels, settings, checkboxes, dropdowns, and dialogs **short, plain, and self-explanatory** (2–8 Chinese characters where possible).
- **Do NOT put developer jargon, architecture manifestos, protocol names (`WS/HTTP/IPC`, `QSV/VCN/NVDEC`, `SHA-256`, `jsDelivr`, `ReadyToRun`, `BitmapCache`, `异步后台落盘`), or multi-line explanatory paragraphs inside the UI.**
- All architecture rationale, technical details, and internal guidelines belong strictly in `AGENTS.md` and `docs/`.

---

## 3. All-Configuration, All-Resolution & Native Refresh-Rate Adaptation

- **Never assume 4K or 60Hz.** Optimize for every configuration:
  - Resolutions: `720p / 768p / 1080p / 1440p / 4K` and all DPI scales (`100%–200%+`).
  - Refresh rates: **`30Hz–240Hz+` continuous adaptation** (including `29.97Hz / 30Hz / 50Hz / 59.94Hz / 60Hz / 75Hz / 90Hz / 120Hz / 144Hz / 165Hz / 240Hz+`, HDMI 1.4 4K@30Hz, projectors, and mixed multi-monitor setups like 60Hz primary + 30Hz extended). Never clamp display Hz up to 60Hz, and never demote PC performance tier just because a monitor runs at 30Hz.
  - Hardware: low-power dual/quad-core CPUs (Celeron/Pentium/Athlon/old i3), mainstream Intel/AMD iGPUs, and discrete NVIDIA / AMD Radeon / Intel Arc GPUs, plus software renderer fallback.
- **Never lock WPF transition animations to 60 FPS**:
  - `App.xaml.cs` overrides `Timeline.DesiredFrameRateProperty` using the monitor's native `EnumDisplaySettings` refresh rate (`[24, 360]`).
  - Individual animations (`ShowCameraStage` / `HideCameraStage`) follow the window's active monitor refresh rate (`MonitorFromWindow`) and remain time-driven so 30Hz displays maintain exact animation duration.
- **6-Stage Real-Algorithm Benchmark (`OhiBoardBenchmarkEngine`)**:
  - Evaluates (1) Live Ink 1-Euro + Bezier hot path, (2) 500-stroke vector build + partial eraser sweep, (3) Real DirectX GPU `RenderCapability.Tier` + live `CompositionTarget` compositing + DXGI adapter, (4) Camera frame copy + tile motion + Laplacian focus, (5) `PaperAutoFitDetector` vision, and (6) Multi-core compute + `.ohib` ZIP compression.

---

## 4. Unified Directory Layout (`根目录零 DLL` + 同级 `data\`)

- **Zero loose DLLs in installation root**:
  ```text
  <InstallRoot>/
  ├── OhiBoard.exe          # Thin native launcher (sets DOTNET_ROOT -> runtime\)
  ├── OhiDesktop.exe        # Optional classroom desktop dock
  ├── Uninstall.exe         # Standard installed edition only
  ├── core/                 # OhiBoard.dll, OhiDesktop.dll, deps/runtimeconfig
  ├── data/                 # ALL user/runtime data (sibling of core\, NO AppData writes!)
  │   ├── config/           # settings.json, ohidesktop.json, roster.txt, bridge_port.txt
  │   ├── logs/             # OhiBoard_debug_yyyyMMdd.log, OhiBoard_crash.log
  │   ├── plugins/          # User-imported plugins
  │   ├── plugin-configs/   # Per-plugin persistent storage
  │   └── updates/          # Downloaded update staging & helper scripts
  ├── libs/                 # Third-party NuGet DLLs (probed via ModuleInitializer)
  ├── plugins/              # Built-in / drop-in third-party plugins
  ├── runtime/              # Lean .NET 10 WindowsDesktop runtime + patched apphost
  ├── service/              # CustomOneKeyStart arm-lift auto-start service
  └── docs/                 # User guide
  ```
- **Permissions**: `OhiBoardInstaller` grants `BUILTIN\Users` (`*S-1-5-32-545:(OI)(CI)M`) on `data\` and `plugins\` so standard non-admin accounts can write directly even under `C:\Program Files\OhiBoard\`.
- **Fallback**: Fall back to `%LOCALAPPDATA%\OhiBoard` ONLY when `<InstallRoot>\data\` is on read-only media. Migrate legacy AppData / `config\` automatically on first launch.

---

## 5. China-Network Auto-Updater Protocol (`UpdateService`)

- Manifest (`update.json`) is hosted in repo root and fetched via fast China CDNs (`fastly/gcore/testingcf.jsdelivr.net`) and GitHub proxy mirrors (`ghfast.top`, `gh-proxy.com`, `ghproxy.net`, `mirror.ghproxy.com`, `gh.llkk.cc`) before falling back to GitHub API.
- Downloads race/probe mirrors, reject HTML error pages (`text/html`), verify **SHA-256** against `update.json`, and fail over automatically on any error or hash mismatch.
- Edition-aware self-update supports `Installed` (Setup), `Portable` (ZIP update preserving `data\` and user `plugins\`), and `SingleFile` (atomic EXE swap).

---

## 6. Versioning Policy (`x.xx.xx-hash`)

- Format: **`MAJOR.MINOR.PATCH-<git 短 hash>`** (2-digit zero-padded `MINOR` and `PATCH`), starting at **`1.20.00`**:
  - `MAJOR` (`x`): 整体较大修改（重大架构重写或破坏性升级）
  - `MINOR` (`xx`): 大功能（如新核心模块、主要引擎升级）
  - `PATCH` (`xx`): Bugfix 与小功能迭代（日常修复、细节优化）
  - `-hash`: Git 提交短 hash（7 位），由构建自动生成；无 Git 环境回退为 `local`
- In `OhiBoard.csproj`: `<Version>` is `x.xx.xx` (e.g. `1.20.00`); the `SetGitHashVersion` target computes `InformationalVersion = $(Version)-$(GitHash)` at build time (with `<IncludeSourceRevisionInInformationalVersion>false</IncludeSourceRevisionInInformationalVersion>`), and `<AssemblyVersion>`/`<FileVersion>` are `MAJOR.MINOR.PATCH.0`.
- `UpdateService.CurrentVersionString` reads `AssemblyInformationalVersionAttribute` as the single source of truth; `UpdateService.IsNewerVersion` compares `(Major, Minor, Patch)` numerically only — hash suffix is informational and never ordered (backward-compatible with legacy `1.8.0`/`1.9.0`/date-stamped builds).

---

## 7. Build & Verification Checklist

1. Build all 4 packages via `powershell -ExecutionPolicy Bypass -File OhiBoardInstaller\build_release_all.ps1` (also refreshes `update.json` with SHA-256 hashes).
2. Always smoke-test `OhiBoard\dist-clean\OhiBoard.exe` after XAML/code edits and verify `Responding=True` and zero `OhiBoard_crash.log` in `dist-clean\data\logs\`.
3. Never push to GitHub or publish a Release unless explicitly requested by the user.
