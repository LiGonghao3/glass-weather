# 字体、字号、颜色、尺寸

> **现行**（2026-12-11 整理）。字号、颜色、圆角在每个程序里只定义一处，其他代码只能引用名字，测试会拦住直接写的数值（第 5 节）。要加新的档位或颜色，先改本页，再改定义处。

## 1. 字体

只用 Windows 自带的字体，按名字引用，不随程序分发（[assets-licensing.md](assets-licensing.md) 第 3 节）。字体名和光学档位集中定义在 `native/src/GlassWeather.Core/Text/Typography.cs`（`UiFonts`）和 `Languages.cs`，卡片、右键菜单和设置窗口共用同一套规则。

### 1.1 按字号选光学版本（Segoe UI Variable）

Windows 11 的 `Segoe UI Variable` 分三个光学版本，小字开口更宽、大字比例更舒展；Windows 10 上自动回退到 `Segoe UI`：

| 档位 | 字号范围 | 字体（Windows 11 → Windows 10） | 用在 |
|---|---|---|---|
| `Small` | ≤ 12 | `Segoe UI Variable Small` → `Segoe UI` | 卡片 `Small`/`Caption`/`Callout`（10/11/12）、右键菜单 `Caption`（12）、设置窗口 `SmallFont`（12） |
| `Text` | 13–19 | `Segoe UI Variable Text` → `Segoe UI` | 卡片 `Body`/`Title`（13/16）、右键菜单 `Body`（14）、设置窗口 `TextFont`（14） |
| `Display` | ≥ 20 | `Segoe UI Variable Display` → `Segoe UI` | 卡片 `DisplayUnit`/`Display`（34/58）、设置窗口 `DisplayFont`（20/28） |
| 图标 | — | `Segoe Fluent Icons` → `Segoe MDL2 Assets` | 右键菜单、设置窗口 |

### 1.2 多语言与混排回退

各语言的 CJK UI 回退顺序定义在 `native/src/GlassWeather.Core/Text/Languages.cs`（全部选用现代 UI 字体，不落回旧版宋体/明体）：

| 界面语言 | CJK 回退顺序 |
|---|---|
| `zh-Hans`（简体中文） | Microsoft YaHei UI → Microsoft JhengHei UI → Yu Gothic UI → Malgun Gothic |
| `zh-Hant`（繁體中文） | Microsoft JhengHei UI → Microsoft YaHei UI → Yu Gothic UI → Malgun Gothic |
| `ja`（日本語） | Yu Gothic UI → Microsoft YaHei UI → Microsoft JhengHei UI → Malgun Gothic |
| `ko`（한국어） | Malgun Gothic → Microsoft YaHei UI → Yu Gothic UI → Microsoft JhengHei UI |
| `en` / `de` / `fr` / `es` | Microsoft YaHei UI → Yu Gothic UI → Microsoft JhengHei UI → Malgun Gothic |

- **DirectWrite（卡片、右键菜单）**：`native/src/GlassWeather.Widget/FontFallback.cs`（`WidgetFonts`）用 `IDWriteFontFallbackBuilder` 为每种语言建立回退表：假名固定用 `Yu Gothic UI`，谚文固定用 `Malgun Gothic`，注音固定用 `Microsoft JhengHei UI`，汉字按上表顺序回退，末尾接系统默认回退（Emoji、西里尔/希腊/阿拉伯文等）。画单段文字前按内容识别语种：含假名走 `ja`、含谚文走 `ko`；纯汉字若当前语言的首选字体缺字（例如日文/韩文/繁中界面里的简体中文地名或预警），改走能覆盖全句的 CJK 字体，避免同一个词里混用两种字体。
- **字重差异**：`Segoe UI Variable` 和 `Yu Gothic UI` 有 600（SemiBold），`Microsoft YaHei UI`、`Microsoft JhengHei UI`、`Malgun Gothic` 只有 400（Normal）和 700（Bold）。卡片顶部 10 px 的标签改用 `Medium`（500），拉丁文保持适度强调，无 600 字重的 CJK 字体不跳到 700 糊字。
- **WPF（设置窗口）**：使用默认的 `Ideal` 亚像素排版（不用 `TextFormattingMode.Display`，避免拉丁变体字体字距锯齿以及繁中 `Microsoft JhengHei UI` 标题发细）。语言下拉框里每个语言项和「跟随系统」里的语言名单独设置对应的 `Language` 和 `FontFamily`。

## 2. 卡片

尺寸（`CardState.cs`）：宽 340，紧凑态高 176，展开最高 600，圆角 28。

### 2.1 字号

定义在 `native/src/GlassWeather.Widget/Design.cs` 的 `CardType`。一组大字号给温度，其余 5 档，每档差 1 px。

| 名称 | 字号 | 用在 |
|---|---|---|
| `Display` | 58 | 当前温度（Light，字距 −2，等宽数字） |
| `DisplayUnit` | 34 | 温度后的 °（Light） |
| `Title` | 16 | 顶部地点名称、无地点和无数据时的标题、详情格子里的数值（SemiBold） |
| `Body` | 13 | 天气现象、预警标题、逐小时温度、7 日的星期和温度、日出日落 |
| `Callout` | 12 | 临近降水那一行（有雨时加粗变蓝）、紧凑态指标的数值、无数据时的说明、"已锁定"提示 |
| `Caption` | 11 | 区块标题和右侧说明（字距 +0.3）、预警发布单位、逐小时的时间、数据源说明 |
| `Small` | 10 | 地名旁的标签、预警时间、指标名和说明、风速单位、降水图时间轴、降水概率 |

字距只有两处，也定义在 `CardType`：当前温度 −2，区块标题 +0.3。
**中日韩文字最小 11 px**：一段文字里只要有汉字、假名或谚文，`Small`（10）就按 `Caption`（11）画（`CardType.For`）。100% 缩放下 10 px 的汉字、假名、谚文会糊，同样大小的拉丁文还很清楚；纯拉丁文和数字仍是 10。
紧凑态指标的数值放不下时，先从 `Callout` 退到 `Caption`，还放不下才截断加省略号。

### 2.2 颜色

定义在 `Design.cs` 的 `Palette`。卡片在玻璃上，文字一律用白色，靠透明度分层：

| 名称 | 值 | 用在 |
|---|---|---|
| `White` | `#FFFFFF` | 主要文字、数值 |
| `Fg2` | 白 72% | 次要文字 |
| `Fg3` | 白 50% | 标签、说明 |
| `Chip` / `ChipHover` | 白 14% / 白 24% | 标签底色、按钮圆底（悬停） |
| `DotTrack` | 白 12% | 页码圆点的底 |
| `Hairline` | 白 16% | 指标分隔线、没有降水的柱子 |
| `BlockFill` / `BlockEdge` | 白 8% / 白 10% | 展开后各区块的底色和描边 |
| `Shadow` | 黑 22% | 文字阴影 |
| `KnobShadow` | 黑 25% | 7 日温度条上"现在"圆点的阴影 |
| `ToastFill` | 黑 45% | "已锁定"提示的底 |
| `Blue` / `BlueDeep` | `#8FD0FF` / `#3B9DFF` | 降水相关文字；降水柱的上端 / 下端 |
| `Error` | `#FFB4A8` | 错误 |
| `TagFill` | `#FF9F0A` 35% | 地名旁的标签 |

数据的色阶也在 `Palette` 里：
- 温度（7 日温度条）：−10 `#5E5CE6`、0 `#5AC8FA`、12 `#64D2A0`、20 `#FFD60A`、28 `#FF9F0A`、36 `#FF453A`，中间线性插值；
- 空气质量（AQI）：≤50 `#4CD964`、≤100 `#FFD60A`、≤150 `#FF9F0A`、≤200 `#FF453A`、≤300 `#BF5AF2`、更高 `#A2324A`，没有数据 `#8E8E93`；
- 预警等级：红 `#FF453A`、橙 `#FF9F0A`、黄 `#FFD60A`、蓝 `#3B9DFF`，其他 `#8E8E93`。

需要随动画淡入淡出的颜色，用 `Palette.Fade(颜色, 透明度)`，不另写一个颜色。

## 3. 右键菜单

`ContextMenu.cs`：行高 32，分隔线占 9，带选项的行高 40，圆角 4，图标左边距 14，文字从 42 开始。浅色和深色跟随系统，Windows 11 上用亚克力背景。

字号跟设置窗口一样，用 Windows 11 的字号阶梯（`Design.cs` 的 `MenuType`，数值来自 `Core/Text/Typography.cs` 的 `FluentType`）：菜单项 `Body` 14，右侧提示和分段选项 `Caption` 12，图标 16，勾选标记 14。颜色在 `Palette.Menu`，强调色与设置窗口相同（浅色 `#0A66D8`，深色 `#4CA2FF`）。

## 4. 设置窗口

窗口 860 × 640（最小 640 × 480），左侧导航宽 200，内容最宽 720，边距 28。Windows 11 上用 Mica 背景。

### 4.1 字号

Windows 11 的字号阶梯，定义在 `native/src/GlassWeather.Settings/Design.cs` 的 `Ramp`（XAML 里引用 `FluentType`，数值相同）：

| 名称 | 字号 | 用在 |
|---|---|---|
| `Title` | 28 | 页面标题（`DisplayFont`，SemiBold） |
| `Subtitle` | 20 | 弹窗标题、"关于"页的程序名（`DisplayFont`，SemiBold） |
| `Body` | 14 | 正文、输入框、下拉框、复选框、导航、横幅（`TextFont`）；分组标题用 SemiBold |
| `Caption` | 12 | 一行说明、控件上方的字段名、状态行、小按钮、表格、滑块行、标签（`SmallFont`） |
| `Icon` / `IconSmall` | 16 / 14 | 导航图标和 ★ / 图标按钮 |

`Ui.Wrap`、`Ui.Cell` 的字号参数是 `TypeSize` 类型，只能传 `Ramp` 里的值。

### 4.2 颜色

全部定义在 `SettingsTheme.cs`，分浅色和深色两套，名称如 `Fg`、`Fg2`、`Accent`、`Card`、`Line`、`Menu`、`Ok`、`Err`、`Warn`、`Scrim`。新颜色加在那里，不在页面代码里直接写颜色。

### 4.3 圆角

按 Windows 11：控件 4，卡片和浮在上面的东西 8；轨道类的元素取高度的一半。定义在 `Design.cs` 的 `Radii`：

| 名称 | 圆角 | 用在 |
|---|---|---|
| `Control` | 4 | 按钮、输入框、下拉框和其中的选项、导航项、标签、复选框、权重条 |
| `ControlTop` / `ControlLeft` | 4 | 标签页（只有上面两个角）/ 权重条的填充部分（只有左边两个角） |
| `Card` | 8 | 设置分组、列表行按钮、横幅、下拉菜单的弹出层、确认弹窗 |
| `ToggleTrack` | 10 | 开关的轨道 |
| `SliderTrack` | 2 | 滑块轨道 |
| `NavIndicator` | 1.5 | 导航选中条 |

## 5. 怎么保证不再散开

- 卡片和右键菜单的字号是 `TextSize` 类型，设置窗口辅助函数的字号是 `TypeSize` 类型，直接写数字编译不过。
- `DesignTests` 扫描代码：小组件里不能在 `Design.cs` 以外新建颜色或字号；设置窗口里不能在 `Design.cs` 以外写数字字号、圆角，不能在 `SettingsTheme.cs` 以外写颜色；XAML 里不能写数字字号、圆角和颜色；小组件和设置窗口的 C# 代码里不能直接写字体名，字体名一律来自 `Core/Text/Typography.cs` 和 `Languages.cs`。
- 改了字号、颜色、圆角，用 `--preview --shot`（8 种语言，`overflows.txt` 要为空）和 `settings-shot` 截图对比，有可见变化的给用户确认。

## 6. 整理记录

- **2026-12-11（字号、颜色、圆角）**：把照搬自 Electron 版 CSS 的数值收成上面的档位。原来卡片有 11 种字号、设置窗口 11 种（半号很多），卡片上 6 处颜色没有名字，设置窗口圆角 7 种。可见的变化：卡片上的字号大多只差 0.5 px，无地点、无数据时的标题 15 → 16，地名旁的标签和预警时间 10.5 → 10（11 会被截断）；设置窗口整体从 13.5 变成 14，标题 26 → 28、18 → 20，小字统一为 12；按钮、输入框的圆角从 6 变成 4，下拉菜单的弹出层从 6 变成 8；右键菜单的文字 13.5 → 14、12.5 → 12。
- **2026-12-11（多语言字体统一）**：① 卡片、右键菜单和设置窗口统一按字号选 `Segoe UI Variable Small`（≤12）/ `Text`（13–19）/ `Display`（≥20），Windows 10 回退 `Segoe UI`（此前卡片全部用 `Display`，菜单和设置窗口小字用 `Text`）；② DirectWrite 接入自定义 `IDWriteFontFallback`（`Widget/FontFallback.cs`），按语种和 Unicode 区块指定现代 CJK UI 字体，混排内容在首选字体缺字时整段切换，消除日/韩/繁中界面显示简体地名和预警时的混字问题；③ 卡片顶部 10 px 标签改用 `Medium`（500），避免无 SemiBold 的 CJK 字体跳到 700 糊字；④ 设置窗口改用 WPF 默认 `Ideal` 亚像素排版，补齐 `SmallFont` 和「关于」页 `DisplayFont`，语言选择器各选项按自身语种渲染。

- **2026-12-12（中日韩小字、标点、换行）**：卡片上中日韩文字最小 11 px（见 2.1）；页脚「数据源（按权重）：」改为「按权重的数据源：」（繁中、日文同改），避免「）：」两个全角符号连在一起空出一大块；日文「日の出 / 日の入り」→「日の入」、韩文「(미국 기준)」→「(미국)」，放大到 11 px 后仍放得下；设置窗口数据源表格里数字后面用不换行空格，`14 km`、`17 分钟前` 不再拆到两行。
- **2026-12-12（顶部地点名称）**：地点名称 13 → 16（`Title`，SemiBold），定位图标 12 → 14，中线仍在 y = 24。顶部按重要程度排：地点名称、预警标签、数据源提示；数据源提示只用剩下的空间，不足 40 px 就不显示（原来数据源提示排在预警前，名字变宽后会把预警挤掉）。
