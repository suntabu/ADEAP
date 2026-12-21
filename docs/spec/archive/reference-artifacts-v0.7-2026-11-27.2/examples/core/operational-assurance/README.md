# 工具恢复、专用输出与启用门槛

本示例使用合成的工作区、工具应答和评测材料。示例里的写入与模型请求均为记录，离线验算只读取制品。

## 1. Unity 写入应答丢失后恢复

[任务计划](tools/plan.json)把 Unity 冷却修复分配给开发成员。工作区中的 `Assets/Cooldown.json` 一次逻辑更新使用 `edit-cooldown` 标识。第一次物理调用 `write-1` 已发出，但宿主中断时没有收到可确认效果的应答。[中断检查点](tools/checkpoint.before.json)将该效果保留为 `unknown`，也保留尚未结算的 `hold-model-4` 所占的 900 个输入 token 和 300 个输出 token。

恢复时，宿主取得适用于相同工具绑定、目标、实参摘要和幂等键的[去重证明](tools/tool.provider-proof.json)。证明记录的保证有效期覆盖第二次实际发送。宿主再次核权，沿用原逻辑操作标识和幂等键，用新的物理调用标识 `write-2` 发出请求。受信观测确认两次实际发送只产生一次写入。[已结算的操作](tools/edit.retried.json)记录成功与结果引用。[恢复检查点](tools/checkpoint.after.json)累计两次实际工具调用，并继续保留未结算的模型用量。[原始观测](tools/tool.observations.json)

证明缺失、到期或与请求不符时，宿主继续核对原操作的效果。改变实参、目标或幂等键也不能将效果未知的旧写入视为已解决。[写入参数](tools/edit.arguments.json)

## 2. 专用 Agent 输出

| 配置 | 可复核的输出 | 判定 |
| --- | --- | --- |
| [回归分流](roles/decision.definition.json) | [选择 `hold`](roles/decision.output.json) | `choiceId` 来自已配置的选项。 |
| [回归分流](roles/decision.definition.json) | [向调用方请求回执](roles/decision.needs-input.output.json) | 缺少必要信息时，遵循 `onInsufficientInput: "ask"`。 |
| [回归调研](roles/research.definition.json) | [已核验的冷却时点和未核验的签名](roles/research.output.json) | `partial` 中的结论有对应的成功读取观测。未验证主题进入 `openQuestions`。 |

样例的业务输出通过标准类型模板约束。每个配置的 `inputSchema` 仍可以单独定义业务输入。对于调研报告，文件存在及摘要匹配只说明内容可以按摘要定位。要通过验收，还须证明同一任务确实获准读取了相关材料，且事实支持该结论。[读取观测](roles/research.observations.json)

## 3. 应用启用门槛

[生产 Unity 入口](activation/agent.manifest.json)为具体应用与能力启用了门槛。它引用明确的 [v3 快照](../agents/unity-team/snapshot.v3.json)和[登记使用的验收策略](../coordination/standing-unity/single.policy.json)。[启用决定](activation/decision.json)同时保留该门槛摘要、快照和[作用域授权](activation/authorization.json)。

被引用的[验收决定](../coordination/standing-unity/single.decision.json)通过了演示评测。门槛要求正式验收，因此本次启用判为 `denied`。候选快照仍可保留在入口供查看。更换快照、超出授权应用与能力、评测超龄或改用事后分析时，同样不能以旧评测启用。

## 4. 离线复核

[离线向量](offline-vectors.json)给出每个断言的起始制品、JSON Pointer 修改以及预期结果。修改只用于内存副本。复核时按引用方向重新计算受影响的 JCS 摘要，避免把摘要断裂误判为业务规则失败。原始观测缺失记为 `insufficient_evidence`。已有可验证证据表明改参重试、丢弃预留或引用被拒绝来源时，仍按对应规则判失败。
