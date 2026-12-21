# 固定业务规则与独立复算

　　[用例](suite.json)中每个 `requirements[].assertions` 都指向本用例的必需检查。普通演示报告可作事后分析。正式单目标报告必须附上登记，验收决定必须声明用途。即使重算了全部引用摘要，换策略、换评测方或事后才登记，仍无法取得正式通过。[登记与事后分析](../coordination/standing-unity/README.md#4-单目标验收的登记)

　　[套件](suite.json) 固定任务输入、[初始状态](initial-state.json) 和独立业务规则。每个用例跑一次，规则由检查器 ID、版本和配置共同标识。[协议第 4 章](../../../protocol.md)

| 检查 | 固定规则 | 原始事实 |
| --- | --- | --- |
| 公开编译 | [process 规则](public-compile.rule.json)，固定调用资源与实现版本、成功退出码 | [进程记录](../tasks/candidate-cooldown-bug/compile.evidence.json)与[日志](../tasks/candidate-cooldown-bug/compile.output.log) |
| 第二次冷却到期 | [JSON 等值规则](bug-rule.json)，期望 30 | 基线观测 20，协作组观测 30。 |
| 重新充能 | [NUnit 规则](feature-rule.json)，固定测试调用及 `CooldownTests.RechargeAllowed` | [进程记录](../tasks/candidate-cooldown-feature/business.evidence.json)与[原始 XML](../tasks/candidate-cooldown-feature/business.output.xml) |

　　检查器 `urn:adeap:checker:json-equals` v1 从原始记录的指定 JSON Pointer 重算等值。检查器 `urn:adeap:checker:process-tests` v1 先核对实际调用摘要。process 模式核对完整进程的实际退出码；nunit3 模式核对运行、套件和测试终态，明确的运行级及 SetUp/TearDown 失败计失败，未能核实的终态冲突为未知。已完成固定调用的非成功退出独立成立，XML 丢失不会抵消它。未结束、超时、输出不可读或测试缺失为证据不足。未知 ID、版本或格式明确报告不支持，不能作为等值检查执行。

　　[基线报告](baseline.report.json)与[协作组报告](candidate.report.json)引用实际快照和原始记录。合法交付及独立检查通过后，宿主诊断标签不会把业务结果改成失败。公开提交检查与独立业务检查分别复算，使用同一产物摘要。生产者及实际调用事实由可信本地记录核实。

　　[验收策略](policy.json) 对每个用例要求至少一个已判定试次及一个通过试次，并把 `business` 纳入试次评分。`hardChecks` 另列一票拒绝的硬条件，本例省略。满足计数门槛后，其他未知试次仍如实保留；缺失必需硬检查会阻止通过。必要证据保留 86400 秒，过期后仍可读取则继续复算，实际缺失按本次可核验事实处理。

　　进程记录、日志及 XML 均为离线样例，验证的是原始格式解析与判定规则。正式运行应由宿主采集真实检查记录，并核实相同的调用、产物和来源。

## 试次及验收门槛

　　例如三个试次为 `[pass, unknown, pass]`，且 `minDecided = minPassed = 1`，两个计数门槛均已达到。在硬检查和其他验收条件满足时可接受，第二个试次仍保留为未知。[验收规则](../../../protocol.md#46-报告与验收策略)
