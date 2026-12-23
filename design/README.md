# 设计

Glass Weather 的界面规范和素材说明，由 Claude 维护。界面上的字体、字号、颜色、图标、文案、弹窗、交互、动效都以这里为准。

**任何设计变动都要写进这里**（2026-12-24 用户规定），和代码放在同一个提交：

1. 改对应页面的规则，让它和程序现在的样子一致；没有合适的页面就新建一页，加进下表。
2. 在 [changes.md](changes.md) 最上面加一条：改了什么、为什么、怎么核对的。

| 页面 | 内容 |
|---|---|
| [typography.md](typography.md) | 字体与排版：各语言用什么字体、字号、字重、字距、中日韩最小字号、换行和标点 |
| [changes.md](changes.md) | 设计变动记录：每次改了什么、为什么、怎么核对的 |
| [foundations.md](foundations.md) | 颜色、圆角、尺寸、交互、动效：各有哪几档、定义在哪、测试怎么把关 |
| [icons.md](icons.md) | 天气图标、卡片小图标、程序图标：文件在哪、怎么画、怎么改 |
| [copy.md](copy.md) | 文案规则：只写名称，最多一行短说明，不安慰、不讲原理 |
| [dialogs.md](dialogs.md) | 弹窗：只用设置窗口自己的确认框，按钮、颜色、键盘的规定 |
| [assets-licensing.md](assets-licensing.md) | 图标、字体的来源和授权，以后加素材的规则 |

| 文件夹 | 内容 |
|---|---|
| `images/` | 预览图，由脚本生成，不要手改 |
| `tools/icon-sheet.py` | 生成 `images/icons.png` 和 `images/app-icon.png`。改了图标后运行：`python design/tools/icon-sheet.py` |
| `tools/readme-shots.py` | 生成 README 的截图 `images/card-*.png`、`images/settings-*.png` 和动图 `images/glass-*.webp`，中文 `.zh`、英文 `.en` 各一套；壁纸由脚本画，天气是演示数据。改了卡片外观后重新运行（只要其中一类：加参数 `stills`、`keys` 或 `films`） |

程序实际使用的素材仍在 `native/src/GlassWeather.Widget/Assets/`（`Icons.json`、`icon.ico`），因为它们要作为嵌入资源编进程序。多语言的实现细节（字符串表、单位、回退字体的传递）在 [docs/settings-i18n.md](../docs/settings-i18n.md)。

## 检查

- 卡片：`GlassWeather.Widget.exe --preview --shot=<目录> [--lang=<代码>]`，输出紧凑、展开、展开到底三张图和溢出报告。
- 设置窗口：`native/tools/settings-shot`，`--page=<页> [--lang=<代码>] [--confirm=...]`。
- 改动前后各截一次图对比，有可见变化的给用户确认。
