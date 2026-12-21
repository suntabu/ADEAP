# Unity 历史实跑观察

&#x3000;&#x3000;以下数据来自已保存的 Unity 交付试点。两侧分别使用强单 Agent 与开发、复核协作组，并从实际提交的源码运行同一份独立业务验收。本轮只整理已有记录。完整历史背景保存在 [原对照记录](../../archive/reference-artifacts-v0.4/unity-super-agent-comparison.md)，后续正式判定按 [ADEAP 第五章](../../protocol.md#5-super-agent-正式配对验收) 核对。

## 1. 质量结果

| 数据集 | 强单 Agent | 协作组 | 已观察到的结果 |
| --- | ---: | ---: | --- |
| 十题留出集 | 10/10 | 10/10 | 成功率差为 0 个百分点，未达到预设质量提升门槛。 |
| 六道难题 | 4/6 | 5/6 | 成功率提高约 16.7 个百分点。仅组通过 1 对，仅单 Agent 通过 0 对，精确单侧配对检验 `p = 0.50`，未达到 `α = 0.05`。 |

&#x3000;&#x3000;难题共十二个试次均通过宿主提交门槛，独立验收发现三个业务失败。单 Agent 占两个，协作组占一个。内部模型状态另有十次 `Failed`，其中九次为 `RoundLimit`，一次为 `TaskIncomplete`；这十次均通过宿主提交，七次又通过独立业务验收。复核时分别使用模型状态、宿主提交和独立业务验收的原始结果。

## 2. 资源与恢复

| 六对难题合计 | 强单 Agent | 协作组 | 变化 |
| --- | ---: | ---: | ---: |
| 端到端耗时（毫秒） | 843,150 | 504,414 | −40.2% |
| 输入 token | 600,047 | 364,410 | −39.3% |
| 输出 token | 29,229 | 24,892 | −14.8% |
| 实际模型请求 | 70 | 76 | +8.6% |

&#x3000;&#x3000;库存租约与节拍时钟两题在两个对照臂中共四次完成会话续接，原请求、持久检查点和续接请求可以对齐。装备交换另开独立试次进行诊断重放，两侧各返工一轮并通过 9/9 项独立测试。该结果单独保留，六对难题仍按原跑次计数。宿主崩溃恢复及更多轮次返工尚缺实际验证。

&#x3000;&#x3000;原始路由显示 `qwen4-max`，实际底层模型版本未能固定。费用缺少可核验账单，原试点也未生成新版规范要求的全部终态记录。这组观察足以描述已测任务的质量、耗时和用量，当前证据不足以签发正式的 Super-Agent 优势结论。

## 3. 原始来源

　　以下摘要按原始跑次的文件字节计算。原始运行包不随仓库分发，见[离线工具](../../../../../../archive/fixtures/AdeapUnityDeliveryPilot/)。

| 运行包与文件 | SHA-256 |
| --- | --- |
| 留出集 comparison.json · `unity-delivery-holdout-20261117-144232/comparison.json` | `a712c5398e2b9a222ad84e30a275b75e57d2b305a2f652d0eb5c66b6b3502c9a` |
| 难题 comparison.json · `unity-delivery-hard-20261117-154152/comparison.json` | `9b4ef17ebab5ed61210aca26df27f2ab3347cbc67b96b8fabd2a1960cd4c37e2` |
| 难题 host-observations.json · `unity-delivery-hard-20261117-154152/host-observations.json` | `386910d84c8fe11448771522148e2b8e9edce8594127730aba33979fed49259a` |
| 难题 mechanism-audit.json · `unity-delivery-hard-20261117-154152/mechanism-audit.json` | `bd92b27bc09422fdffd2c2c4f60fd0e0a252db200caaf0539b0a4fd3250d7521` |
| 诊断重放 comparison.json · `unity-delivery-hard-20261117-154152-diagnostic-replay/comparison.json` | `fdc6ee1904f1496e4e8db99e4afea56e4a42d5a1a011574bae4719dfda369d08` |
