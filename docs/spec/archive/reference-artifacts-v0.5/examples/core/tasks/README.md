# 任务、分工与提交

| 任务 | 同一冻结组的计划 | 本次成员 |
| --- | --- | --- |
| 修复第二次冷却 | [Bug 计划](candidate-cooldown-bug/plan.json) | 组长、开发人员 |
| 增加重新充能 | [功能计划](candidate-cooldown-feature/plan.json) | 组长、开发人员、测试人员 |

　　两个计划引用同一组版本。冷却需求放在 `input`，成员只拿到本次任务需要的分工和写入范围。`submitBy` 固定组长，`requiredChecks` 固定提交前的公开编译检查，`checkRules` 引用对应的[公开检查判据](../evaluation/public-compile.rule.json)。组内成员共享一个根任务预算。[直接执行的单 Agent 计划](baseline-cooldown-bug/plan.json)

　　[等待检查点](candidate-cooldown-bug/waiting.checkpoint.json) 记录已用量、未决预留、原输入额度和效果未知的写入。续跑沿用这些记录，先查证 `save-1` 的实际效果。恢复无法证明未发送或未写入时，保持等待，不能以新操作 ID 重发相同外部写入。[协议第 3 章](../../../protocol.md)

　　[组任务结果](candidate-cooldown-bug/result.json) 引用计划、实际版本、最终文件和检查回执。`submission.artifactSetDigest` 绑定有序最终产物清单，公开检查和独立业务检查都引用该摘要。[公开编译回执](candidate-cooldown-bug/compile.receipt.json) · [独立业务回执](candidate-cooldown-bug/business.receipt.json)

　　[单 Agent Bug 结果](baseline-cooldown-bug/result.json) 的公开编译检查通过，宿主按已满足的提交规则提交；[独立业务检查](baseline-cooldown-bug/business.receipt.json) 仍发现第二次到期错误。宿主提交表示产物已按权限保存，业务是否通过继续由独立规则判定。

　　执行机制设计另见 [Bug v2 计划](candidate-cooldown-bug/plan.v2.json) 与[功能 v2 计划](candidate-cooldown-feature/plan.v2.json)。两者使用同一组 v2，按严格名单确定成员，公开检查仍为 `compile`，组内复核由冻结策略 `execution.reviewRule` 控制。它们是未执行的计划，没有新运行记录、回执或分数。
