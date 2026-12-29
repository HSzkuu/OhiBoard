# OhiBoard 插件开发指南（Plugin SDK v2.0）

OhiBoard 自 **v1.10.00-20261219** 起全面升级为参考 **ClassIsland** 开放架构设计的 **Plugin SDK v2.0**：
- 支持 **`OhiBoardPluginBase` + `[OhiBoardPlugin]` 声明式入口**（同时 100% 向后兼容 `IOhiBoardPlugin`）；
- 开放六大核心服务：**`Board`（白板完整读写与矢量绘笔）**、**`Camera`（展台控制与实时取帧）**、**`Ui`（百宝箱/底栏按钮/顶栏 HUD/独立设置页/全局快捷键/命令总线）**、**`ClassIsland`（实时课表与同步时钟）**、**`Hardware`（跨厂商 CPU/GPU 性能画像）**、**`Storage`（插件隔离配置持久化与日志）**；
- 支持 **`.ohip`（ZIP 插件包）** 与 **`.dll`** 在「设置 → 插件扩展」一键图形化安装与热重载。

---

## 1. 快速开始（5 分钟编写插件）

仓库已提供可直接编译运行的官方示例插件：[`samples/OhiBoard.SamplePlugin`](../samples/OhiBoard.SamplePlugin)。

### 步骤 1：新建 `.NET 10` WPF 类库项目

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0-windows</TargetFramework>
    <UseWPF>true</UseWPF>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <EnableDynamicLoading>true</EnableDynamicLoading>
  </PropertyGroup>

  <ItemGroup>
    <!-- 源码同仓开发时使用 ProjectReference；独立开发直接引用 OhiBoard\core\OhiBoard.dll -->
    <Reference Include="OhiBoard">
      <HintPath>C:\Program Files\OhiBoard\core\OhiBoard.dll</HintPath>
      <Private>false</Private>
      <ExcludeAssets>runtime</ExcludeAssets>
    </Reference>
  </ItemGroup>

  <ItemGroup>
    <None Update="plugin.json">
      <CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>
    </None>
  </ItemGroup>
</Project>
```

> **注意**：引用 `OhiBoard.dll` 时务必设置 `<Private>false</Private>`，避免把主程序 DLL 复制进插件包。

### 步骤 2：编写 `plugin.json`

```json
{
  "id": "com.yourname.hello-tool",
  "name": "我的课堂扩展",
  "version": "1.0.0",
  "author": "YourName",
  "description": "演示底栏按钮、顶栏 HUD 组件与独立设置页。",
  "entryAssembly": "MyOhiBoardPlugin.dll",
  "minApiVersion": "2.0.0"
}
```

### 步骤 3：继承 `OhiBoardPluginBase` 并使用开放服务

```csharp
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using OhiBoard.Plugins;

namespace MyOhiBoardPlugin;

[OhiBoardPlugin("com.yourname.hello-tool", "我的课堂扩展", "1.0.0", "YourName", "底栏快捷按钮 + 顶栏 HUD + 独立设置页")]
public sealed class HelloPlugin : OhiBoardPluginBase
{
    public override void OnLoad(IOhiBoardPluginContext ctx)
    {
        // 1. 注入白板底部主工具栏按钮
        ctx.Ui.RegisterDockButton(new PluginDockButtonRegistration
        {
            Id = "hello.dock",
            Label = "示例",
            IconKind = "Sparkles",
            OnClick = () =>
            {
                var snap = ctx.ClassIsland.LatestSnapshot;
                ctx.Ui.ShowToast($"精确时间：{ctx.ClassIsland.GetExactLocalTime():HH:mm:ss} · 当前课程：{snap.CurrentSubjectName}");
            }
        });

        // 2. 注入顶部 HUD 实时信息组件（白板与展台均可见，默认穿透不挡书写）
        ctx.Ui.RegisterHudWidget(new PluginHudRegistration
        {
            Id = "hello.hud",
            Title = "状态徽章",
            IsInteractive = false,
            CreateView = () => new TextBlock { Text = "● 插件已就绪", Foreground = System.Windows.Media.Brushes.LightGreen, FontSize = 11 }
        });

        // 3. 向 OhiBoard「系统设置」侧栏注册插件专属独立设置页
        ctx.Ui.RegisterSettingsPage(new PluginSettingsPageRegistration
        {
            Id = "hello.settings",
            Title = "我的扩展设置",
            IconKind = "Sparkles",
            CreatePage = () => new TextBlock { Text = "这里可以放置任意 WPF 设置控件！" }
        });

        // 4. 注册快捷键与命令总线
        ctx.Ui.RegisterShortcut(Key.F9, ModifierKeys.Control, () => ctx.Board.AddPage());
        ctx.Ui.RegisterCommand("hello.ping", _ => ctx.Ui.ShowToast("Pong!"));
    }
}
```

### 步骤 4：打包为 `.ohip` 或直接安装

- **一键安装包（推荐，类似 ClassIsland `.cipx`）**：将 `plugin.json` + 插件 `.dll`（及第三方依赖）打包为 ZIP 并改后缀为 `.ohip`，在 OhiBoard **「更多 → 系统设置 → 插件扩展 → 安装插件 (.ohip / .dll)」** 选择即可自动解压并热加载。
- **开发者调试目录**：直接复制到 `%LOCALAPPDATA%\OhiBoard\plugins\<PluginFolder>\`，点击「重新扫描」立即生效。

---

## 2. Plugin SDK v2.0 开放服务总览

| 服务 (`IOhiBoardPluginContext`) | 核心能力 |
| :--- | :--- |
| **`Board` (`IBoardService`)** | 读写当前页、切换/新建/清空页面、撤销/重做、重置视角、切换工具/笔色/荧光色/笔刷/粗细/背景底纹、**程序化写入矢量 `StrokeItem`**、贴图、导出渲染位图、静默保存 `.ohib` |
| **`Camera` (`ICameraService`)** | 控制展台显隐与分屏、获取当前展台实时帧 `BitmapSource`、触发智能「识纸」满屏、旋转 90°、拍照 |
| **`Ui` (`IUiExtensionService`)** | 百宝箱瓷砖 (`RegisterToolTile`)、底部主工具栏按钮 (`RegisterDockButton`)、顶部 HUD 组件 (`RegisterHudWidget`)、**独立设置页 (`RegisterSettingsPage`)**、顶层悬浮组件 (`AddOverlayWidget`)、快捷键 (`RegisterShortcut`)、**插件间命令总线 (`RegisterCommand` / `InvokeCommand`)**、轻提示 (`ShowToast`) |
| **`ClassIsland` (`IClassIslandInfoService`)** | 读取实时课表快照 (`LatestSnapshot`)、获取已同步 ClassIsland 偏移的精确本地时间 (`GetExactLocalTime`)、订阅课表变化事件 (`SnapshotUpdated`) |
| **`Hardware` (`IHardwareProfileService`)** | 获取跨厂商 CPU/DXGI GPU 硬件画像 (`Profile`) 与当前生效的渲染调优参数 (`ActiveTuning`) |
| **`Storage` (`IPluginStorageService`)** | 按插件 ID 隔离的 `%LOCALAPPDATA%\OhiBoard\plugin-configs\<id>\` JSON 配置存取 (`LoadConfig<T>` / `SaveConfig<T>`) 与结构化日志 (`LogInfo` / `LogError`) |

### 全局事件（`IOhiBoardPluginContext`）
- `PageChanged(int pageIndex)`
- `CameraVisibilityChanged(bool isVisible)`
- `ToolChanged(BoardTool tool)`
- `BoardContentChanged()`
- `ClassIslandSnapshotChanged(ClassIslandSnapshot snapshot)`

---

## 3. 可用内置 Lucide 图标 (`IconKind`)

`Sparkles`、`Puzzle`、`Pencil`、`Highlighter`、`Eraser`、`Hand`、`Shapes`、`Palette`、`LayoutGrid`、`Camera`、`ImagePlus`、`Timer`、`Shuffle`、`Ruler`、`Crosshair`、`Sun`、`PanelTop`、`Columns2`、`Scan`、`Save`、`FolderOpen`、`Download`、`RotateCw`、`RotateCcw`、`ZoomIn`、`ZoomOut`、`Settings`、`SlidersHorizontal`、`Copy`、`Trash2`、`Plus`、`Minus`、`X`。
