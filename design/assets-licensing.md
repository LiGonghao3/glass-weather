# 图标、字体等素材的来源与授权

> **现行**（2026-12-11 核对，同日从 `docs/` 移到 `design/`）。开源前确认：仓库里的图标都是本项目自己画的，字体只引用 Windows 自带的、不随程序分发。新增素材按第 4 节登记。

## 1. 一览

| 素材 | 位置 | 来源 | 结论 |
|---|---|---|---|
| 天气图标（14 种 × 白天/夜晚 + unknown） | `native/src/GlassWeather.Widget/Assets/Icons.json` | 本项目原创，用代码画的 SVG | 可用，随项目许可证 |
| 卡片小图标 pin、gear、refresh、chevron | 同上 | 本项目原创（2026-12-11 重画，见第 2 节） | 可用，随项目许可证 |
| 程序图标 | `native/src/GlassWeather.Widget/Assets/icon.ico` | 本项目原创，用代码逐像素画的 | 可用，随项目许可证 |
| 界面文字字体 | 系统自带 | Segoe UI Variable、Segoe UI，以及各语言的系统字体 | 只按名字引用，不分发，见第 3 节 |
| 右键菜单、设置窗口的图标 | 系统自带 | Segoe Fluent Icons（Windows 10 回退 Segoe MDL2 Assets） | 同上 |

仓库里没有字体文件，发布目录（`dotnet publish` 的输出）里也没有。

## 2. 图标的来历

- **天气图标**是首个提交（2026-11-19）里的 `src/renderer/icons.js` 用太阳、月亮、云、雨线、雪点这几种图元拼出来的。生成脚本 `native/tools/generate-widget-icons.mjs` 随 Electron 版一起删掉了（提交 a8ac6f3），现在 `Icons.json` 就是源文件。云的轮廓是三段圆弧，这种画法很常见，GitHub 上有几个项目写法相近，但没有找到相同的路径，也不是来自任何图标库。
- **2026-12-14 新加的天气图标**（少云重画；小雪、大雪、暴雪、冻雨、暴雨、大风、飑、冰雹、龙卷、烟、火山灰）都是自己画的，用的还是上面这几种图元加横线、圆点和波浪线，画法见 [icons.md](icons.md) 第 2 节。草稿和对比图由 Claude 写脚本生成，没有参照任何图标库。2026-12-23 用同样的图元加了小雨，重画了毛毛雨，放大了雪点。
- **卡片小图标**原先是从开源图标库改来的：gear 是 Feather 的 `settings`、chevron 是 Feather 的 `chevron-down`（MIT，© Cole Bemis），pin 是 Material Icons 的 `place`（Apache-2.0，© Google），refresh 与 Feather/Lucide 的 `rotate-cw` 画法相同。这两种许可证都允许使用，但要求附上许可声明，而仓库里一直没有附。2026-12-11 全部换成自己画的：
  - gear：半径 6.8 的齿根圆上 8 个梯形齿（齿顶半径 9.6），中间一个半径 2.8 的圆；
  - refresh：半径 7.5、顺时针 285° 的圆弧，末端一个实心三角箭头；
  - chevron：`M6.5 9.5L12 15l5.5-5.5`；
  - pin：圆头（半径 6.5）加两条切线收到尖端，中间开一个半径 2.5 的孔。
  
  旧版本还留在 git 历史里，出处已在上面写明。
- **程序图标**出自首个提交里的 `src/icon.js`（太阳加云，用距离场逐像素画），生成脚本也已删除，`icon.ico` 就是源文件。

## 3. 字体

依据微软的 [Font redistribution FAQ](https://learn.microsoft.com/en-us/typography/fonts/font-faq)：Windows 应用可以用系统自带的字体把内容显示到屏幕上；Windows 自带的字体不能再分发，不能拷到别的电脑，不能转成其他格式（包括位图），也不能修改。Segoe Fluent Icons 的[官方文档](https://learn.microsoft.com/en-us/windows/apps/design/style/segoe-fluent-icons-font)本身就按名字引用这个字体。

所以本项目的规则是：

1. 只在代码里按名字引用字体（`CreateTextFormat`、WPF 的 `FontFamily`），由系统去找。现有引用：`Core/Text/Typography.cs`、`Core/Text/Languages.cs`、`Settings/SettingsTheme.xaml`（默认资源）。
2. 不把任何 `.ttf`、`.otf`、`.ttc`、`.woff` 放进仓库或安装包。
3. 不把 Segoe Fluent Icons 等字体的字形导出成 SVG 或 PNG 当作图标用。要新图标就自己画（第 4 节）。
4. 字体缺失时要有回退：Windows 10 没有 Segoe Fluent Icons，回退 Segoe MDL2 Assets；没有 Segoe UI Variable，回退 Segoe UI；各语言的回退字体见 `Languages.cs`。
5. 如果以后要自带字体，只能选开源许可的字体（例如 SIL OFL），并在第 1 节登记。

## 4. 新增素材

- 优先自己画，并在第 2 节写下画法。
- 用别人的素材时，只收 MIT、Apache-2.0、ISC、BSD、SIL OFL、CC0、CC BY 这类允许再分发的许可证，在第 1 节登记出处、许可证和改动，并把许可证全文放进仓库的第三方声明。
- 不从商业图标库、其他天气应用、搜索引擎的图片结果里取素材，改动以后也不行。

## 5. 数据来源的署名

设置窗口「关于」页的「数据来源」列出程序读取的服务，代码在 `native/src/GlassWeather.Settings/Pages/AboutPage.cs`。

- **一直列出**：免 Key、每个用户都会用到的来源，包括 Open-Meteo（CC BY 4.0）、GeoNames（CC BY 4.0，Open-Meteo 地名搜索的数据）、OpenStreetMap（ODbL，Nominatim 和 Photon 的数据）、NOAA / NWS · Aviation Weather Center、DWD · Bright Sky、香港天文台、WMO 预警中心。
- **存了 Key 才列出**：和风、OpenWeatherMap、Tomorrow.io、WeatherAPI.com。没用的平台不列，避免看起来像在用它的数据；添加或移除 Key 后列表自动更新。
- **按条款原文署名**：OpenWeatherMap 免费到专业档要求「Weather data provided by OpenWeather」并链接 openweathermap.org；Tomorrow.io 要求「Powered by Tomorrow.io」。署名原文不翻译。
- **新接入一个数据源**：先查它的许可证和条款里的署名要求，加进上面对应的一组，再在这里登记。

- **卡片上的署名**：Tomorrow.io 要求「Powered by Tomorrow.io」醒目地放在数据旁边、点击打开 tomorrow.io；OpenWeatherMap 要求在应用看得见的地方放文字、openweathermap.org 链接和标志。所以这一页用到它们的数据时，展开后的页脚在「按权重的数据源」下面各加一行署名原文（11 px，白 72%，比数据源列表亮一档），鼠标悬停出现下划线，点击用默认浏览器打开。代码在 `CardPainter.Attributions`。

未解决：OpenWeatherMap 还要求放它的标志。官方标志的下载地址和使用规则（能否改成白色、最小尺寸）没查到，品牌页 openweather.co.uk/brand 返回 404；拿到官方素材和规则之前不放，也不自己画仿制品。
