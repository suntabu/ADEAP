# 任务、分工与提交

| 任务 | 使用同一组快照的计划 | 本次成员 |
| --- | --- | --- |
| 修复第二次冷却 | [Bug 计划](candidate-cooldown-bug/plan.json) | 组长、开发人员 |
| 增加重新充能 | [功能计划](candidate-cooldown-feature/plan.json) | 组长、开发人员、测试人员 |

　　两个计划通过 `targetSnapshot` 引用同一份组快照。冷却需求放在 `input`，成员只拿到本次任务需要的分工和写入范围。`submitBy` 固定组长，`requiredChecks` 固定提交前的公开编译检查，`checkRules` 引用对应的[公开检查判据](../evaluation/public-compile.rule.json)。组内成员共享一个根任务预算。[直接执行的单 Agent 计划](baseline-cooldown-bug/plan.json)

　　[等待检查点](candidate-cooldown-bug/waiting.checkpoint.json) 记录已用量、未决预留、原输入额度和效果未知的写入。续跑沿用这些记录，先查证 `save-1` 的实际效果。恢复无法证明未发送或未写入时，保持等待，不能以新操作 ID 重发相同外部写入。[协议第 3 章](../../../protocol.md)

　　[组任务结果](candidate-cooldown-bug/result.json) 引用计划、实际快照、最终文件和检查回执。`submission.artifactSetDigest` 绑定按规范路径排序后的产物集合，公开检查和独立业务检查都引用该摘要。[公开编译回执](candidate-cooldown-bug/compile.receipt.json) · [独立业务回执](candidate-cooldown-bug/business.receipt.json)

　　[单 Agent Bug 结果](baseline-cooldown-bug/result.json) 的公开编译检查通过，宿主按已满足的提交规则提交；[独立业务检查](baseline-cooldown-bug/business.receipt.json) 仍发现第二次到期错误。宿主提交表示产物已按权限保存，业务是否通过继续由独立规则判定。

　　执行机制设计另见 [Bug v2 计划](candidate-cooldown-bug/plan.v2.json)与[功能 v2 计划](candidate-cooldown-feature/plan.v2.json)。两者使用[同一组快照 v2](../agents/unity-team/snapshot.v2.json)，按严格名单确定成员。公开检查仍为 `compile`，组内复核由快照内的 `execution.reviewRule` 控制。它们是未执行的计划，没有新运行记录、回执或分数。

　　[Bug v3 计划](candidate-cooldown-bug/plan.v3.json)和[功能 v3 计划](candidate-cooldown-feature/plan.v3.json)引用当前 v3。协调器在组内负责派发，两个 `TaskPlan.members` 仍只列出各自的业务执行成员。[协调记录](../coordination/records/unity-team-v3-overlap.json)

　　复核与返工的离线测试构造了拒绝、启动一轮返工、重新复核的原始记录。沿 `TaskResult.run → RunRecord.workflowReview.events → CheckReceipt.evidence` 可以追查复核者和所审产物。检查点的 `reworkRounds` 记录暂停时已启动的轮数。[复核与返工测试](../../../../../tests/fixtures/test_adeap_workflow_review.py)
