# 数据源清单：哪些权威平台能用、怎么用

> **调研记录**（2026-11-19）：各平台的条款和接口可能已变化，接入前要重新核对。现状见 [docs/README.md](README.md)。

> 调研日期：2026-11-19。"已实测"表示这次从本机或实验室服务器实际请求成功过；其余条目来自官方页面或第三方文档，接入前要再核对官方文档和条款。
> 配套文档：[weight-training-plan.md](weight-training-plan.md)（执行计划）、[training-spec.md](training-spec.md)（训练规格）、[fusion-design.md](fusion-design.md) 3.2 节（早期的平台列表）。

## 先回答：现在是爬虫还是 API？

**几乎全部是官方或有文档的 API，以及公开的数据桶，不爬网站。**

| 用途 | 来源 | 方式 |
|---|---|---|
| 各模型的历史预报 | Open-Meteo Previous Runs / Historical Forecast | 公开 API |
| 机场历史实测 | IEM 的 METAR 存档 | 公开 API（`/cgi-bin/request/asos.py`） |
| 国家气象站历史实测 | NOAA GHCNh | AWS 公开数据桶 `s3://noaa-ghcnh-pds`，直接下载文件 |
| 机场实时报文 | aviationweather.gov | 官方 Data API（JSON） |
| 和风、HKO、NWS、DWD | 各自的官方 API | 和小组件里已经在用的一样 |
| 唯一的"爬"：网页时光机支线 | Wayback Machine 的历史快照 | 解析存档的网页；只是一条验证支线，而且实验室网络访问不了 archive.org，只能在本机跑 |

## 机场数据能不能用到小组件里

**能，而且不需要爬虫。** 美国航空气象中心的官方 Data API 免费、免 Key，全球机场都能查：

```
https://aviationweather.gov/api/data/metar?ids=ZGGG,VHHH,VMMC&format=json
```

2026-11-19 已实测，返回广州白云、香港、澳门三个机场的气温、露点、风、气压和原始报文。

所以机场数据有两个用途：

1. **训练**：IEM 的存档作为历史真值，见 [training-spec.md](training-spec.md)。
2. **小组件的实况源**：离用户最近的机场（比如 30 km 以内）作为一个观测源加入实况融合，权重按距离和海拔差衰减，参数由训练给出。注意机场在城郊、气温只报到整数度，所以它不会单独决定卡片上的数字。

## 平台清单

列说明：**实况** = 能拿到站点观测；**预报** = 能拿到预报；**历史** = 能拿到过去的预报；**小组件** = 能否作为数据源接入小组件；**训练** = 能否参与权重训练。

### 全球

| 平台 | 实况 | 预报 | 历史 | 认证 / 条款 | 小组件 | 训练 | 状态 |
|---|---|---|---|---|---|---|---|
| Open-Meteo（各国模型） | 模型值 | ✅ | ✅ 约 2024-01 起 | 免 Key；免费版限非商业用途，每天 < 1 万次（按变量数和天数折算）；数据 CC BY 4.0 | 已接入 | 主力 | 已实测 |
| aviationweather.gov（METAR） | ✅ 全球机场 | — | — | 免 Key，官方 | **建议接入** | 实时真值 | 已实测 |
| IEM METAR 存档 | ✅ | — | ✅ 几十年 | 免 Key，有频率限制 | — | 历史真值 | 已实测（中国 110 站） |
| NOAA GHCNh | ✅ | — | ✅ | 公开数据桶 | — | 补充真值（滞后约一个月） | 已实测（中国 209 个国家站） |
| WMO WIS2 全球交换 | ✅ 各国 SYNOP | — | — | MQTT 订阅，公共账号；数据是 BUFR 格式，需要解码 | 以后可选 | 可选 | 未实测；工作量大，暂不做 |
| OpenAQ（空气质量观测） | ✅ | — | ✅ | 需要 Key（v3） | 待定 | 空气质量真值 | 待核实 |

### 中国大陆、港澳台

| 平台 | 实况 | 预报 | 历史 | 认证 / 条款 | 小组件 | 训练 | 状态 |
|---|---|---|---|---|---|---|---|
| 和风天气 | ✅ | ✅ | ❌（"时光机"接口只有过去 10 天的**实况**） | Key；每月 5 万次免费 | 已接入 | 只能靠自己存档 | 已在用 |
| 中国气象数据网 data.cma.cn | ✅ | ✅ | 部分 | 需要实名注册，用户分普通、个人实名、科研三级；部分气象数据有密级，分享受限 | ❌ 条款不适合公开软件 | 也许可以申请科研账号，供离线训练用 | 待核实，建议以课题组名义咨询国家气象信息中心 |
| 香港天文台 | ✅ 各站逐 10 分钟 | ✅ 9 天 | ❌ | 免 Key；官方说明开放数据**可商用、免费**，需注明来源 | 已接入 | 存档 + 本地学习 | 已实测 |
| 澳门地球物理气象局 | ? | ? | ? | 没有找到公开 API 文档 | 暂不接入 | 用澳门机场 VMMC 代替 | 待核实 |
| 台湾中央气象署 | ✅ 自动站（O-A0001-001） | ✅ 乡镇预报（F-D0047-xxx） | ❌ | 需要注册拿授权码 | 可接入（需要 Key） | 存档 | 待核实 |

### 亚洲其他

| 平台 | 实况 | 预报 | 历史 | 认证 / 条款 | 小组件 | 训练 | 状态 |
|---|---|---|---|---|---|---|---|
| 日本气象厅 bosai JSON（含 AMeDAS） | ✅ | ✅ 府县级 | ❌ | 免 Key；网站内容适用"公共数据许可 1.0"（兼容 CC BY 4.0），但这些 JSON 接口没有正式文档，可能会改 | 可接入（注明出处） | 存档 | 待核实 |
| 韩国气象厅 API Hub | ✅ | ✅ 5 km 网格 | ❌ | 注册需要韩国手机号验证 | 很难 | — | 门槛高 |
| 新加坡 NEA（data.gov.sg） | ✅ 各站逐分钟 | ✅ 24 小时 / 4 天 | ❌ | 新加坡开放数据许可；有 Key 申请队列，可提高额度 | 可接入 | 存档 | 待核实 |

### 欧美

| 平台 | 实况 | 预报 | 历史 | 认证 / 条款 | 小组件 | 训练 | 状态 |
|---|---|---|---|---|---|---|---|
| 美国 NWS | ✅ | ✅ | ✅ NDFD 存档（AWS，2020 年起） | 免 Key，要求 User-Agent | 已接入 | **可以离线训练** | 已在用 |
| 德国 DWD（Bright Sky 封装） | ✅ | ✅ MOSMIX | ❌（开放数据只保留近期） | 免 Key | 已接入 | 存档 | 已在用 |
| MET Norway | Frost API（需要 Key） | ✅ Locationforecast | ❌ | User-Agent 要带联系方式 | 规划中 | 存档 | 待接 |
| 英国 Met Office DataHub | — | ✅ | ❌ | Key；每天 360 次免费 | 规划中 | 存档 | 待接 |
| 法国 Météo-France | ✅ | ✅ | ❌ | Token | 规划中 | 存档 | 待接 |
| 加拿大 ECCC | ✅ | ✅ | 部分 | 免 Key | 规划中 | 存档 | 待接 |

## 优先级建议

1. **马上做**：小组件接入 aviationweather.gov 的机场实况。免 Key、全球可用、权威，对"当前温度"的提升最直接。
2. **存档器里加上**：香港天文台的全部站点实况（不止一个站）、日本气象厅、新加坡 NEA。这些都免 Key，越早存越好。
3. **需要你去申请 Key 的**：台湾中央气象署、MET Norway Frost。用不用取决于你关心哪些地区。
4. **需要正式沟通的**：中国气象数据网的科研账号。如果能申请下来，大陆的真值站点会从约 300 个变成几千个。
5. **暂不做**：韩国（注册门槛高）、澳门（没有公开 API）、WIS2（BUFR 解码工作量大，收益和 GHCNh 重叠）。

## 参考

- aviationweather.gov Data API：https://aviationweather.gov/data/api/
- IEM ASOS/METAR 下载：https://mesonet.agron.iastate.edu/request/download.phtml
- NOAA GHCNh：https://www.ncei.noaa.gov/products/global-historical-climatology-network-hourly ；AWS：https://registry.opendata.aws/noaa-ghcnh/
- NDFD on AWS：https://registry.opendata.aws/noaa-ndfd/
- Open-Meteo 条款：https://open-meteo.com/en/terms ；价格和调用次数折算：https://open-meteo.com/en/pricing
- 香港天文台开放数据：https://www.hko.gov.hk/en/abouthko/opendata_intro.htm
- 台湾中央气象署开放数据：https://www.cwa.gov.tw/V8/E/information.html
- 日本气象厅版权说明：https://www.jma.go.jp/jma/en/copyright.html
- 新加坡 data.gov.sg 天气：https://data.gov.sg/collections/2212/view
- 韩国气象厅数据说明：https://data.kma.go.kr/community/nuriLovePopup.do
- WIS2 训练材料：https://training.wis2box.wis.wmo.int/practical-sessions/connecting-to-wis2-over-mqtt
- 中国气象数据网实时数据介绍（第三方）：https://geo.malagis.com/navigating-realtime-meteorological-data-on-china-meteorological-data-service-network.html
