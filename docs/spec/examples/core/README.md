# ADEAP 本地核心示例

　　[本次修订](spec-revision.2026-12-23.6.json)为 `2026-12-23.6`。打开 Agent 时，沿入口的 `spec` 核对正文与 Schema。验收时，从登记或计划找到同一修订，沿 `requirements` 找到每项硬要求的检查依据。

　　先看[个人工作助理的一天](coordination/day.md)，从已有会话接手、澄清意图到并发执行、重启和交付。

　　检查 Super-agent 如何接管、调度和停止任务，见 [Unity 协调控制及中英文验收矩阵](coordination/control.md)。评估策略改动见[决策质量对照](coordination/decisions.md)。

　　同一套 Unity 开发组演示修 Bug 和加功能。冷却需求放在任务与套件中，组配置可复用。示例回执、用量和配对结果均为合成数据。[协议正文](../../protocol.md)

| 阅读顺序 | 内容 |
| --- | --- |
| [1. 定义与快照](agents/README.md) | 发现入口、编辑源定义、生效配置和切换记录。 |
| [2. 执行与续跑](tasks/README.md) | 选成员、定权限和预算、恢复与提交。 |
| [3. 业务评测](evaluation/README.md) | 固定输入和初始条件，按原始证据复算结果。 |
| [4. Agent 组配对验收](paired/README.md) | 逐对比较强单 Agent 与协作组的质量和用量。 |
| [5. 既有 Unity 观测](unity-observations.md) | 真实跑次的取证范围和结论。 |
| [6. Super-agent 本地协调](coordination/README.md) | 并行推进、崩溃重投、取消与缺证。 |
| [7. 宿主协作](coordination/host/README.md) | 同一助理派发 Unity 任务，给出行程草案。 |
| [8. Super-agent 委托全流程](coordination/workflow/README.md) | 两项委托从接手、记忆授权和会话分流走到验收、交付与收尾，含 MemoryAgent 的独立定义和整理回执。 |
| [9. Unity 定时回归](coordination/standing-unity/README.md) | 事前锁定规范与验收，演示停机补跑、用户中途改验收和重验旧产物。 |
| [10. Unity＋行程系统配对](coordination/system-pairing/README.md) | 用同一事件流比较强单 Agent 和整个 Super-agent，复算交付、总额度和 Worker 替换。 |
| [11. 工具恢复、专用输出与启用门槛](operational-assurance/README.md) | 核对写入重试和在途 token，演示决策、汇报及按快照启用。 |

```powershell
python -B tests/fixtures/verify_adeap_documents.py
```
