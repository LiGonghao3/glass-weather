# Glass Weather

一个 Windows 桌面天气小组件：圆角液态玻璃卡片，始终置顶。

## 运行
- 双击 `启动天气组件.vbs`，或者在这个文件夹里执行 `npm start`。
- 第一次启动会自动打开设置窗口，在里面添加地点（可以搜地名，也可以输经纬度，支持度分秒），填入和风 API Host 和 Key。
- 在设置的「其他」里可以创建开始菜单和桌面快捷方式。退出后从快捷方式重新打开；已经在运行时再打开，会直接把小组件显示出来。

## 操作
- 右上角锁按钮
  - 解锁：可以拖动卡片，点击展开或收起，点右上角的小圆点或滚动滚轮切换地点；拖到屏幕边缘附近会自动吸附。
  - 锁定：鼠标穿透卡片，只有锁按钮和小圆点还能操作；光标移到卡片上时卡片会淡出。
- 托盘图标：显示/隐藏、锁定、刷新、设置、开机自启、重置位置、退出。
- `Ctrl+Alt+W`：显示或隐藏小组件。

## 结构
- `src/main.js`：窗口、屏幕采集、鼠标穿透、拖动和吸附、托盘、设置窗口。
- `src/renderer/glass.js`：WebGL2 液态玻璃（裁剪 → 高斯模糊 → SDF 折射、色散、高光、阴影）。
- `src/renderer/app.js`：卡片 UI、交互、果冻弹簧动画。
- `src/weather/`：Open-Meteo 多模式（一次请求）、和风 v1 + 分钟级降水、稳健融合（`fusion.js`：范围检查、孤立离群值剔除、失灵时沿用旧数据并按时间降权）。
- `src/config.js`、`src/fsx.js`：配置的原子写入、自动备份、损坏恢复、版本迁移、导出 / 导入。
- 配置和缓存保存在 `%APPDATA%\glass-weather\`，与程序文件分开。
- `docs/`：融合系统设计、已有工作调研、回测记录、区域权重训练规划。

## 调试
`npx electron . --debug-snapshot [--debug-bg] [--debug-settings] --profile=<目录>`
会把渲染结果截图保存到 `debug/`。小组件本身会从系统截图中排除，所以用的是 `capturePage`。

## 测试
- `node test/fusion.test.js`：融合引擎的抗异常测试（主力源出错、缺失、过期、模型分歧）。
- `node test/config.test.js`：配置不丢失测试（损坏恢复、备份、迁移、导出 / 导入）。
- `node test/providers.test.js`：香港天文台 / NWS / DWD 的解析和覆盖范围判断（离线 fixture）。
- `node tools/fuse-cli.js <纬度> <经度> [--region CN|OTHER] [--json]`：不启动界面，直接看某个坐标的各源读数和融合结果。
- `python tools/backtest.py`：用机场实测回测各融合方案（结果写到 `debug/backtest.json`）。
