# 存档器（A0）

把各平台"现在的"预报和实况原样存下来，给权重训练用。设计见 [docs/weight-training-plan.md](../../docs/weight-training-plan.md) 第 8 节。

- `collect.py`：只用 Python 标准库，每小时由 cron 触发一次，按 UTC 小时决定这一次要抓哪些源。
- `sites.csv`：存档点，由 `build_sites.py` 按规则生成（[docs/training-spec.md](../../docs/training-spec.md) 1.1 节）。

## 部署位置（lab-195）

```
~/glass-weather/            只属于本项目，其他程序不要往里写
  app/                      代码（从本机同步，只读使用）
  data/archive/<源>/<年>/<月>/<日期>.jsonl.gz   原始响应，每行一条记录
  data/state/               缓存、和风用量计数、运行锁
  data/health/<日期>.json   每日健康报告
  logs/                     运行日志
  secrets/qweather.env      和风的 Host 和 Key（权限 600，不进仓库）
```

隔离和保护：

- 目录权限 700。所有写入都限制在 `~/glass-weather/` 下。
- **磁盘保护**：磁盘剩余 < 3 GB，或者存档本身 > 8 GB，就停止写入并记录错误。可以用环境变量 `GW_MIN_FREE_GB`、`GW_MAX_DATA_GB` 调整。
- **和风额度保护**：每月最多 3 万次（免费额度 5 万，留给小组件自己用）。可以用 `GW_QW_MONTHLY_CAP` 调整。
- 用 `nice` 和 `ionice` 以低优先级运行，不和别人的训练任务抢资源；`timeout 50m` 防止卡死；文件锁防止两次运行重叠。
- 一个源出错不会影响其他源。

## 抓取频率（UTC 小时）

| 频率 | 源 |
|---|---|
| 每小时 | 机场 METAR、香港天文台实况、NWS 实况、DWD 实况、日本 AMeDAS、新加坡实况 |
| 每 3 小时（UTC 2、5、8…点） | 香港天文台 9 天预报、NWS 预报、DWD 预报、和风实况和空气质量 |
| 每 6 小时（UTC 2、8、14、20 点） | 和风逐小时和逐日预报、日本府县预报、新加坡预报、Open-Meteo 空气质量 |
| 每 12 小时（UTC 2、14 点） | Open-Meteo 各模型预报（模型的历史预报另有 Previous Runs 可以补，这里只为和其他平台对齐时间） |

## 加入和风 Key

在服务器上执行（Key 只存在服务器上）：

```bash
mkdir -p ~/glass-weather/secrets && chmod 700 ~/glass-weather/secrets
printf 'QWEATHER_HOST=你的专属Host\nQWEATHER_KEY=你的Key\n' > ~/glass-weather/secrets/qweather.env
chmod 600 ~/glass-weather/secrets/qweather.env
```

没有这个文件时，和风会被自动跳过，其他源照常运行。

## 常用命令

```bash
cd ~/glass-weather/app && python3 tools/archive/collect.py --all           # 立即抓一遍全部源（测试用）
cd ~/glass-weather/app && python3 tools/archive/collect.py --only metar    # 只抓某个源
cd ~/glass-weather/app && python3 tools/archive/collect.py --health        # 生成昨天（UTC）的健康报告
tail -n 50 ~/glass-weather/logs/collect-$(date -u +%Y-%m).log
```

## 记录格式

每行一个 JSON：`t_fetch`（UTC 抓取时刻）、`src`、`site`、`kind`（obs / forecast）、`url`（和风只记路径）、`status`、`ms`、`err`、`body`（原始响应）。
