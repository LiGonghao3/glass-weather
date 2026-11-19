# 融合引擎：已有工作调研与可借鉴之处

> 调研日期：2026-11-19。配套文档：[fusion-design.md](fusion-design.md)。

## 结论

**多模型融合本身不是新想法。** 气象业务界从 1970 年代的 MOS 开始，就在做"多个模型加权、按历史误差订正"。美国国家气象局的 National Blend of Models（NBM）、英国气象局的 IMPROVER、meteoblue 的 mLM，都是成熟的业务系统。开源圈里也已经有好几个做多模型共识的 App。

**我们的原创空间不在算法，而在组合方式和落地场景：**

1. **个人桌面端、完全本地运行**：每个用户的电脑只为自己的几个地点做在线评估和订正，不依赖任何服务器。业务系统做的是全国网格，商业产品的计算都在云端。
2. **按位置自动挑选数据源**：根据坐标判断该用哪些当地官方 API 和区域模型，用户填的 Key 只在覆盖范围内才用，还要处理额度和失灵。
3. **每个数字都能追溯**：卡片上每个值都能看到由哪些源组成、各占多少权重、离散度多大、哪些源被剔除了。
4. **在稳健性上下了工程功夫**：主力源失灵或返回错误时，结果依然平稳。

这些方向现有项目各做了一部分，但我们还没有看到一个把它们组合在一起的开源实现。这只是基于本次检索的判断，有可能漏掉了。

## 1. 学术方法

| 方法 | 出处 | 核心思想 | 对我们的意义 |
|---|---|---|---|
| MOS（模式输出统计） | Glahn & Lowry, 1972 | 用历史"预报 vs 实测"做回归，订正模式输出 | 统计后处理的起点；"本地偏差订正"就属于这一类 |
| 超级集合（Superensemble） | Krishnamurti et al., 1999 | 按训练期的表现给多个模型加权 | 与我们"按本地误差定权重"的思路一致 |
| BMA（贝叶斯模型平均） | Raftery et al., 2005 | 把每个模型看成一个概率分布，加权混合 | 以后做降水概率和"±离散度"校准时可以用 |
| EMOS / NGR | Gneiting et al., 2005 | 用集合的均值和离散度，拟合出校准后的正态分布 | 同上，适合输出"可信区间" |
| 序贯聚合 / 在线学习 | Mallet et al., 2009；Thorey, Mallet & Baudin | 用指数梯度（EG）等在线算法实时更新权重，有理论上的遗憾界保证；Météo-France 和 EDF 都用过 | 可以作为第三阶段的备选算法 |
| 预测组合之谜 | Stock & Watson, 2004；Smith & Wallis, 2009 | **等权平均经常胜过"估计出来的最优权重"**，原因是估计权重本身有误差 | **非常重要**：自适应权重必须向先验或等权收缩，不能过度相信短期统计 |

## 2. 业务系统

| 系统 | 做法 | 可借鉴 |
|---|---|---|
| **NOAA National Blend of Models** | 按格点、预报时长、要素分别用"衰减平均"跟踪每个模型的偏差并订正；权重用"衰减平均 MAE"（近期表现好的权重高），也用专家权重和按分辨率加权；还用分位数映射订正整个分布。2026 年的 v5.0 计划改成预设权重，更偏向高分辨率模型 | **几乎可以直接照搬到我们的 P5**：衰减平均偏差订正 + 衰减平均 MAE 权重，简单、经过业务验证，而且只需要很少的状态 |
| **英国气象局 IMPROVER**（开源，GitHub metoppv/improver） | 把从 15 分钟到 2 周的各种预报无缝衔接；在概率空间里融合；权重随预报时长平滑过渡 | 权重按预报时长**平滑过渡**（不会在第 48 小时突然切换模型）；降水在概率空间里融合 |
| **meteoblue mLM**（商业） | 机器学习后处理；有站点数据的地方，学习"历史预报 vs 实测"，输出订正后的单点预报；目前只用于气温、露点、风速 | 证明了"有观测的单点订正"收益很大：官方报告称 MAE 比最好的单个全球模型低 24–44%（厂商自己的数据，未见独立验证） |

## 3. 开源项目和 App

| 项目 | 做法 | 与我们的差别 |
|---|---|---|
| **MeteoCompare**（Android，Apache-2.0，github.com/Pat0chat/meteocompare） | 21 个模型；**同源模型共享投票权重**，避免同一谱系的变体虚增可信度；把"模型一致程度"和"本地历史可靠性"分开处理；有 4 个可以对比的融合引擎 | **目前最接近的项目**。"按上游去重"这个思路它已经有了，所以不能算我们的原创；做 P5 之前应该细读它的代码和文档 |
| **MeteoModels**（网页，未见许可证） | 每个模型的得分 = 区域加分 + 分辨率加分 + 地形加分 + 基础准确度分，归一化后加权平均，权重低于 5% 的剔除；不用观测数据定权重 | 和我们 P2 的"先验权重"类似，但没有本地评估，也没有按预报时长区分 |
| **HA-Median-Weather**（Home Assistant 插件） | 对多个天气实体取中位数 | 只有稳健统计，没有权重 |
| **Breezy Weather**（Android，开源） | 自动推荐当地气象局作为主数据源，缺的功能用次要数据源补上 | 是"补全"而不是"融合"；但它"按地区推荐当地数据源"的列表可以参考 |
| **Open-Meteo best_match** | 按位置挑选最合适的模型，再拼接不同的预报时段 | 是"挑选"而不是"加权"；我们已经把它当作一个数据源 |

## 4. 借鉴清单（落到规划里）

| 借鉴什么 | 来源 | 放进哪个阶段 |
|---|---|---|
| 按预报时长分档设置权重，档与档之间平滑过渡 | IMPROVER、NBM | P2 |
| 同源模型共享权重（按上游去重） | MeteoCompare | P2 |
| 先验权重 = 区域 + 分辨率 + 地形 | MeteoModels、NBM v5 | P2 |
| 衰减平均偏差订正（按地点 × 源 × 要素 × 时长） | NBM | P5 |
| 衰减平均 MAE 权重 | NBM | P5 |
| 向先验或等权收缩；任何自适应方案都必须在回放测试中**同时胜过等权和先验权重**，才允许启用 | 预测组合之谜 | P5 |
| 在线学习（EG）作为对照算法 | Mallet 等人 | P5（可选） |
| 降水用概率融合；用 BMA / EMOS 校准"±离散度" | IMPROVER、BMA、EMOS | P5 之后 |

### 关于"借鉴"的边界

- **论文里的算法**：可以自己实现，在 README 和代码注释里注明出处。
- **别人的代码**：只参考思路，不复制代码。确实需要复用时，要遵守对方的许可证，比如 Apache-2.0 要保留版权和 NOTICE。
- 我们自己用 JavaScript 实现。公开仓库时，在 README 里放一节"致谢与参考文献"。

## 参考链接

- NBM 文档：https://blend.mdl.nws.noaa.gov/nbm-documentation
- NBM 2015 年报告（MAE 加权优于等权）：https://www.weather.gov/media/mdl/Veenhuis_Presentation2015.pdf
- NBM v5.0 变更通知：https://www.weather.gov/media/notification/pdf_2026/scn26-24_Updated_NBM_V5.0_aac.pdf
- IMPROVER：https://improver.readthedocs.io/en/stable/about.html
- meteoblue mLM：https://docs.meteoblue.com/en/services/weather-stations/mLM-forecast
- 预测组合综述：https://arxiv.org/pdf/2205.04216
- 解开预测组合之谜：https://arxiv.org/pdf/2308.05263
- 多模型序贯学习：https://centaur.reading.ac.uk/100502/8/qj.4177.pdf
- MeteoCompare：https://f-droid.org/en/packages/com.meteocompare.app/
- MeteoModels：https://meteomodels.vercel.app/about.html
- 开源 App 汇总（检索结果）：https://github.com/tu-nguyen/multiWeather 、https://community.home-assistant.io/t/median-weather-entity-average-weather-entity-now-for-hacs-on-github/1014915
