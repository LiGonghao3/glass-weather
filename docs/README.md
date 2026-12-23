# 文档索引

> 2026-12-09 整理。每份文档开头都标了状态：**现行**（描述现在的做法）、**记录**（一次回测或调研的结果，数字不会再改，但其中的参数可能已被后来的回测替换）。

## 现在的引擎，一页看完

每次刷新，对每个地点：

1. **取数**：Open-Meteo 的 7 个全球模型（ECMWF、GFS、ICON、JMA、UKMO、Météo-France、GEM）和覆盖到这里的区域模型；有 Key 时加和风；覆盖范围内加香港天文台、NWS、DWD；60 km 内的机场实况（METAR）。"最优匹配"和 GRAPES 也会取，但权重为 0。
2. **海拔**：随 Open-Meteo 的回答自动得到，按坐标缓存，取不到就当未知，从不当成 0 m。用户不看、不填。手动输入的中国大陆坐标先从 GCJ-02 偏移换算回真实位置。
3. **本地学习**（最近的机场，200 km 内）：每 3 小时在机场位置取一次各源预报，记下每个时长档里的每个小时；有实测后学每个源的气温偏差（21 天记忆）和逐小时降水概率的偏差。
4. **订正**：气温减去学到的偏差，乘以 0.25·exp(−|高差|/400 m)，6 天以后不订正；降水概率按 0.57 搬过来。每个时长档只有在订正后误差确实更小时才启用（"闸门"）。
5. **融合**：预报等权，同一上游合计一票，按本地成绩微调气温权重；稳健剔除离群值；"现在"里的实测算一票，按高差换算。
6. **卡片**：逐小时降水 ≥ 50% 的权重说下才画雨，逐日 ≥ 70%；全天的雪量等级按 24 小时累计量定，雨按最强一小时；「今天」只算此刻到午夜；图标只看投票，降水概率（≥ 20% 时显示）只是数字，不改变图标。

参数都在 [`src/core/fusion/priors.json`](../src/core/fusion/priors.json)，每个参数旁边写着出自哪次回测。

## 现行

| 文档 | 内容 |
|---|---|
| [alerts.md](alerts.md) | 天气预警：数据从哪来、怎么判断覆盖到这里、卡片怎么显示、覆盖范围和决定不做的地区 |
| [notifications.md](notifications.md) | 天气通知：预警和下雨什么时候弹、为什么这样定（含回测 #9） |
| [../design/README.md](../design/README.md) | 界面规范和素材：字体、字号、颜色、图标、文案、弹窗、素材授权 |
| [settings-i18n.md](settings-i18n.md) | **现行**：设置界面分页重构、文案精简、多语言（8 种）、单位、天气细分词 `detail`、预警按界面语言选原文 |
| [plan-b-local.md](plan-b-local.md) | 本地订正的方案（B 方案）。开头的方框列出了后来每次回测的改动 |
| [current-weights.md](current-weights.md) | 测试权重的来历（"现在"里的观测权重仍按此文第 2 节的实测） |
| [../native/README.md](../native/README.md) | 原生程序的结构、构建、测试、安装、调试参数 |
| [../native/HANDOVER.md](../native/HANDOVER.md) | 原生重写的交接文档；末尾的**变更记录**一直在更新，是改动的总账 |

## 记录：回测（按时间）

| 文档 | 问题 | 结论（是否仍有效） |
|---|---|---|
| [backtest-2026-11-19.md](backtest-2026-11-19.md) | #1 手写权重 vs 等权 | 手写权重更差，改为等权（有效） |
| [backtest-2.md](backtest-2.md) | #2 本地偏差订正、搬运系数、实况权重、GRAPES | 订正和成绩加权采用；GRAPES 不用（有效）。搬运系数后被 #7 替换，记忆的换算后被 #6 改正 |
| [backtest-3.md](backtest-3.md) | #3 降水概率的本地校准 | 采用（有效）。采样方式后被 #6 改为逐小时 |
| [backtest-4.md](backtest-4.md) | #4 天空状况的判定 | 有效 |
| [backtest-5.md](backtest-5.md) | #5 卡片上"有没有雨" | 有效 |
| [backtest-6.md](backtest-6.md) | #6 电脑不常开时怎么采样 | 有效 |
| [backtest-7.md](backtest-7.md) | #7 高差折扣、海拔、坐标偏移 | 有效 |
| [backtest-8.md](backtest-8.md) | #8 全天雨雪等级：最强一小时还是累计量 | 雪按累计量（有效）；雨不改 |
| [notifications.md](notifications.md) | #9 只有逐小时预报时，能不能提醒下雨 | 只说「未来 4 小时内」，概率 ≥ 70%（有效） |
| [backtest-10.md](backtest-10.md) | #10 「今天」说全天还是剩下的时段；分钟降水的分界 | 只算此刻到午夜；分钟与逐小时同一把尺子（有效） |
| [backtest-11.md](backtest-11.md) | #11 所有天气类别共用一条投票规则；学来的概率能否加出天气 | 投票不改；没有来源提到降水时概率不往上修（有效） |

## 记录：调研

| 文档 | 内容 |
|---|---|
| [prior-art.md](prior-art.md) | 已有的多模型融合工作（MOS、NBM、IMPROVER 等） |
| [data-sources.md](data-sources.md) | 各国官方平台能否使用（2026-11-19 的调研） |
| [station-sources.md](station-sources.md) | 非机场测站能否用来学习：建议用 GHCNh，**尚未实施** |
| [native-rewrite-research.md](native-rewrite-research.md) | 为什么改写成原生程序、成熟软件怎么做 |

## 已删除的历史计划

早期的融合规划（`fusion-design.md`）和全球分区训练的三份规划（`weight-training-plan.md`、`training-spec.md`、`global-plan.md`）已被等权融合 + 本地订正（B 方案）取代，2026-12-22 从仓库删除。要看原文：`git show deada9f:docs/<文件名>`。
