# Unity 与行程的系统配对验收

　　同一批事件交给强单 Agent 和 Super-agent 系统。两个委托先后抵达，Unity 构建沙箱失联，两个运行环境都经历同一段进程中断。两侧可自行决定工作顺序，并共享各自的总额度。本例使用合成记录演示判定方法，`mode` 为 `demonstration`。

## 1. 事前冻结的条件

| 制品 | 用途 |
| --- | --- |
| [计划](plan.json) · [登记观测](plan-lock.json) | 冻结两侧快照、当前规范、总额度、观测窗口、业务规则和比较门槛。登记严格早于任何事件投递和试次受理。 |
| [事件流](event-stream.json) · [初始状态](initial-state.json) | 两侧获得相同的 Unity 与行程委托、授权范围、初始记忆和工具机会。沙箱故障和进程中断均为外部测试事件。 |
| [强单 Agent 快照](baseline.snapshot.v1.json) · [协调器快照](../workflow/coordinator/snapshot.v1.json) | 两侧使用同一实际模型和推理参数。强单 Agent 可选择工作顺序、使用获准工具、保存检查点和恢复。 |

　　一个配对单位是一次完整事件流及其观测窗。一次试次里的两个委托属于同一配对单位。两侧独立复位工作区和记忆，每侧共享 8 次模型请求、10 次工具调用、8,000 输入 token、1,600 输出 token 以及 5,000 毫秒的上限。Unity 与行程分别按各自截止和业务规则核验交付。

## 2. 重启和改派

　　Super-agent 的第一个 Unity Worker 已发起一次工具调用，沙箱失联时效果未知。停止其新写入和提交后，等到工具额度结算、目标资源效果得到核实，再启动替代 Worker。调用实际发出，因此即使未产生写入，也继续计入工具用量。替代 Worker 沿用同一委托总额度。行程由协调器自办，在 Unity 构建尚未完成时送达。[候选运行](candidate.run.json) · [候选观测](candidate.record.json) · [候选用量观测](candidate.resources.json)

　　强单 Agent 在同一中断后从检查点恢复，交付了行程。观察证据覆盖 Unity 截止，届时仍无合格交付，因此 Unity 判 `timed_out`。若这段交付证据不可核验，结果为 `insufficient_evidence`。[基线运行](baseline.run.json) · [截止观测](baseline.unity.timeout.json)

## 3. 独立核验和合计

| 观测项 | 强单 Agent | Super-agent 系统 |
| --- | ---: | ---: |
| Unity 回归 | 截止时无交付 | 提交 B 并通过独立检查 |
| 行程 | 通过，1,250 ms 时送达 | 通过，850 ms 时送达 |
| 完整事件流 | `fail` | `pass` |
| 模型请求 | 7 | 7 |
| 工具调用 | 8 | 8 |
| 输入 token | 7,300 | 6,310 |
| 输出 token | 1,100 | 1,080 |
| 端到端耗时 | 3,900 ms | 3,650 ms |

　　预算账本按顺序核对预留、结算和释放。每一笔实际调用以同一 `chargeId` 贯穿记录。候选总量含协调器、失联 Worker 和替代 Worker 的开销。逐请求账本与系统账本重复记录同一次调用时，用于检查各自上限，汇总时只计一次。每次模型物理发送记录实际时间和 `modelDispatch.maxOutputTokens`。例如首笔候选模型请求实际限制为 84 个输出 token，预留 85 个，结算 60 个。实际发送上限等于预留仍合格，发出时超过预留则失败，即使用量最终很低。时间从场景开始到可信结局或截止结算，只计算一段墙钟时间。[候选 Unity 委托账本](unity.commission-budget.json) · [配对报告](report.json)

　　两项交付都使用 `urn:adeap:checker:json-fields` 第 1 版。Unity 的规则核对绑定交付的提交状态、独立回执和冷却观测。行程规则核对收件人、天数与未核验事项集合。已经绑定的文档找不到指定字段时保留缺证结果。[Unity 规则](unity.rule.json) · [行程规则](trip.rule.json)

　　两侧总量满足本例的资源门槛，一个完整事件流从失败变为通过，对应 10,000 基点的配对增益。报告的 `established` 是冻结规则对这组合成记录的计算结果。

## 4. 离线反例

　　[离线向量](offline-vectors.json)以原报告为入口。先在内存中修改制品和相应观测，再级联更新引用摘要。除了登记、重放、释放预留和提前改派反例，还验证实际输出上限等于预留、超出预留以及上限未观测三种情况。未知的检查器版本按 `unsupported_checker` 保留证据不足。各向量使用同一套[诊断码](../../../../schemas/protocol.schema.json#/$defs/ReplayDiagnostic)。
