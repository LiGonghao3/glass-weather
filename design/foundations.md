# 字体、字号、颜色、尺寸

> **现行数值**（2026-12-11 从代码整理）。这些数值最早照搬自 Electron 版的 CSS，没有经过统一设计，第 5 节列出了已知的不一致，整理时先改本页，再改代码。改代码里的任何字号、颜色、圆角，都要同步本页。

## 1. 字体

只用 Windows 自带的字体，按名字引用，不随程序分发（[assets-licensing.md](assets-licensing.md) 第 3 节）。

| 用途 | 字体 | 位置 |
|---|---|---|
| 卡片 | Segoe UI Variable Display | `CardPainter.cs`（`CreateTextFormat`） |
| 右键菜单 | Segoe UI Variable Text | `ContextMenu.cs` |
| 设置窗口正文 | Segoe UI Variable Text → Segoe UI → 当前语言的字体 | `SettingsWindow.cs`、`SettingsTheme.xaml`（`TextFont`） |
| 设置窗口大标题 | Segoe UI Variable Display → Segoe UI → 当前语言的字体 | 同上（`DisplayFont`） |
| 图标 | Segoe Fluent Icons → Segoe MDL2 Assets | `ContextMenu.cs`、`SettingsTheme.xaml`、`SettingsContext.cs` |

各语言的回退字体在 `native/src/GlassWeather.Core/Text/Languages.cs`：简体中文 Microsoft YaHei UI，繁體中文 Microsoft JhengHei UI，日本語 Yu Gothic UI，한국어 Malgun Gothic，其余语言 Microsoft YaHei UI。DirectWrite 和 WPF 都按当前界面语言传入语言标记，所以日文里的汉字会用日文字形（`docs/settings-i18n.md` 5.5）。

## 2. 卡片

尺寸（`CardState.cs`）：宽 340，紧凑态高 176，展开最高 600，圆角 28。

### 2.1 字号

| 字号 | 字重 | 用在 |
|---|---|---|
| 58 | Light | 当前温度（字距 −2，等宽数字） |
| 34 | Light | 温度后的 ° |
| 15 | SemiBold | 无地点、无数据时的标题 |
| 13.5 | SemiBold | 天气现象 |
| 13 | SemiBold / Normal | 预警标题、逐小时温度、7 日的星期和温度 |
| 12 | Normal | 无数据时的说明、"已锁定"提示 |
| 11.5 | Normal / SemiBold | 临近降水那一行（有雨时加粗变蓝） |
| 11 | SemiBold / Normal | 区块标题和右侧说明（字距 +0.3） |
| 10.5 | SemiBold / Normal | 地名旁的标签、预警时间和发布单位、逐小时的时间 |
| 10 | Normal | 指标名、指标说明、风速单位、7 日的降水概率 |
| 9.5 | Normal | 降水图的时间轴、逐小时的降水概率 |

字距只有两处：当前温度 −2，区块标题 +0.3。

### 2.2 颜色

卡片在玻璃上，文字一律用白色，靠透明度分层（`CardPainter.cs` 第 24–26 行）：

| 名称 | 值 | 用在 |
|---|---|---|
| `White` | `#FFFFFF` | 主要文字、数值 |
| `Fg2` | 白 72% | 次要文字 |
| `Fg3` | 白 50% | 标签、说明 |
| `Blue` | `#8FD0FF` | 降水相关（概率、临近降水），降水柱上端 |
| `Error` | `#FFB4A8` | 错误 |
| `Shadow` | 黑 22% | 文字阴影 |
| `Chip` | 白 14% | 标签底色 |
| `BlockFill` / `BlockEdge` | 白 8% / 白 10% | 展开后各区块的底色和描边 |

直接写在代码里、还没有名字的颜色：标签橙 `#FF9F0A` 35%（地名旁的标签）、降水柱下端 `#3B9DFF`、无降水的柱子白 16%、指标分隔线白 16%、页码圆点底白 12%、按钮圆底白 14%（悬停 24%）。

## 3. 右键菜单

`ContextMenu.cs`：行高 32，分隔线占 9，带选项的行高 40，圆角 4，文字 12.5，图标 16（左边距 14，文字从 42 开始）。浅色和深色跟随系统，Windows 11 上用亚克力背景。

## 4. 设置窗口

窗口 860 × 640（最小 640 × 480），左侧导航宽 200，内容最宽 720，边距 28。Windows 11 上用 Mica 背景。

### 4.1 字号

| 字号 | 用在 |
|---|---|
| 26 | 页面标题（`DisplayFont`，SemiBold） |
| 18 | 弹窗标题（`DisplayFont`）、"关于"页的程序名（SemiBold） |
| 16 | 导航和星标的图标 |
| 14 | 图标按钮 |
| 13.5 | 正文、输入框、下拉框、导航、分组标题（SemiBold） |
| 13 | 复选框 |
| 12.5 | 状态行、滑块行的名称和数值（`Ui.SliderRow`） |
| 12 | 小按钮、控件上方的字段名（`Ui.Field`） |
| 11.5 | 次要说明、表头、Key 的状态 |
| 11 | 数据源表里的小标签 |
| 10.5 | 标签（`Ui.Chip`） |

### 4.2 颜色

全部定义在 `SettingsTheme.cs`，分浅色和深色两套，名称如 `Fg`、`Fg2`、`Accent`、`Card`、`Line`、`Menu`、`Ok`、`Err`、`Warn`、`Scrim`。新颜色加在那里，不在页面代码里直接写颜色。

### 4.3 圆角

| 圆角 | 用在 |
|---|---|
| 10 | 开关的轨道 |
| 8 | 列表行按钮、弹窗卡片 |
| 6 | 按钮、输入框、下拉框、导航项、标签 |
| 4 | 下拉菜单里的选项 |
| 3 | 复选框 |
| 2 / 1.5 | 滑块轨道、导航选中条 |

## 5. 已知的不一致（待整理）

1. 卡片有 11 种字号，设置窗口有 11 种，其中半号字号（9.5、10.5、11.5、12.5、13.5）很多，层级不清。打算卡片收成 6 档左右；设置窗口对齐 Windows 11 的字号阶梯（Caption 12、Body 14、Subtitle 20、Title 28）。
2. 卡片上有 6 处颜色直接写在代码里（第 2.2 节末尾），应当起名字，和其他颜色放在一起。
3. 设置窗口的圆角有 7 种，可以收成 4 档左右。
4. 字号、颜色还没有测试把关。整理完以后，加一个测试：扫描代码，发现定义处以外写死的字号或颜色就失败（做法同 `StringsTests.InterfaceCodeUsesOnlyTheSettingsDialog`）。

整理会让界面有细微变化，改之前先截图对比（`--preview --shot`、`settings-shot`），由用户确认。
