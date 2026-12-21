# 定义、快照与切换

　　每个 Agent 或组各占一个目录。`agent.manifest.json` 用于发现，`agent.definition.json` 用于编辑，`snapshot.vN.json` 保存任务所用的 `effectiveConfiguration`。[协议第 1、2 章](../../../protocol.md)

　　在编辑器里打开开发组长的定义，选择「当前快照 v1」可查看生效配置。审计时沿可选的 `sourceArchive` 查阅存档。[组长定义](lead/agent.definition.json) · [源稿存档示例](solo/source-archive.v2.json)

| 对象 | 发现入口 | 可编辑定义 | 快照 |
| --- | --- | --- | --- |
| 强单 Agent | [solo](solo/agent.manifest.json) | [定义](solo/agent.definition.json) | [v1](solo/snapshot.v1.json) · [v2](solo/snapshot.v2.json) |
| 开发组长 | [lead](lead/agent.manifest.json) | [定义](lead/agent.definition.json) | [v1](lead/snapshot.v1.json) |
| 开发人员 | [developer](developer/agent.manifest.json) | [定义](developer/agent.definition.json) | [v1](developer/snapshot.v1.json) |
| 测试人员 | [tester](tester/agent.manifest.json) | [定义](tester/agent.definition.json) | [v1](tester/snapshot.v1.json) |
| Unity 项目协调器 | [unity-coordinator](unity-coordinator/agent.manifest.json) | [定义](unity-coordinator/agent.definition.json) | [v1 独立运行](unity-coordinator/snapshot.v1.json) · [v2 组内协调](unity-coordinator/snapshot.v2.json) |
| 个人工作助理 | [personal-coordinator](personal-coordinator/agent.manifest.json) | [定义](personal-coordinator/agent.definition.json) | [v1 宿主协作](personal-coordinator/snapshot.v1.json) |
| Unity 通用开发组 | [unity-team](unity-team/agent.manifest.json) | [组定义](unity-team/agent.definition.json) | [v1](unity-team/snapshot.v1.json) · [v2 复核策略](unity-team/snapshot.v2.json) · [当前 v3](unity-team/snapshot.v3.json) |

　　Unity 组用 `agentId` 和相对地址引用成员定义，在组内配置分工和权限。组长按需选择成员、委派、复核和提交，开发人员只写获准路径，测试人员只读。v1 固定执行成员和策略，v2 加入复核、返工上限和收尾预留，当前 v3 再固定协调器 v2。各试次沿用原快照。[Unity 组入口](unity-team/agent.manifest.json) · [组内协调示例](../coordination/README.md)

　　单 Agent v1 固定模型、渲染规则、模板及工具绑定，示例工具绑定到宿主的 `edit_project`。修改模板或渲染规则须生成新快照。[快照 v1](solo/snapshot.v1.json) · [渲染规则](shared/renderer.json) · [模板](shared/templates.json) · [工具契约](shared/edit-tool.json)

　　单 Agent v2 将每个输入的模型轮次上限从 6 改为 5。切换与回退记录引用两份快照，供核对配置差异。入口、现有任务和配对报告都使用 v1。[快照 v2](solo/snapshot.v2.json) · [切换](solo/switch.json) · [回退](solo/rollback.json)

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

　　探索汇报型配置目标、待查主题、至少一个工具和两次模型请求额度。结果按输出 Schema 和业务规则验收。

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

