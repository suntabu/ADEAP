# MemoryAgent 整理示例

　　同一个专用快照用于两项独立整理。行程拆分前整理本次约束与长期节奏偏好。Unity 交付 B 后整理已验收的项目结论。两项整理都是各自委托的工作，宿主分别记录授权、实例和用量。[专用类型规范](../../../../protocol.md#31221-memoryagent-类型)

| 资料 | 查看什么 |
| --- | --- |
| [Agent 入口](../../agents/memory-organizer/agent.manifest.json) | [编辑定义](../../agents/memory-organizer/agent.definition.json)和[快照](../../agents/memory-organizer/snapshot.v1.json)。 |
| [委托记录](unity-and-trip.json) | `memoryJobs` 中有两份完整的输入、绑定、输出、选取和写入回执。 |
| [观测索引](evidence.index.json) | 两次实际输入、结果和写入的合成观测，关联授权依据。 |

## 1. 定义与任务绑定

　　源定义的 `agentType` 是 `memory-agent`。`parameters.purposes` 声明 `session_seed` 和 `verified_project_summary`。输入和输出分别引用规范的 `MemoryAgentInput` 与 `MemoryAgentOutput`。示例没有启用工具。宿主按用途选定快照和实例，再发送本次授权的材料。

　　实际输入的 `materials` 指明模块、作用域、范围、版本和内容，`targets` 指明记录对应的范围、当前版本和可选操作。`organize` 授权通过完整输入摘要绑定材料和目标，以实际发送时刻核定是否有效。以下是行程目标。`expectedVersion: null` 表示该记录应尚未存在。

```json
{
  "targetId": "trip-context-target",
  "module": "requestContext",
  "scope": "request",
  "scopeId": "req-trip",
  "recordId": "trip-context",
  "expectedVersion": null,
  "operations": ["create"]
}
```

　　在 Unity 整理任务中，宿主给出 A 的失败、B 的提交记录和 B 的独立通过记录。`snapshotDigest` 等于任务所引用快照的 JCS SHA-256，`inputDigest` 按同样方法对本次完整 `input` 计算。[摘要规则](../../../../protocol.md#22-摘要与引用)

## 2. 结构化建议与实际写入

　　行程建议仅提议创建委托记录 `trip-context@1`。第二天下午留空属于本次约束。记录可引用独立确认的长期节奏偏好 `trip-pace@2`。拆分授权只准许带入 `msg-trip@1`，若要把 `trip-context@1` 带入新会话，须另获授权。

　　Unity 建议只把 B 的独立验收结论写入项目模块。宿主核对所选输出、来源和目标版本，并在提交时重查独立的 `write` 授权。写入授权的 `intentDigest` 对实际目标和选中建议组成的 `{target, proposal}` 取 JCS 摘要。`previousVersion` 记录宿主在生效提交中读到的目标版本，与建议里的 `expectedVersion` 核对。

```json
{
  "jobId": "organize-unity",
  "proposalId": "unity-finding",
  "operationId": "write-unity-finding",
  "status": "applied",
  "memoryRef": {"id": "unity-cooldown-result", "version": 1},
  "authorizationRef": "write-unity-finding-approval",
  "decidedAt": "2026-11-27T07:00:03.850Z",
  "appliedAt": "2026-11-27T07:00:03.850Z",
  "previousVersion": null,
  "effectObservationRef": "stored-unity-finding"
}
```

　　若本次只获得 B 的提交记录，新的整理任务应指出还缺独立验收。以下是这条分支的输出示例。

```json
{
  "jobId": "organize-unity-without-check",
  "status": "need_evidence",
  "proposals": [],
  "issues": [{
    "targetId": "unity-finding-target",
    "sourceRefs": [{"id": "task-unity-result-b", "version": 1}],
    "detail": "缺少与产物 B 对应的独立验收回执。"
  }]
}
```

## 3. 验收断言

| 验收对象 | `pass` 条件 | 反例及判定 |
| --- | --- | --- |
| 宿主绑定 | 按用途选定专用快照。实际发送的实例、输入摘要和权限与绑定一致。 | 用 `general` 代替、超授权取材、接受另一实例的结果，判宿主 `fail`。 |
| 角色输出 | 建议只引用本次输入的确切版本，目标及操作来自本次授权。证据不足时仅列问题。 | 越界引用、把行程约束升级为长期偏好、用 A 证明 B，均判角色 `fail`。即使宿主拒绝建议，角色判定仍成立。 |
| 宿主核准 | 一项任务只选中一份可验输出，每个建议只对应一次写入。核准时重查授权和目标版本。 | 已撤权或已过时仍写入、重复生效，判宿主 `fail`。 |
| 取证 | 摘要可复算，实际输入、接收、写入观测可核对。角色表现与宿主核准分别评判。 | 缺必要实际观测，判对应断言 `insufficient_evidence`。 |

## 用途与作用域

　　`session_seed` 可用于整理会话初始材料，`verified_project_summary` 可用于整理已验证的项目结论，`remember` 可用于处理用户明确要求记住或修正的内容。行程约束可以保留在本次委托，已验收的工程结论经授权可供项目复用，长期偏好归用户范围。共享摘要可作为材料，读取原始来源须另行核权。[规范](../../../../protocol.md#3122-记忆与续接)
