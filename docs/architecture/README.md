# Super-agent and host boundaries · 持续协作

A team divides work inside one task. A Super-agent coordinates across tasks and user interactions. A worker can itself be a team. Read the [global assistant](../spec/examples/core/coordination/workflow/coordinator/agent.manifest.json) alongside the [Unity team](../spec/examples/core/agents/unity-team/agent.manifest.json) and [memory organizer](../spec/examples/core/agents/memory-organizer/agent.manifest.json).

```mermaid
sequenceDiagram
    participant U as User
    participant S as Super-agent
    participant H as Host
    participant W as Unity team
    participant M as MemoryAgent
    U->>S: Fix cooldown
    S->>H: Request scoped assignment
    H->>W: Approved plan and budget
    U->>S: Plan travel while tests run
    S-->>U: Reply with unverified items
    W-->>H: Artifact and test receipts
    H->>M: Approved material only
    M-->>H: Proposed module changes with sources
    H->>H: Check authority and evidence
    H-->>S: Verified outcome or unresolved state
    S-->>U: Report each outcome separately
```

This diagram illustrates the protocol. The reference runner demonstrates bounded dispatch and reply. Memory organization, unattended long-term operation and full crash recovery require additional host support.

　　全局助理可以了解获准查看的任务状态。Unity 组负责具体修改。行程问题只需要直接答复时，无须把工程内容带入行程上下文。若没有合格成员，明确报告缺少的能力或向用户追问，不能自行扩大授权。

　　宿主决定哪些会话和记忆可访问。拆分申请、授权和实际新建是不同事实。只有宿主确认创建后才能对外称新会话已经建立。MemoryAgent 只对获准材料提出带来源的整理建议，宿主提交前重新核对权限。允许读取摘要不代表可以读取其私有来源。

　　恢复时应先核对原任务、已消费的事件和外部效果。一次写入是否生效尚不清楚时，先查证，不能盲目重发。复算应分别检查处理顺序、实际产物和证据是否足够。验证架构还要测并发响应、主动事件和持久恢复。比较整体效果时，两侧需处理同一事件流，计入协调器与工作任务的耗时和用量。
