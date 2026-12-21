# ADEAP v0.5 Schema 使用说明

　　[protocol.schema.json](protocol.schema.json) 规定 JSON 文档有哪些字段、哪些字段必填，以及字段允许的值。它使用 JSON Schema 2020-12，包含 17 类核心文档和配套的辅助结构。

| 想了解什么 | 阅读入口 |
| --- | --- |
| Agent 如何运行，什么情况下通过或拒绝 | [协议正文](../protocol.md) |
| 某种文档的字段和格式 | [Schema](protocol.schema.json) |
| 文件怎样组织、引用和验收 | [核心示例](../examples/core/README.md) |
| 旧报告当时使用的规则和材料 | [历史资料](../archive/README.md) |

## 1. 选择要校验的文档

　　完整协议文档使用根 Schema 校验。已经知道文档类型时，可以使用 `#/$defs/<名称>`，例如 `#/$defs/TaskResult`。校验器须开启 `date-time` 格式检查。

| 用途 | 文档类型 |
| --- | --- |
| 定义与发布 | `AgentDefinition`、`AgentGroupDefinition`、`EffectiveConfiguration`、`AgentRevision`、`AgentManifest`、`VersionChange` |
| 本地执行 | `TaskPlan`、`TaskCheckpoint`、`TaskResult`、`RunRecord`、`CheckReceipt` |
| 业务评测 | `EvalSuite`、`EvalReport`、`AcceptancePolicy`、`EvalDecision` |
| 配对验收 | `PairedPlan`、`PairedReport` |

　　组配置可选用 `policy.execution`。`GroupExecutionSettings` 固定复核规则、返工上限和收尾预留，`ReservedBudget` 定义预留的五项额度，见 [Unity 组 v2](../examples/core/agents/unity-team/effective.v2.json)。组内复核属于工作流门槛，与两侧共用的公开业务检查分开。

　　Schema 检查字段格式。版本是否一致、权限是否满足、证据是否可信，以及业务评分和配对统计是否正确，还须按协议正文核对。

## 2. 读懂运行记录和辅助结构

　　`TaskResult.run` 明确指向一份 `RunRecord`。它记录实际使用的配置、输入、初始状态、输出、产物、提交、参与者、工作区隔离和用量，并注明生产者、记录版本及运行模式。

| 字段或关系 | 核对内容 |
| --- | --- |
| `acceptedAt`、`admitted` | 前者是宿主受理任务的时间，后者表示执行方已接纳请求。 |
| `notStarted`、`startedAt`、提交状态 | 未启动时 `startedAt` 为 `null`。提交要求已接纳且实际开始，这些记录须互相一致。 |
| `participants[].model` | 每个成员实际使用的模型须与该成员的冻结配置一致。 |
| 顶层 `model` | 记录计划提交者实际使用的模型。正式配对还须核对所有参与者都使用计划中的模型。 |
| 记录来源 | 验收方根据已经确认可信的宿主或评测器记录核对来源。生产者名称本身不能证明授权。 |

　　以下辅助结构用于描述被引用的内容。校验时应根据引用字段确定目标类型。

| 辅助结构 | 使用位置 |
| --- | --- |
| `PromptRenderer`、`PromptTemplates` | 生效配置中的渲染器与模板。 |
| `HoldoutRecord`、`IndependentUnitsRecord`、`IndependentUnit` | 配对计划中的留出题与独立单位。 |
| `BaselineQualification`、`RegistrationRecord` | 基线选择依据与正式报告的事前登记。 |
| `CheckerRule`、`CheckerConfiguration` | 套件和提交检查的规则。 |
| `RawCheckEvidence`、`ProcessTestEvidence` | 检查回执所引用的原始记录。 |
| `ImplementationSupport` | [实现支持清单](../examples/core/support.json)。 |

　　Schema 的 `x-adeap-type` 注解指定 JSON 引用指向哪种结构，复算器须按该类型校验。`x-adeap-bytes` 表示直接核对原始字节，例如编译日志和 NUnit XML。普通业务输入和输出使用各自的 Schema。

## 3. 选择检查器并核对证据

　　一条规则通过 `checkerId` 和 `version` 选择检查器。回执和原始记录使用 `checkerVersion` 标明对应版本。参考复算器提供以下两种检查器，版本均为 `1`。

| 检查器 ID | 如何复算 |
| --- | --- |
| `urn:adeap:checker:json-equals` | 按固定 JSON Pointer 读取原始值，再与期望值比较。 |
| `urn:adeap:checker:process-tests` | 先核对实际调用的资源、版本、参数和实现摘要，再按规则读取进程退出记录、原始日志或 NUnit XML，计算结果。 |

　　未知 ID 或版本报告 `unsupported_checker`。具体配置见 `JsonEqualsRule`、`ProcessTestsRule` 和 `CheckInvocation`。

## 4. 保留原始含义和版本依据

- `Usage` 中的 `null` 表示未知。工具调用预算可以为 0。
- 活跃示例的文本使用 LF。文件产物和原始检查输出按原始字节计算摘要，JSON 引用使用 JCS 摘要。
- `0.5` 标识协议文档版本线。规范修订通过 Schema 摘要、实现版本和检查器版本区分。旧报告继续按原 Schema 和当时规则复算。
- 支持清单声明实现提供的能力。冻结专用清单可以不列检查器，评测能力须声明检查器。参考清单须与内置分派器一致，声明的能力仍需验证。

## 5. 运行验证

　　在仓库根目录执行以下命令，检查活动文档、引用、判定向量及不同 Git 行尾设置下的检出结果。

```powershell
python -B tests/fixtures/verify_adeap_documents.py
python -B tests/fixtures/verify_adeap_checkout.py
```
