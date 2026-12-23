# 字体与排版

> **现行**（2026-12-12）。卡片、右键菜单、设置窗口的字体、字号、字重、字距、多语言回退和排版细节都按这一页。颜色、圆角、尺寸见 [foundations.md](foundations.md)，文案的写法见 [copy.md](copy.md)。

## 1. 原则

1. **只用 Windows 自带字体**，按名字引用，不随程序分发（[assets-licensing.md](assets-licensing.md) 第 3 节）。
2. **8 种语言一套规则**：同一个位置在每种语言下字号、字重相同，不为某种语言单独调。唯一的例外是中日韩小字的最小字号（第 5 节）。
3. **跟系统一致**：字号用 Windows 11 的阶梯（卡片在玻璃上，有自己的一组），每种语言的汉字字体用该语言 Windows 界面的默认字体。
4. **字号、字体名只在定义处出现**，其他代码引用名字，测试拦截直接写的数值和字体名（第 9 节）。

## 2. 字体

### 2.1 拉丁文、数字：Segoe UI Variable 按字号选光学版本

`Segoe UI Variable` 有三个光学版本：小字开口更宽、字距更松，大字比例更紧凑。Windows 10 没有这套字体，回退到 `Segoe UI`。定义在 `native/src/GlassWeather.Core/Text/Typography.cs` 的 `UiFonts.OpticalFamily`。

| 版本 | 字号 | 字体（Windows 11 → Windows 10） | 用在 |
|---|---|---|---|
| `Small` | ≤ 12 | `Segoe UI Variable Small` → `Segoe UI` | 卡片 10/11/12、右键菜单 12、设置窗口 12 |
| `Text` | 13–19 | `Segoe UI Variable Text` → `Segoe UI` | 卡片 13/16、右键菜单 14、设置窗口 14 |
| `Display` | ≥ 20 | `Segoe UI Variable Display` → `Segoe UI` | 卡片 34/58、设置窗口 20/28 |
| 图标 | — | `Segoe Fluent Icons` → `Segoe MDL2 Assets` | 右键菜单、设置窗口 |

### 2.2 中日韩文字：每种语言用它自己的系统字体

汉字的字形各地不同（同一个字在简中、繁中、日文里笔画和部件写法不一样），所以按界面语言决定汉字先用哪个字体。定义在 `native/src/GlassWeather.Core/Text/Languages.cs`，全部是现代 UI 字体，不落回宋体、明体：

| 界面语言 | 汉字字体顺序 |
|---|---|
| `zh-Hans` 简体中文 | Microsoft YaHei UI → Microsoft JhengHei UI → Yu Gothic UI → Malgun Gothic |
| `zh-Hant` 繁體中文 | Microsoft JhengHei UI → Microsoft YaHei UI → Yu Gothic UI → Malgun Gothic |
| `ja` 日本語 | Yu Gothic UI → Microsoft YaHei UI → Microsoft JhengHei UI → Malgun Gothic |
| `ko` 한국어 | Malgun Gothic → Microsoft YaHei UI → Yu Gothic UI → Microsoft JhengHei UI |
| `en` `de` `fr` `es` | Microsoft YaHei UI → Yu Gothic UI → Microsoft JhengHei UI → Malgun Gothic |

不管界面是什么语言：假名固定用 `Yu Gothic UI`，谚文固定用 `Malgun Gothic`，注音固定用 `Microsoft JhengHei UI`。其他文字（Emoji、西里尔、希腊、阿拉伯文等）交给系统默认回退。

**繁体中文保持微软正黑体**（2026-12-12 用户确认）。正黑体的常规字重比雅黑细、字面更松，台湾规范的标点放在字框正中，看起来偏轻。试过繁中改用雅黑：更饱满，但标点会按大陆规范放在左下，部分部件是大陆写法，台湾、香港用户会看出是大陆字体；11 px 下「體」「廳」这类字也更挤。繁中用户在 Windows 上看到的一直是正黑体，所以不换。

### 2.3 混排

- **一个词里不混用两种汉字字体**：画一段文字之前先看内容。含假名按日文、含谚文按韩文；全是汉字时，如果当前语言的首选字体缺其中某个字（比如日文界面里的简体中文预警），整段换成能覆盖全部字的那个字体（`native/src/GlassWeather.Widget/FontFallback.cs` 的 `ResolveLanguage`）。
- **拉丁文和数字始终用 Segoe UI Variable**，中日韩界面里的 `DWD ICON`、`24°`、`14 km/h` 也一样。

## 3. 字号

### 3.1 卡片

定义在 `native/src/GlassWeather.Widget/Design.cs` 的 `CardType`。一组大字号给温度，其余 5 档，每档差 1 px。

| 名称 | 字号 | 字重 | 用在 |
|---|---|---|---|
| `Display` | 58 | Light | 当前温度（字距 −2，等宽数字） |
| `DisplayUnit` | 34 | Light | 温度后的 ° |
| `Title` | 16 | SemiBold | 顶部地点名称、无地点和无数据时的标题、详情格子里的数值 |
| `Body` | 13 | SemiBold / Normal | 天气现象、预警标题、逐小时温度、7 日最高温（SemiBold）；7 日的星期和最低温、日出日落（Normal） |
| `Callout` | 12 | Normal / SemiBold | 临近降水那一行（有雨时 SemiBold 变蓝）、紧凑态指标的数值（SemiBold）、无数据时的说明、"已锁定"提示 |
| `Caption` | 11 | Normal / SemiBold | 区块标题（SemiBold，字距 +0.3）和右侧说明、预警发布单位、逐小时的时间、数据源说明 |
| `Small` | 10 | Normal / Medium | 地名旁的标签和预警标签（Medium）、预警时间、指标名和说明、风速单位、降水图时间轴、降水概率 |

### 3.2 右键菜单

用 Windows 11 的阶梯（`Design.cs` 的 `MenuType`，数值来自 `Core/Text/Typography.cs` 的 `FluentType`）：菜单项 14，右侧提示和分段选项 12，图标 16，勾选标记 14。

### 3.3 设置窗口

Windows 11 的阶梯，定义在 `native/src/GlassWeather.Settings/Design.cs` 的 `Ramp`（XAML 里引用 `FluentType`，数值相同）：

| 名称 | 字号 | 字体资源 | 用在 |
|---|---|---|---|
| `Title` | 28 | `DisplayFont`，SemiBold | 页面标题 |
| `Subtitle` | 20 | `DisplayFont`，SemiBold | 弹窗标题、"关于"页的程序名 |
| `Body` | 14 | `TextFont` | 正文、输入框、下拉框、复选框、导航、横幅、外观页的滑块名称；分组标题用 SemiBold |
| `Caption` | 12 | `SmallFont` | 一行说明、控件上方的字段名、状态行、小按钮、表格、权重倍率的滑块列表、滑块的数值、标签 |
| `Icon` / `IconSmall` | 16 / 14 | 图标字体 | 导航图标和 ★ / 图标按钮 |

`DisplayFont`、`TextFont`、`SmallFont` 是三个光学版本加当前语言的汉字字体顺序（`UiFonts.WpfStack`），切换界面语言时重设。语言下拉框里每一项按它自己的语言设 `Language` 和字体，「日本語」用日文字体显示，不随当前界面语言。

## 4. 字重

- 只用四种：**Light**（大温度）、**Normal**、**Medium**（10 px 的标签）、**SemiBold**（强调）。不直接用 Bold。
- 雅黑、正黑、Malgun Gothic 只有 400 和 700，没有 600：中日韩文字要 SemiBold 时会显示成 Bold。Windows 11 自己的中文、韩文界面也是这样，保持一致，不为此另调。
- 10 px 的标签用 Medium（500）而不是 SemiBold：拉丁文有一点强调，中日韩文字不会跳到 700 糊成一团。

## 5. 中日韩文字最小 11 px

一段文字里只要有汉字、假名或谚文，`Small`（10）就按 `Caption`（11）画（`CardType.For`）。100% 缩放下 10 px 的中日韩文字笔画挤在一起看不清，同样大小的拉丁文还很清楚。纯拉丁文和数字仍是 10。

右键菜单和设置窗口最小就是 12，不受影响。

## 6. 字距

只有两处，定义在 `CardType`：

| 位置 | 字距 | 原因 |
|---|---|---|
| 当前温度（58 px） | −2 | 大字号的数字默认间距显得松 |
| 区块标题（11 px） | +0.3 | 小字号的 SemiBold 标题稍微拉开更好认 |

其他地方用字体自带的间距，Segoe UI Variable 的三个光学版本已经按字号调过字距。不为某种语言单独调字距。

## 7. 排版细节

- **数字和单位不拆行**：设置窗口里会自动换行的说明文字，数字后面的空格换成不换行空格（`SourcesPage.KeepUnits`），`14 km`、`17 分钟前` 不会被拆到两行。新加会换行的说明时照做。
- **数字前后的空格按语言习惯**：简中、繁中在数字两边加空格（「2 小时」「5 个数据源」），日文、韩文不加（「2時間」「5개」）。写在各语言的字符串表里，代码不处理。
- **不让两个全角标点连在一起**：「数据源（按权重）：」这种「）：」连用，中间会空出一大块，换个说法避开（「按权重的数据源：」）。DirectWrite 不会自动挤压全角标点。
- **放不下时**：先退一档字号（紧凑态指标的数值 `Callout` → `Caption`），还放不下再截断加省略号。能拆开的内容先去掉次要的部分，不截断成半个词：紧凑态的空气质量放不下「146 轻度」时只显示「146」，等级看圆点颜色；详情格子里的空气质量只写等级，不写首要污染物和标准。等级名称在各语言里选能放进格子的短说法（英文第 3 级用 Poor，不用 Unhealthy for sensitive groups）。会随数据变长的列（7 日预报的温度）按这一屏里最宽的值定宽，不写死。
- **顶部一行按重要程度排**：地点名称完整显示，然后是预警标签，数据源提示只用剩下的空间，不足 40 px 就不显示。

## 8. 渲染

- **卡片、右键菜单**：Direct2D + DirectWrite，灰度抗锯齿（卡片在透明的玻璃表面上，不能用 ClearType 的彩色抗锯齿）。
- **设置窗口**：WPF 默认的 `Ideal` 排版。`Display` 模式会让 Segoe UI Variable 的拉丁文字距出现锯齿，繁中标题发细。
- **待确认**：100% 缩放的显示器上，`Ideal` 下 12–14 px 的字可能比 `Display` 模式发虚。截图工具只能出灰度图，看不出差别，要在真实屏幕上看；如果糊，只把 12 px 及以下改回 `Display`。

## 9. 检查

- 字号是 `TextSize`（卡片、右键菜单）和 `TypeSize`（设置窗口）类型，直接写数字编译不过。
- `DesignTests`：小组件和设置窗口的 C# 代码里不能直接写字体名和数字字号，XAML 里不能写数字字号；字体名只能来自 `Core/Text/Typography.cs` 和 `Languages.cs`。
- 改了字体、字号、字重、字距或文案长度，用 `GlassWeather.Widget.exe --preview --shot=<目录> --lang=<代码>` 跑 8 种语言，`overflows.txt` 要都为空；设置窗口用 `native/tools/settings-shot` 截图。中日韩要放大到 2 倍看，1 倍缩略图看不出字形和字重的问题。有可见变化的给用户确认。

## 10. 整理记录

2026-12-23 起的变动记在 [changes.md](changes.md)。

- **2026-12-11（字号收档）**：照搬自 Electron 版 CSS 的字号收成固定档位。原来卡片有 11 种字号、设置窗口 11 种（半号很多）。卡片上的字号大多只差 0.5 px，无地点、无数据时的标题 15 → 16，地名旁的标签和预警时间 10.5 → 10；设置窗口 13.5 → 14，标题 26 → 28、18 → 20，小字统一为 12；右键菜单 13.5 → 14、12.5 → 12。
- **2026-12-11（多语言字体，Gemini）**：卡片、右键菜单、设置窗口统一按字号选 Segoe UI Variable 的三个光学版本（此前卡片全部用 `Display`）；DirectWrite 接入按语言的汉字回退，混排时整段换字体；10 px 标签改用 Medium；设置窗口改用 `Ideal` 排版，语言下拉框各项按自身语言显示。
- **2026-12-12（中日韩小字、标点、换行）**：中日韩文字最小 11 px；页脚「数据源（按权重）：」改为「按权重的数据源：」（繁中、日文同改）；日文「日の出 / 日の入り」→「日の入」、韩文「(미국 기준)」→「(미국)」，放大后仍放得下；设置窗口说明文字里数字后用不换行空格。繁中试过改用雅黑，决定保持正黑体（2.2）。
- **2026-12-12（顶部地点名称）**：地点名称 13 → 16（`Title`，SemiBold），定位图标 12 → 14；顶部改为地点名称、预警标签、数据源提示的顺序（原来数据源提示在前，名字变宽后会把预警挤掉）。
- **2026-12-12（空气质量）**：详情格子只写等级，去掉首要污染物和「(美标)」；第 3 级名称改短（英 Poor、德 Bedenklich、法 Dégradé、西 Regular、日 やや不健康、繁中 輕度不健康），繁中第 4 级「對所有族群不健康」→「不健康」；紧凑态数字加等级放不下时只显示数字。原来 AQI 一过 100，多数语言的等级在两处都被截断。
