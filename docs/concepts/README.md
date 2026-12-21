# From intention to evidence · 从定义到验收

Suppose a model says the Unity bug is fixed. A reviewer approves, but the new source does not compile. The model reply, reviewer decision and compiler result answer different questions. ADEAP records which configuration ran, what it changed and what independent checks observed.

　　例如，组长同意交付，编译却失败。需要分开看复核意见、实际提交和业务验收。沿着引用可以找到各自依据，复算时不必相信模型的自述。

```mermaid
flowchart LR
  M[Manifest] -->|editable URI| D[Definition]
  M -->|currentSnapshot| S[Snapshot]
  D -. host resolves and publishes .-> S
  S -->|group pins member snapshots| A[Agent snapshots]
  P[TaskPlan] --> S
  R[Run and receipts] --> P
  E[Evaluation] --> R
  E --> C[Independent criteria]
```

| File or record | What to inspect | Who changes it |
|---|---|---|
| [Manifest](../spec/examples/core/agents/unity-team/agent.manifest.json) | Target identity, source link, current and historical snapshots | Publisher |
| [Definition](../spec/examples/core/agents/unity-team/agent.definition.json) | Responsibilities, capability, member positions, policy | Author |
| [Snapshot](../spec/examples/core/agents/unity-team/snapshot.v2.json) | Bound values, exact member snapshots and digests | Publisher creates a new one |
| TaskPlan | Which workers may act, under which limits, for which task | Host |
| Evidence | Who acted, result, resource use and checks | Host and independent evaluator |

　　改源稿不影响当前快照。组内 `memberId` 表示位置，`agentId` 表示该位置要用的 Agent。组快照锁定成员的具体快照。成员后来另发快照，旧组仍使用原来的成员。切换默认入口不应改变历史报告所指的快照。

A mutable source link intentionally has no content digest. Check identity at resolution. Follow immutable links using the digest method specified for that artifact. Reformatting a raw-byte artifact can invalidate a reference. Consult [the specification](../spec/protocol.md) for canonical JSON and byte-level rules.
