# 宿主级 Super-agent 示例

　　个人工作助理通过 `hostAccess` 在同一会话跟进两项委托。宿主按授权发现能力，受理时固定执行者。[助理入口](../../agents/personal-coordinator/agent.manifest.json) · [定义](../../agents/personal-coordinator/agent.definition.json) · [完整轨迹](coordination.json)

　　含记忆、会话新建与拆分、验收交付和收尾的场景见[委托全流程](../workflow/README.md)。

## 1. 委托过程

| 委托 | 经过 |
| --- | --- |
| 修复 Unity 冷却 Bug | 受理时固定 Unity 组 v3。等待构建时可向执行者提问，原始对话读取被拒。取消仅影响该任务，迟到回复仍关联原问题。[委托](unity.request.json) · [计划](unity.plan.json) |
| 规划杭州两天行程 | Unity 等待期间，行程查询没有可见候选。助理给出只读草案，注明待核实事项。正文和发送效果见轨迹中的 `reply-trip-draft`。[委托](itinerary.request.json) |

　　两项委托共用 `threadId`，各有 `requestId`。取消按 `taskId` 生效，行程草案仍保留。任务与回执均为合成数据。

## 2. 复算操作摘要

　　从委托取 `requestId`，从回执取 `revision`，组成 `request`。加上回执的 `operationId`、`operation`、`input`，按下表补 `content`。对完整对象计算 JCS 后取 SHA-256，与九条回执的 `inputDigest` 比对。

| 操作 ID | `content` |
| --- | --- |
| `start-unity` | 任务计划的 `input` |
| `ask-unity` | 字符串 `构建目前卡在哪一步？` |
| `reply-trip-draft` | 协调轨迹的 `action.message` |
| 其余六项 | 省略 |

## 3. 能力与绑定

　　新发布的 Unity 能力可在 `capability` 下声明 `routing`。本例沿用 v3，派发时须核对项目权限和实际资源。

```json
{
  "routing": {
    "effect": "workspace_write",
    "resourceKinds": ["unity-project"],
    "requiredResources": ["unity-workspace", "unity-build"]
  }
}
```

　　已登记但没有可用快照的候选返回 `unbound`。助理可说明缺少绑定，派发须使用有效快照。

```json
{
  "target": {"kind": "agent", "id": "urn:example:agent:itinerary-planner"},
  "capabilityId": "urn:example:capability:itinerary-planning",
  "status": "unbound",
  "observedAt": "2026-11-24T08:00:01.250Z"
}
```
