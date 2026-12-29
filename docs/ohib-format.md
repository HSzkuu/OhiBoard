# `.ohib` 板书文件格式规范 (v1)

`.ohib` 是 OhiBoard 的开放式原生多页板书容器格式，采用标准 **ZIP** 归档封装，便于无损保存矢量笔迹、压感、6 种笔刷样式、页内高清贴图与工作区配置，同时方便第三方工具读取或转换。

---

## 1. 容器目录结构

一个合法的 `.ohib` 文件是标准 ZIP 压缩包，内部结构如下：

```text
OhiBoard_20261229_133000.ohib (ZIP)
├── manifest.json         # [必需] UTF-8 JSON 主清单（Optimal 压缩）
├── preview.png           # [可选] 第 1 页 320×180 封面缩略图（NoCompression）
└── assets/               # [可选] 页内贴图与展台拍照原图目录
    ├── img_0001.png      # 无损 PNG（NoCompression，避免二次压缩开销）
    └── img_0002.png
```

---

## 2. `manifest.json` 结构定义

字段采用 `camelCase` 命名：

```json
{
  "format": "ohiboard",
  "formatVersion": 1,
  "appVersion": "1.8.0",
  "savedAt": "2026-12-29T13:30:00+08:00",
  "currentPageIndex": 0,
  "workspace": {
    "penColor": "#FFFFFF",
    "brushStyle": 2,
    "penThickness": 6.0,
    "highlighterThickness": 24.0,
    "eraserRadius": 16.0,
    "recentPenColors": ["#FFFFFF", "#EF4444", "#2563EB"]
  },
  "pages": [
    {
      "backgroundColor": "#FF1B4332",
      "pattern": 0,
      "offsetX": 0.0,
      "offsetY": 0.0,
      "zoom": 1.0,
      "images": [
        {
          "assetPath": "assets/img_0001.png",
          "x": 120.5,
          "y": 84.0,
          "width": 640.0,
          "height": 480.0,
          "rotationDegrees": 0.0
        }
      ],
      "strokes": [
        {
          "color": "#FFFFFFFF",
          "baseThickness": 6.0,
          "isHighlighter": false,
          "shapeKind": 0,
          "brush": 2,
          "textureSeed": 48219,
          "points": [100.25, 200.5, 1.0, 104.75, 202.0, 0.92]
        }
      ]
    }
  ]
}
```

---

## 3. 枚举值对照表

### `brushStyle` / `stroke.brush`（笔刷类型）

| 值 | 枚举名 | 说明 |
| :---: | :--- | :--- |
| `0` | `Calligraphy` | 钢笔（速度压感笔锋） |
| `1` | `BrushPen` | 毛笔（大动态粗细收锋） |
| `2` | `Monoline` | 单线（均匀流畅矢量，默认） |
| `3` | `Chalk` | 粉笔（确定性颗粒质感，由 `textureSeed` 复现） |
| `4` | `Pencil` | 铅笔（石墨素描纹理） |
| `5` | `Dashed` | 虚线（支持手绘与几何辅助线） |

### `page.pattern`（白板底纹）

| 值 | 枚举名 | 说明 |
| :---: | :--- | :--- |
| `0` | `None` | 纯色无底纹 |
| `1` | `Grid` | 方格 |
| `2` | `Dots` | 点阵 |
| `3` | `MiGrid` | 米字格 |
| `4` | `FourLine` | 英语四线三格 |
| `5` | `Coordinate` | 数学坐标系 |

### `stroke.shapeKind`（工具/图形类型）

| 值 | 枚举名 | 说明 |
| :---: | :--- | :--- |
| `0` | `Pen` | 自由手绘笔迹 |
| `1` | `Highlighter` | 半透明荧光笔 |
| `4` | `Line` | 直线（2 点） |
| `5` | `Arrow` | 箭头（2 点） |
| `6` | `Rectangle` | 矩形（2 点对角） |
| `7` | `Ellipse` | 椭圆（2 点外接矩形） |

---

## 4. `points` 紧凑数组编码

为了在数千笔板书下保持毫秒级读写与极小文件体积，每条笔迹的采样点以一维 `double[]` 打包存储，每 3 个数值代表一个世界坐标点：

```text
[x0, y0, pressure0, x1, y1, pressure1, ...]
```

- `x`, `y`：无限画布世界坐标（保留 2 位小数，`NaN/Infinity` 在序列化时自动过滤）。
- `pressure`：归一化压感系数（通常在 `0.25 ~ 1.80`，保留 3 位小数）。

---

## 5. 实现参考

- 完整 C# 读写实现见 [`OhiBoard/Services/OhibDocumentService.cs`](../OhiBoard/Services/OhibDocumentService.cs)。
- 写入时采用 `filePath.tmp` 原子写 + 完成后 `File.Move(overwrite: true)`，并在异常时自动清理 `.tmp`，防止教室突然断电损坏已有板书。
