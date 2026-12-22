# 图标

> **现行**（2026-12-11）。来源和授权见 [assets-licensing.md](assets-licensing.md)。

![全部图标：64 px 和 22 px](images/icons.png)

![程序图标](images/app-icon.png)

## 1. 文件

| 文件 | 内容 | 用在哪里 |
|---|---|---|
| `native/src/GlassWeather.Widget/Assets/Icons.json` | 全部卡片图标的 SVG，键是图标名。这就是源文件，没有别的生成脚本 | 作为嵌入资源，由 `CardPainter.Svg` 用 Direct2D 画出来 |
| `native/src/GlassWeather.Widget/Assets/icon.ico` | 程序图标，16–256 px 共 7 个尺寸 | exe、托盘、开始菜单快捷方式 |
| 系统字体 Segoe Fluent Icons | 右键菜单、设置窗口导航和按钮里的图标 | 按字符码引用（`ContextMenu.cs`、`SettingsWindow.cs`、`SettingsTheme.xaml`） |

改了图标就运行 `python design/tools/icon-sheet.py`，重新生成本页的两张预览图，并一起提交。

## 2. 天气图标

- 画布 `viewBox="0 0 64 64"`，内容大致落在 8–56 之内。卡片上实际画到 22–48 px。
- 由几种图元组成，颜色固定：
  | 图元 | 画法 | 颜色 |
  |---|---|---|
  | 太阳 | 圆，径向渐变；只有 clear 带 8 条光线（描边 3.2，圆头） | `#FFE98A` → `#FFB627`，光线 `#FFC93C` |
  | 月亮 | 两段圆弧围成的月牙，线性渐变 | `#FFF6D0` → `#E9D38A` |
  | 云 | 三段圆弧加平底，竖向渐变 | 浅：`#FFFFFF` → `#D5DEEA`；深（阴天、大雨、雷）：`#C9D2DE` → `#8E9AAB` |
  | 雨 | 斜线，圆头，描边 2.6（小雨 2.8，大雨、暴雨 3.2；毛毛雨是 5 条很短的细线，描边 2） | `#5BB4FF` |
  | 雪 | 半径 3 的圆点（暴雪、雨夹雪 2.8） | `#FFFFFF` |
  | 闪电 | 折线填充 | `#FFD43B` |
  | 雾、霾、沙尘 | 3 条横线，圆头，描边 3 | 雾 `#E6ECF3`，霾 `#D9C8A6`，沙尘 `#D7B27A` |
  | 风线 | 横线，一端卷成半圆，圆头，描边 2.6 | `#E6ECF3` |
  | 冰面 | 横线（描边 3）下挂两个小三角 | `#CFEAFF` |
  | 冰雹 | 半径 3.4 的白圆，1.4 的浅蓝描边 | `#FFFFFF`，描边 `#9FD3FF` |
  | 龙卷 | 4 条逐级变短的横线收成漏斗，描边 3 | `#C9D2DE` |
  | 烟 | 3 条竖向波浪线，描边 3.2 | `#B9B4AE` |
  | 火山灰 | 实心深灰云，下面半径 2 的灰点 | 云 `#7D7873`，灰 `#A39C94` |
- 每种天气都要有白天和 `-night` 两个版本。夜晚版用月亮替换太阳；本来没有太阳的（雾、沙尘、阴雨、雪）两个版本可以相同。
- 显示哪个图标（`CardContent.Icon`，按白天黑夜加 `-night`）：
  1. 细分词有专门图标的，用它：冰雹、雷阵雨伴冰雹 → `hail`，龙卷 → `tornado`，烟 → `smoke`，火山灰 → `ash`，飑 → `squall`，大风 → `windy`。「现在」风速达到 6 级、天气是晴到阴时也算大风（`CardContent.Detail`）。
  2. 类别有专门图标的，用它：小雨 `lightRain`（2 条雨线）、小雪 `lightSnow`（2 个雪点）、大雪 `heavySnow`（深色云、5 个雪点）、暴雪 `blizzard`（深色云、风线带雪）、冻雨 `freezing`（雨线落成冰面）、暴雨 `storm`（5 条长雨线）。
  3. 其余用引擎 `WeatherCodes.Categories` 的 `Icon` 字段：中雨 → `rain`（3 条雨线），中雪 → `snow`（3 个雪点）。7 日预报只有图标没有文字，所以雨和雪的每一档图标都不同（2026-12-23）。没有对应的类别显示 `unknown`。
- 少云 `few`：大太阳配一朵小云；多云 `partly`：云盖住大半个太阳。两者在 22 px 下也要能分开。
- SVG 里只用 Direct2D 支持的特性：路径、基本形状、线性和径向渐变、`fill-rule`。不用滤镜、`<text>`、CSS、外部引用。渐变的 `id` 在一个图标里不能重复。

## 3. 卡片小图标（pin、gear、refresh、chevron）

- 画布 `viewBox="0 0 24 24"`，纯白（`#ffffff`），透明度由代码控制。
- 线条图标的描边是 2（chevron 是 2.2），圆头、圆角连接；pin 是实心的。
- 在卡片上画成 10–15 px：pin 12，chevron 10，refresh 和 gear 15（按钮圆底直径 28）。
- `CardPainter.Svg` 是按键名判断用 24 还是 64 的画布的。新增 24 画布的图标，要把名字加进那一行判断。
- refresh 在刷新时会顺时针转，所以箭头要指向顺时针方向。

## 4. 程序图标

太阳在左上，云在右下盖住一部分。造型和天气图标 `few` 相似，但两者是分别画的：云由三个圆加平底拼成，太阳更大，改其中一个不会影响另一个。原先用 `src/icon.js`（已删除）逐像素画出，现在 `icon.ico` 就是源文件。要重画的话，先画一个 SVG 源文件放进 `design/`，再用脚本导出各尺寸，并在本页写明导出方法。

## 5. 新增或修改图标

1. 自己画，不从图标库或别的应用复制，改动以后也不行（[assets-licensing.md](assets-licensing.md) 第 4 节）。
2. 按第 2、3 节的画布、颜色和描边画。
3. 运行 `python design/tools/icon-sheet.py`，看 64 px 和 22 px 两个尺寸是否都清楚。
4. 用 `GlassWeather.Widget.exe --preview --shot=<目录>` 在真实卡片上截图确认（只在悬停时出现的图标，截图里看不到，要在桌面上实际看一下）。
5. 新图标的画法写进 [assets-licensing.md](assets-licensing.md) 第 2 节。
