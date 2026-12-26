# ADEAP v0.7 Schema 使用说明

　　当前修订为 [2026-12-24.3](../examples/core/spec-revision.2026-12-24.3.json)。Schema 约束字段形状、非空列表和正式报告的互斥引用。跨文档的修订摘要、登记时间、可信来源和断言 ID 是否对应，由复算器检查。

　　JSON Schema 2020-12 定义 28 类协议文档和辅助结构。引用一致性、权限、证据来源和验收结论按协议正文核对。[Schema](protocol.schema.json) · [协议正文](../protocol.md) · [核心示例](../examples/core/README.md) · [历史资料](../archive/README.md)

　　[个人工作助理的一天](../examples/core/coordination/day.md)用 `WindowVectorSet` 分别引用计划、记录和[独立观测](../examples/core/coordination/day.facts.json)。`CoordinationWindowPlan` 以 `inputDigest` 和 `termsDigest` 固定输入和确认条款。`CoordinationWindow` 保存待核对的运行记录。`facts` 指向的 `WindowFacts` 提供独立登记的授权、事件和物理调用等观测，仅供离线复算。见[协议 §4.9.5](../protocol.md#495-同一事实只记一次)。

　　[计划与恢复用例](../examples/core/coordination/day-safety-vectors.json)引用同一任务和两个 `TaskCheckpoint`。按 `inputs[].memberId` 核对每个成员的轮次，按在途请求的 `inputTokens` 和 `outputTokens` 核对预留。

　　日常策略位于 `behaviorPolicy.window.daily`。计划与记录的 `daily` 分别采用 `DailyPlan`、`DailyObservations`。证据索引按 `DailySources` 校验。未作决定的审批用 `ApprovalHistory`，不要虚构 `HumanApproval`。查看[完整流程和分项验收](../examples/core/coordination/day.md)。

　　跨工作日的可选策略位于 `behaviorPolicy.window.daily.continuity`。窗口计划和观测的 `continuity` 分别按 `ContinuityPlan` 和 `ContinuityObservations` 校验。启用后缺任一侧，复算时记缺证。两个[候选快照](../examples/core/coordination/day.md#37-同一天的另外十个判断)都按 `AgentSnapshot` 校验，列入候选不改变默认快照。

　　可选的 `WindowVectorSet.desktop` 引用 [DesktopPolicy](../examples/core/coordination/day.desktop.policy.json)、[DesktopActions](../examples/core/coordination/day.desktop.actions.json) 和 [DesktopFacts](../examples/core/coordination/day.desktop.facts.json)。策略以 `taskId` 和 `planDigest` 绑定原窗口，按需选择模块。动作与观测只填写已选模块。缺少配套材料时按[协议 §4.9.6](../protocol.md#496-桌面操作与决策效果)判定。参见[桌面场景](../examples/core/coordination/day.md#39-重启后谁还能操作工程)。

　　[隔天复核](../examples/core/coordination/day.md#311-隔天复核哪些结论还成立)使用 `ContinuityReviewPlan` 和 `ContinuityReviewFacts`。本地日历的时区依据按 `ZoneSnapshot` 校验，规则用 `StandingTriggerRule.schedule.calendar`，实际启动另见 `ReviewCalendar`。窗口通过 `support` 引用 `ImplementationSupport.replayModules`。未声明的复算能力不得推定可用。

　　系统配对用 `SystemInferencePlan` 登记检验方法和抽样单位，`SystemInferenceResult` 单列推断结论。正式业务门槛仍使用原来的 `thresholds` 和 `outcome`。

## 1. 选择要校验的文档

　　完整文档用根 Schema 校验，已知类型可用 `#/$defs/<名称>`。校验器须开启 `date-time` 格式检查。

| 用途 | 文档类型 |
| --- | --- |
| 定义与发布 | `SpecRevision`、`AgentDefinition`、`AgentGroupDefinition`、`AgentSnapshot`、`AgentManifest`、`SnapshotChange`、`ActivationDecision` |
| 本地执行 | `TaskPlan`、`TaskCheckpoint`、`TaskResult`、`RunRecord`、`CheckReceipt`、`TaskToolRecord` |
| 跨任务协调 | `CoordinationRecord`、`SuperAgentWorkflowRecord`、`StandingTriggerRule` |
| 业务评测 | `EvalSuite`、`EvalReport`、`AcceptancePolicy`、`EvalDecision`、`EvaluationRegistration`、`WorkflowEvaluationPlan`、`WorkflowEvaluationReport` |
| 配对验收 | `PairedPlan`、`PairedReport`、`SystemPairedPlan`、`SystemPairedRun`、`SystemPairedReport` |

| 配置 | 形状与引用 |
| --- | --- |
| 快照 | `AgentSnapshot` 内嵌可独立校验的 `EffectiveConfiguration`，可选 `sourceArchive`。快照摘要按整份文档计算，运行配置摘要按内嵌配置计算。 |
| 协调决策 | `behaviorPolicy` 固定偏好与门槛，`CoordinationDecisionPlan` 独立登记选路条件及答案。按 `decisionEvidence` 和 `HumanApproval` 核实观测，输出 `CoordinationDecisionScore`。[示例](../examples/core/coordination/decisions.md) |
| 协调控制 | `SuperAgentParameters.controlPolicy` 固定调度和停止时限，各 `eventRules[].contract` 固定来源类别、正文与重投期。快照保留相同限制。[Unity 示例](../examples/core/coordination/control.md)用 `CoordinationRecord.control` 关联执行权、时点、资源、操作和停机证据。 |
| 组成员 | `AgentDraftLink` 核对成员 `agentId`，`DraftLocation` 核对入口 `target`。组快照用 `memberId`、`agentId` 和带摘要的 `snapshot` 固定成员，装载时核对目标身份。组内权限与可选分工 `role` 配在组定义中。 |
| 复核与返工 | 可选的 `policy.execution` 使用 `GroupExecutionSettings` 和 `ReservedBudget`。组内复核属于工作流门槛，公开业务检查写入任务计划。[Unity 组 v2](../examples/core/agents/unity-team/snapshot.v2.json) |
| 协调 | 定义与快照声明协调策略。`CoordinationRecord` 关联快照、任务计划、授权和效果。执行者可预先固定快照、随所属组启用或在动态派发时锁定。[协调规则](../protocol.md#310-super-agent-协调与恢复) · [宿主协作](../protocol.md#311-宿主范围内的协作) |

## 2. 读懂运行记录和辅助结构

　　`TaskResult.run` 引用 `RunRecord`，记录实际配置、输入、初始状态、输出、产物、参与者、提交、隔离、用量及生产者、版本和模式。

| 字段或关系 | 核对内容 |
| --- | --- |
| `acceptedAt`、`admitted` | 前者是宿主受理任务的时间，后者表示执行方已接纳请求。 |
| `notStarted`、`startedAt`、提交状态 | 未启动时 `startedAt` 为 `null`。提交要求已接纳且实际开始，这些记录须互相一致。 |
| `participants[].model` | 每个成员实际使用的模型须与成员快照中的生效配置一致。 |
| 顶层 `model` | 记录计划提交者实际使用的模型。正式配对还须核对所有参与者都使用计划中的模型。 |
| `workflowReview` | 组快照采用执行策略时，记录实际复核和启动的返工批次。带执行策略的检查点记录累计 `reworkRounds`。 |
| 记录来源 | 验收方根据已经确认可信的宿主或评测器记录核对来源。生产者名称本身不能证明授权。 |

| 辅助结构 | 使用位置 |
| --- | --- |
| `PromptRenderer`、`PromptTemplates` | 生效配置中的渲染器与模板。 |
| `HoldoutRecord`、`IndependentUnitsRecord`、`IndependentUnit` | 配对计划中的留出题与独立单位。 |
| `PairedExecutionProtocol` | 留出记录引用的事前执行配置，由登记摘要一并绑定。 |
| `BaselineQualification`、`RegistrationRecord` | 基线选择依据与正式报告的事前登记。 |
| `CheckerRule`、`CheckerConfiguration` | 套件和提交检查的规则。 |
| `RawCheckEvidence`、`ProcessTestEvidence` | 检查回执所引用的原始记录。 |
| `DispatchClosure`、`CoordinationWorkerObservation` | 前者记录运行结算时确认未启动的计划成员，后者绑定 Worker 进展与实际启动、输入及产物。 |
| `GroupMemberRoles`、`BoundCoordinationWorker` | 约束组内协调成员及其执行者绑定。`owner-group` 使用协调记录里的 `ownerGroupSnapshot`。 |
| `HostAccess`、`HostRequestRecord` | 前者声明宿主协作权限及预算上限，后者保存委托的代次、用量和回执。 |
| `HostOperationRequest`、`HostOperationResponse` | 宿主协作的实时操作及响应。敏感正文可以单独传递。 |
| `SuperAgentWorkflowRecord` | 用协调入口和实际快照关联委托推进、分流授权与效果、等待裁决、记忆权限及实际发送。按断言记录观察范围和结算。启用能力为 `super-agent-workflow`。[委托全流程](../protocol.md#312-super-agent-委托全流程) |
| `SpecRevision`、`EvaluationRegistration` | 分别固定正文与 Schema 摘要，以及单目标评测的实际快照、套件、验收策略和事前登记观测。[评测登记](../protocol.md#46-报告与验收策略) |
| `StandingTriggerRule` | 定时授权和预算。用工作流的时隙结果、各代条款和承接决定复算补跑和重验。[定时回归示例](../examples/core/coordination/standing-unity/README.md) |
| `WorkflowEvaluationPlan`、`WorkflowEvaluationReport` | 保存事前锁定的事件、初始状态和断言，以及按同一计划复算的结果。工作流报告自身的登记观测须固定计划摘要。[行为验收](../protocol.md#49-super-agent-行为验收) |
| `MemoryAgentInput`、`MemoryAgentOutput`、`MemoryAgentJob` | 专用 `memory-agent` 的输入、结构化输出及由宿主生成的绑定、选择和应用回执。[调用规则](../protocol.md#31221-memoryagent-类型) |
| `DecisionOutput`、`ResearchReportOutput` | 先按类型校验结构，再按能力定义、选项、主题和真实来源复核。[Agent 类型](../protocol.md#14-agent-类型) |
| `TaskToolRecord`、`SharedBudgetLedger` | 核对工具原意图、物理尝试和效果，以及多个执行者的预留、结算和总量。[恢复与额度](../protocol.md#35-共享预算与模型轮次) |
| `ActivationDecision` | 启用可选门槛时关联具体快照、正式验收、适用范围及有效期。[启用规则](../protocol.md#271-可选启用门槛) |
| `SystemPairedPlan`、`SystemPairedRun`、`SystemPairedReport` | 固定事件窗口和共同条件，分别保存两侧运行、业务效果和总额证据。[系统级配对](../protocol.md#511-整个系统的配对验收) |
| `ImplementationSupport` | [实现支持清单](../examples/core/support.json)。 |

　　按 `x-adeap-type` 校验引用的 JSON，按 `x-adeap-bytes` 校验日志、NUnit XML 等原始字节。业务输入输出使用各自的 Schema。

## 3. 选择检查器并核对证据

　　规则通过 `checkerId` 和 `version` 选检查器，回执与原始记录填写 `checkerVersion`。以下内置检查器均为版本 `1`。

| 检查器 ID | 如何复算 |
| --- | --- |
| `urn:adeap:checker:json-equals` | 按固定 JSON Pointer 读取原始值，再与期望值比较。 |
| `urn:adeap:checker:process-tests` | 先核对实际调用的资源、版本、参数和实现摘要，再按规则读取进程退出记录、原始日志或 NUnit XML，计算结果。 |
| `urn:adeap:checker:json-fields` | 用 `WorkflowAssertionRule.expected.conditions` 固定文档、JSON Pointer 和比较方式。使用 `ReplayDiagnostic` 表示确定的复算判定与原因。 [检查器与结论](../protocol.md#42-业务判据与独立检查) |

　　未知 ID 或版本报告 `unsupported_checker`。具体配置见 `JsonEqualsRule`、`ProcessTestsRule` 和 `CheckInvocation`。

## 4. 保留原始含义和版本依据

- `Usage` 中的 `null` 表示未知。工具调用预算可以为 0。
- 活跃示例的文本使用 LF。文件产物和原始检查输出按原始字节计算摘要，JSON 引用使用 JCS 摘要。
- `0.7` 标识当前协议线。规范修订通过 Schema 摘要、实现版本和检查器版本区分。旧报告按原 Schema 和当时规则复算。见 [v0.5 Schema](../archive/reference-artifacts-v0.5/schemas/protocol.schema.json)。
- 支持清单声明实现提供的能力。仅提供快照生成或协调执行的实现可以不列检查器，声明评测能力时须列出检查器。参考清单须与内置分派器一致。

## 5. 运行验证

　　在仓库根目录执行以下命令，检查活动文档、引用、判定向量及不同 Git 行尾设置下的检出结果。

```powershell
python -B tests/fixtures/verify_adeap_documents.py
python -B tests/fixtures/test_adeap_artifact_paths.py
python -B tests/fixtures/test_adeap_workflow_review.py
python -B tests/fixtures/verify_adeap_coordination.py
python -B tests/fixtures/verify_adeap_coordination.py docs/spec/examples/core/coordination/day-integrity-vectors.json
dotnet run --file tests/fixtures/verify_adeap_coordination.cs
python -B tests/fixtures/verify_adeap_checkout.py
```
