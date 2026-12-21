# 定义、冻结与切换

　　每个 Agent 或组使用一个目录。`agent.manifest.json` 是发现入口，`agent.definition.json` 是编辑入口。运行读取 manifest 指向的冻结版本，不重新解释编辑中的定义。[协议第 1、2 章](../../../protocol.md)

　　冻结配置的 `definition` 指向目录内不可变的 `source.v1.json`。组的源快照也引用成员的源快照，编辑任一 `agent.definition.json` 都不会改变旧版本的引用闭包。

| 对象 | 发现入口 | 可编辑定义 | 冻结版本 |
| --- | --- | --- | --- |
| 强单 Agent | [solo](solo/agent.manifest.json) | [定义](solo/agent.definition.json) | [v1](solo/revision.v1.json) |
| 开发组长 | [lead](lead/agent.manifest.json) | [定义](lead/agent.definition.json) | [v1](lead/revision.v1.json) |
| 开发人员 | [developer](developer/agent.manifest.json) | [定义](developer/agent.definition.json) | [v1](developer/revision.v1.json) |
| 测试人员 | [tester](tester/agent.manifest.json) | [定义](tester/agent.definition.json) | [v1](tester/revision.v1.json) |
| Unity 通用开发组 | [unity-team](unity-team/agent.manifest.json) | [组定义](unity-team/agent.definition.json) | [v1](unity-team/revision.v1.json) · [v2 策略](unity-team/revision.v2.json) |

　　组长可以选择成员并委派，开发人员只写获准路径，测试人员在本例中只读。组长承担最终审核与提交。组定义使用 `selection: on_demand`，具体任务在 `TaskPlan.members` 选择成员。角色与能力没有绑定特定玩法、场景或资源。

　　[组生效配置](unity-team/effective.v1.json) 绑定成员版本和策略。[单 Agent 生效配置](solo/effective.v1.json) 绑定固定模型、参数、工具映射及提示渲染与模板摘要。[渲染规则](shared/renderer.json) 与[模板正文](shared/templates.json) 可独立查看，改动后重新冻结。[工具契约](shared/edit-tool.json) 的逻辑 ID 经生效配置绑定到宿主的 `edit_project`。

　　[单 Agent v2](solo/revision.v2.json) 将每输入模型轮次上限从 6 改为 5。[切换记录](solo/switch.json) 与[回退记录](solo/rollback.json) 指向完整版本并给出可核对的配置差异。本例 manifest 仍指向 v1，现有任务和配对报告都使用 v1。

　　`general` 的 `parameters` 为 `{}`。决策型只需填以下业务参数，`maxModelRounds` 固定为 1，结果形状由该 Agent 的 `capability.outputSchema` 约束。

```json
{
  "agentType": "decision",
  "parameters": {
    "question": "是否需要代码审查？",
    "choices": [
      {"id": "yes", "criteria": "涉及可执行代码"},
      {"id": "no", "criteria": "只涉及文档"}
    ],
    "onInsufficientInput": "ask"
  },
  "maxModelRounds": 1
}
```

　　探索汇报型的参数固定目标与待查主题，至少配置一个工具及两次模型请求额度。最终仍须按输出 Schema 校验，并用业务检查核对报告内容。

```json
{
  "agentType": "research-report",
  "parameters": {
    "objective": "核实冷却失败的原因",
    "topics": [
      {"topicId": "second-expiry", "question": "第二次到期是否被覆盖？"}
    ]
  },
  "maxModelRounds": 3
}
```

　　新增的 [Unity 组 v2](unity-team/revision.v2.json) 只调整冻结的 `policy.execution`，成员仍用原版本。入口当前选择 v2，原 v1 任务与报告继续引用 v1。v2 的复核规则、返工上限和收尾预留尚未执行验证。
