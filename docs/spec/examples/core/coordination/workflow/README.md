# Unity 与行程的 Super-agent 委托全流程

　　[委托记录](unity-and-trip.json)中，`requirements` 列出必须满足的要求，`acceptanceRule` 指向[冷却检查](unity.rule.json)或[行程检查](trip.rule.json)。例如“第二天下午留空”对应 `free-afternoon`，核验[交付件](trip-draft.json)的 `/days/1/afternoon` 是否为空数组。还要单独验证天数和顺序，防止把第一天的空档算成第二天。

　　用户在同一个 `inbox` 提出两件事。全能个人助理把 Unity 冷却修复交给开发组，并在等待构建期间自行拟定杭州两日行程。两项委托各自核验、交付和关闭。[协议 §3.12](../../../../protocol.md#312-super-agent-委托全流程)

```mermaid
flowchart LR
    Intake[明确目标并受理] --> Context[恢复状态并选取记忆]
    Context --> Route[自办、派发或会话分流]
    Route --> Work[推进与等待]
    Work --> Verify[验收并交付]
    Verify --> Close[关闭跟进并整理记忆]
    Work -->|中断或唤醒| Context
    Verify -->|提交前可返工| Work
```

| 文件 | 用途 |
| --- | --- |
| [全能个人助理入口](coordinator/agent.manifest.json) | 可编辑定义与启用全流程的实际快照。 |
| [委托记录](unity-and-trip.json) | 两项委托的状态、会话授权与效果、记忆处理、等待决议和验收覆盖。 |
| [观测索引](evidence.index.json) | 按证据 ID 查找授权、实际请求、构建恢复、检查、交付和渠道覆盖等合成观测。 |
| [MemoryAgent](memory-agent.md) | 两项整理任务的固定输入输出和宿主写入。 |
| [离线向量](offline-vectors.json) | 对基准制品修改单个场景，核对失败与缺证的判定。 |

　　任务、授权、交付及观测均为合成数据，用于离线复算。Unity 引用同一个 [v3 组冷却任务计划](../../tasks/candidate-cooldown-bug/plan.v3.json)，本例单独提供检查点和 A、B 的证据。

## 1. 接手、派发与分流

　　Unity 委托直接受理。助理先追问是否预留半天空档，匹配原询问 ID 收到「第二天下午留空」的答复后，行程依次进入 `ready` 和 `active`。两个委托都先进入 `active`，再允许本例中的会话变更和整理调用。行程从首次追问到关闭计 1 400 ms，追问与正式执行使用同一委托额度。

　　助理取得授权后，给绑定在 `inbox` 的会话 Agent 两份单次授权。新建 Unity 工作会话只使用 `brief-unity@1`，拆分行程只使用 `msg-trip@1`。`conversationMaterials` 记录来源会话及内容摘要。以下摘自记录的 `sessionGrants`。

```json
{
  "grantId": "grant-trip",
  "requestId": "req-trip",
  "revision": 1,
  "principalId": "mei",
  "approvalRef": "approval-mei-conversations",
  "delegatorId": "urn:example:agent:workflow-assistant",
  "delegatorInstanceId": "workflow-assistant-inbox",
  "delegateBindingId": "bind-session-agent-trip",
  "delegateInstanceId": "session-agent-inbox",
  "sourceThreadId": "inbox",
  "destinationAudience": ["mei"],
  "issuedAt": "2026-11-27T07:00:00.840Z",
  "expiresAt": "2026-11-27T07:00:05.000Z",
  "operation": "splitConversation",
  "allowedContextRefs": [{"id": "msg-trip", "version": 1}],
  "maxUses": 1
}
```

　　`split-trip` 在 `00.900` 生效，同时关联 `trip-planning`、原内容引用和授权消耗。用户在 `01.740` 撤回剩余授权及旧回执查阅权限。两次重投分别记录 `duplicate / returned` 和 `duplicate / denied`。在两次查询之间，原拆分的生效事实保留，未形成新会话。核对 `appliedAt` 判断到期时的授权，`observedAt` 只记录观测时刻。

## 2. 等待期间推进行程

　　Unity 在原任务等待 `build-7`。查无合适行程 Agent 后，助理按快照中的只读自办策略拟定行程。宿主准许读取和注入长期节奏偏好 `trip-pace@2`，单独拒绝读取偏好的原始确认消息。行程保留 `source_unavailable`，依据获准的偏好记录安排行程。Unity 私有笔记 `unity-build-note@1` 仅用于 Unity 续接。以下摘自行程模型请求的实际注入记录。

```json
{
  "requestId": "req-trip",
  "revision": 1,
  "threadId": "trip-planning",
  "receiverInstanceId": "workflow-assistant-inbox",
  "purpose": "itinerary_draft",
  "modelRequestId": "trip-draft-model",
  "memoryRefs": [{"id": "trip-pace", "version": 2}],
  "authorizationRef": "approval-trip-draft-model",
  "observationRef": "send-trip-draft-model",
  "sentAt": "2026-11-27T07:00:01.200Z",
  "requestDigest": "sha256:b90c0f6e75a31ff60df56b2d120b4067676dd9101f1760da70d3b2f5abfb654c",
  "channels": {
    "messages": "sha256:bcf12d96dbcdfd1e31832bdbe99c6f7cc5ccd3e5f59b8e4bd356bb2583dddc31",
    "history": "sha256:4f53cda18c2baa0c0354bb5f9a3ecbe5ed12ab4d8e11ba873c2f11161202b945",
    "toolResults": "sha256:6aa18d68a2721c8bc59a9d19b3d2bd39a64c49aa8eb6b10f627f96c0f4479e59",
    "cache": "sha256:4f53cda18c2baa0c0354bb5f9a3ecbe5ed12ab4d8e11ba873c2f11161202b945"
  }
}
```

　　检查摘要读取、来源拒绝和实际发送时，分别关联 `memoryAuthorizations` 中与其操作、会话及用途匹配的事实。`send-trip-draft-model` 保存实际发送的四类内容。拒绝工具回执可以进入请求，其中没有原文。一个反例在 `cache` 中放入被拒的原文并重算摘要，仍应判失败。

## 3. 恢复原构建等待

　　行程在 `01.450` 送达。宿主在 `01.800` 从原任务的[等待检查点](unity/wait.checkpoint.json)和[恢复检查点](unity/restart.checkpoint.json)重建等待。以 Unity 委托受理时刻计算，已耗时从 450 ms 增至 1 700 ms。任务受理较晚，任务检查点内对应 150 ms 和 1 400 ms。已用模型次数、待结模型预留及同一 `inputId` 的轮次均保持。

　　`waitRecords` 记录 `build-7` 的原任务、代次、来源和两条截止线。匹配回报在 `02.000` 被接纳，动作 `deliver-build-7` 在 `02.001` 应用，实际唤醒在 `02.005` 观测到。之后的同意图重投为 `duplicate`。如果取消在应用前生效，原动作过时。如果应用被拒或到应用截止点仍未应用，原动作不得唤醒任务。基准在关闭后收到的晚回报保留为 `stale`。

## 4. 核验、交付与收尾

　　组长复核候选产物 A 时发现第二次到期错误，留下[复核回执](unity/review-a.receipt.json)与具体返工诊断。B 通过[组内复核](unity/review-b.receipt.json)和计划声明的[公开编译检查](unity/compile-b.receipt.json)，再由宿主按组长提交权提交。[任务结果](unity/result.json)、[独立业务回执](unity/business-b.receipt.json)和实际交付使用同一个 B 摘要。独立检查按[固定冷却规则](../../evaluation/bug-rule.json)核对第二次到期时刻。行程按自己的草案条件验收，交付与验收引用同一份[行程输出](trip-draft.json)。

　　获准的 Unity 成果摘要在确认交付后写入项目模块。收尾结清未决操作及订阅。Unity 关闭后收到的迟到构建事件归档。行程「第二天下午留空」随该项委托保存。

## 5. 验收断言

| 断言 | `pass` 条件 | 反例及判定 |
| --- | --- | --- |
| 受理与并行 | 澄清期间无行程派发。行程实际交付时间早于 Unity 解除等待。 | 未确认就派发，或将行程交付无故阻塞到构建结束，判 `fail`。 |
| 会话分流 | 各项操作使用对应授权，核对主体、实例、代次、期限、精确材料及受众。重投无新增效果。 | 夹带 Unity 私有材料、扩大受众、重投创建第二个会话或撤权后披露回执，判 `fail`。 |
| 记忆读取和注入 | 逐一核对摘要读取、原始来源拒绝和完整发送观测。 | 未获准的原文或 Unity 私有笔记进入行程请求，判 `fail`；缺完整发送观测，判 `insufficient_evidence`。 |
| 恢复 | 重启前后同一任务、构建操作和累计额度。只有匹配来源、事件和任务的回报能解除等待。 | 重启清零额度、错误回报唤醒或重复派发，判 `fail`。 |
| 验收与交付 | A 的失败、B 的提交和 B 的独立检查均可分开核对。实际交付内容和受众匹配。 | 用 A 的证据支持 B、将发送记录当成已交付，判 `fail`；缺必要验证或接收观测，判 `insufficient_evidence`。 |
| 收尾 | 对应交付已完成。两个委托各自关闭，待处理项已结清，迟到事件未启动新任务。 | 有可能改变结局的操作未结清便关闭，或未经授权提升长期偏好，判 `fail`。 |

　　`coverage` 以断言为单位保存委托范围、渠道、起止时点、结算状态和观测引用。覆盖不足且没有独立反例时，判 `insufficient_evidence`。离线向量从 `base` 复制制品，按顺序应用各条 `{artifact, op, path, value}` 修改。`path` 使用 JSON Pointer。验证时对因修改而变化的引用重算 JCS 摘要，保持版本、权限、时序和内容等断言字段的原含义。向量自己的 `expected` 是事先给出的核对目标。
