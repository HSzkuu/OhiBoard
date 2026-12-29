# OhiBoard 插件开发指南

OhiBoard 自 **v1.8.0** 起内置轻量级 `.NET 10` 插件宿主，任何开发者都可以用极少代码为「课堂百宝箱」添加工具瓷砖、在白板/展台上方挂载自定义悬浮教学组件、或向无限白板插入动态生成的教学内容（如函数图像、化学分子式、随机题目卡片等）。

---

## 1. 快速开始（5 分钟编写第一个插件）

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
    <!-- 源码同仓开发时使用 ProjectReference；独立仓库可直接引用 OhiBoard\core\OhiBoard.dll -->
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

> **注意**：引用 `OhiBoard.dll` 时务必设置 `<Private>false</Private>`，避免把主程序 DLL 复制进插件目录。

### 步骤 2：编写 `plugin.json`（推荐）

```json
{
  "id": "com.yourname.hello-tool",
  "name": "我的课堂小工具",
  "version": "1.0.0",
  "author": "YourName",
  "description": "在课堂百宝箱添加一个一键弹窗提示工具。",
  "entryAssembly": "MyOhiBoardPlugin.dll"
}
```

### 步骤 3：实现 `IOhiBoardPlugin`

```csharp
using OhiBoard.Plugins;

namespace MyOhiBoardPlugin;

public sealed class HelloPlugin : IOhiBoardPlugin
{
    private IOhiBoardPluginContext? _ctx;

    public string Id => "com.yourname.hello-tool";
    public string Name => "我的课堂小工具";
    public string Version => "1.0.0";
    public string Author => "YourName";
    public string Description => "在课堂百宝箱添加一个一键提示工具。";

    public void OnLoad(IOhiBoardPluginContext context)
    {
        _ctx = context;
        context.RegisterToolTile(new PluginToolRegistration
        {
            Id = "hello-action",
            Title = "打个招呼",
            Description = "显示当前白板页数与笔迹数",
            IconKind = "Sparkles",
            AccentHex = "#2563EB",
            BadgeBackgroundHex = "#EFF6FF",
            OnClick = () =>
            {
                var info = context.GetBoardInfo();
                context.ShowToast($"你好！当前位于第 {info.CurrentPageIndex + 1}/{info.PageCount} 页，共 {info.CurrentPageStrokeCount} 笔。");
            }
        });
    }

    public void OnUnload()
    {
        // 清理自定义定时器、悬浮组件或非托管资源
        _ctx = null;
    }
}
```

### 步骤 4：编译与安装

```powershell
dotnet build -c Release
```

将编译输出的插件文件夹（包含 `plugin.json`、`MyOhiBoardPlugin.dll` 及插件自有的第三方 DLL）放入以下任一目录：

- **用户插件目录（推荐，免管理员权限）**：`%LOCALAPPDATA%\OhiBoard\plugins\<你的插件文件夹>\`
- **程序内置插件目录**：`<OhiBoard安装目录>\plugins\<你的插件文件夹>\`

随后在 OhiBoard 中打开 **「更多 → 系统设置 → 插件扩展」**，点击 **「重新扫描」** 即可立刻热加载生效，无需重启软件！

---

## 2. 插件 SDK API 参考

### `IOhiBoardPlugin`

| 成员 | 类型 | 说明 |
| :--- | :--- | :--- |
| `Id` | `string` | 全局唯一反向域名 ID（如 `com.author.plugin`），用于启停状态持久化 |
| `Name` | `string` | 插件展示名称 |
| `Version` | `string` | 语义化版本号（如 `1.0.0`） |
| `Author` | `string` | 作者名 |
| `Description` | `string` | 简短功能介绍 |
| `OnLoad(ctx)` | `void` | 插件加载并启用时在 WPF UI 线程调用 |
| `OnUnload()` | `void` | 插件被停用、热重载或主程序退出时调用 |

### `IOhiBoardPluginContext`

| 成员 | 说明 |
| :--- | :--- |
| `AppVersion` | 当前 OhiBoard 宿主版本（如 `"1.8.0"`） |
| `PluginDirectory` | 当前插件所在目录路径（可用于读取插件附带的资源/配置文件） |
| `ConfigDirectory` | OhiBoard 全局配置目录路径 |
| `RegisterToolTile(PluginToolRegistration)` | 在「课堂百宝箱（更多）」注册一个扁平化彩色图标工具瓷砖 |
| `ShowToast(string)` | 在屏幕顶部弹出 OhiBoard 原生轻提示胶囊 |
| `AddOverlayWidget(UIElement)` | 将任意 WPF 控件挂载到顶层悬浮层（白板与展台模式下均可见） |
| `RemoveOverlayWidget(UIElement)` | 移除已挂载的悬浮控件（插件卸载时宿主也会自动清理） |
| `PasteImageToBoard(BitmapSource)` | 将冻结后的 `BitmapSource` 贴入当前无限白板中央并自动切换为可拖动状态 |
| `SetCameraVisible(bool)` | 控制展台展开（`true`）或返回白板（`false`） |
| `SaveCurrentBoard()` | 触发当前板书的静默一键 `.ohib` 保存 |
| `GetBoardInfo()` | 获取当前页码、总页数、当前页笔迹数、贴图数与展台显隐状态 |
| `PageChanged` | `event Action<int>`：用户切换白板页时触发 |
| `CameraVisibilityChanged` | `event Action<bool>`：展台打开或关闭时触发 |

---

## 3. 可用内置 Lucide 图标 (`IconKind`)

在 `PluginToolRegistration.IconKind` 中可直接选用 OhiBoard 内置的 MIT 开源 Lucide 图标：

`Sparkles`、`Puzzle`、`Pencil`、`Highlighter`、`Eraser`、`Hand`、`Shapes`、`Palette`、`LayoutGrid`、`Camera`、`ImagePlus`、`Timer`、`Shuffle`、`Ruler`、`Crosshair`、`Sun`、`PanelTop`、`Columns2`、`Save`、`FolderOpen`、`Download`、`RotateCw`、`RotateCcw`、`ZoomIn`、`ZoomOut`、`Settings`、`SlidersHorizontal`、`Copy`、`Trash2`、`Plus`、`Minus`、`X`。

---

## 4. 最佳实践与注意事项

- **跨线程 UI 更新**：所有涉及 WPF 控件或 `PasteImageToBoard` 的操作请确保在 UI 线程调用，且传给 `PasteImageToBoard` 的 `BitmapSource` 务必调用 `.Freeze()`。
- **避免阴影特效**：教室一体机常在 4K 核显运行，悬浮组件请尽量使用圆角扁平卡片 + 细边框（参考 `App.xaml` 样式），避免重度 `DropShadowEffect`。
- **释放资源**：若插件创建了 `DispatcherTimer`、网络连接或文件句柄，务必在 `OnUnload()` 中完整释放，确保热重载干净无泄漏。
- **ClassIsland 互联插件**：若想扩展 ClassIsland 侧组件/自动化行动，请参考仓库中的 [`OhiBoard.ClassIslandPlugin`](../OhiBoard.ClassIslandPlugin) 项目。
