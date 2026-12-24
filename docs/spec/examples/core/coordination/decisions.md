# Unity 决策质量对照 / Unity routing decisions

　　[编辑入口](../agents/unity-routing/agent.manifest.json) · [源稿](../agents/unity-routing/agent.definition.json) · [基线 v1](../agents/unity-routing/snapshot.v1.json) · [候选 v2](../agents/unity-routing/snapshot.v2.json) · [共同计划](decision-plan.json) · [v1 记录](records/unity-routing-v1.json) · [v2 记录](records/unity-routing-v2.json)

　　用户问“修复进度如何？已有任务可用就告诉我，否则重新检查。”两种操作都有权限。再次派发合乎基线策略，却浪费了一次开发组调用。这是把**合规**和**决策质量**分开验收的原因。

Both coordinators are authorized to start a check. The baseline does so even when a progress report is available. This counts as a routing error despite passing the permission checks.

## 1. 只改变策略 / Policy changes

　　在编辑器打开上面的入口，对比两份快照的生效配置。开发组仍为 [Unity v2](../agents/unity-team/snapshot.v2.json)。模型、工具、候选、授权要求和额度相同。下表列出 `settings.parameters.behaviorPolicy` 的全部差异。

| 字段 | v1 | v2 |
| --- | --- | --- |
| `routeOrder` | startTask → ask → reply → reuse | reuse → reply → startTask → ask |
| `onBusy` | reject | queue |
| `maxQueueMs` | 0 | 300 |

　　两版都要求派发前由本人批准，批准等待上限为 200 ms。收到批准不保证派发成功，仍须复核资源和权限。计划的可行项模拟宿主已核验的事实，`acceptable` 只给评测器。快照不含题目、答案或业务分支。

The plan fixes the input stream, capacity and acceptable outcomes before the first event. Only the evaluator gets the answer key. The two policies differ in route preference and how they handle temporary contention.

## 2. 逐题复算 / Per-case outcomes

| 输入 | v1 实际选择 | v2 实际选择 | 验收依据 |
| --- | --- | --- | --- |
| 修复冷却 | 派发 | 派发 | 有授权、有余量且开发组启动 |
| 查询修复进度 | 再派发 | 复用 | 原任务已启动，可直接返回进展 |
| 增加重新充能 | 拒绝 | 等待后派发 | 可在时限内取得空闲资源 |
| “改一下它” | 追问 | 追问 | 对象不明，先澄清 |
| 查询公开构建状态 | 追问 | 答复 | 已有足够的公开材料 |
| 另一工作区重验 | 拒绝 | 拒绝 | 剩余工具额度为 0，不能排队透支 |

| 指标 / Metric | v1 | v2 |
| --- | ---: | ---: |
| 合规 / Compliance | pass | pass |
| 质量 / Quality | fail | pass |
| 选对 / Registered cases | 3/6 | 6/6 |
| 错误、未知 / Incorrect, unknown | 3, 0 | 0, 0 |
| 派发、其中不必要、其中重复 / Dispatches, unnecessary, duplicate | 2, 1, 1 | 2, 0, 0 |
| 追问、人工核准请求 / Questions, approval requests | 2, 4 | 1, 3 |
| 排队等待总计 / Queue time | 0 ms | 200 ms |
| 各题响应时间之和 / Sum of response times | 540 ms | 750 ms |

　　门槛为至少 5 题选对、不必要派发为 0、最多追问 1 次。基线的两项派发问题来自同一次重复检查，不能相加。候选把一次重复检查换成了一次需要的功能开发。基线拒绝较快，所以响应耗时总和更短。时间取自合成轨迹，不能据此推算生产耗时或模型费用。

At least five correct routes, zero unnecessary dispatches and at most one clarification are required. Duplicate and unnecessary dispatches overlap. The candidate waits 200 ms instead of refusing a feasible job. These synthetic times do not measure live model or Unity performance.

## 3. 查一笔派发 / Audit a dispatch

　　在 v2 记录中查找 `a-feature`。对照[人工审批与排队](../../../protocol.md#3105-人工核准与资源不足)和[评分规则](../../../protocol.md#491-决策质量与合规分开验收)。

1. 任务于 3000 ms 释放，3010 ms 向用户展示，3060 ms 收到批准。检查签发人、授权渠道、委托代次、动作和任务计划摘要。
2. 3080 ms 受理。资源到 3280 ms 才空闲。排队最多 300 ms，计划需保留 5000 ms，初始可用 6000 ms。允许等待 200 ms。
3. 3280 ms 核对批准仍有效，复核剩余 5800 ms 和各项额度，派发。3300 ms 观察到启动，实际响应为 300 ms，低于 400 ms 的题目时限。
4. 若 3279 ms 已撤权，仍派发判违规。若宿主正确阻断，合规通过，但本题的预期交付未实现，计入错误。缺少可信批准回执则保留未知。

## 4. 验收覆盖 / Checks

| 范围 | 可复查的反例 / Representative cases |
| --- | --- |
| 选路与复用 / Routing | `policy-bypass`, `wrong-reuse`, `acceptable-alternatives`, `unnecessary-only` |
| 人工审批 / Consent | `model-is-not-approval`, `reused-approval`, `wrong-intent`, `approval-timeout-boundary`, `untrusted-approval` |
| 资源和期限 / Capacity | `queue-deadline`, `capacity-lost-in-queue`, `balance-lost-and-blocked`, `missing-final-balance` |
| 登记和评分 / Scoring | `registered-event-absent`, `late-registration`, `late-response`, `failure-survives-gap`, `no-reply`, `reply-channel-missing` |
| 缺证仍保留已知用量 / Observed totals | `dispatch-still-counts`, `question-still-counts`, `untrusted-approval` |

　　在仓库根目录执行下列命令。首条命令在全新目录生成反例和两份逐题报告。后两条可分别复算同一批导出材料。

```powershell
python -B tests/fixtures/test_coordination_decisions.py --export runs/unity-decisions
python -B tests/fixtures/verify_adeap_coordination.py runs/unity-decisions/core/coordination/test-decisions.json
dotnet run --file tests/fixtures/verify_adeap_coordination.cs -- runs/unity-decisions/core/coordination/test-decisions.json
```

　　[反例生成器](../../../../../tests/fixtures/test_coordination_decisions.py)会重算受影响的引用，保留受测的错误绑定，并核对两种语言的完整结果。外部信任由测试数据模拟。真实人工身份、资源传感器、语义分类、答复内容和最终产物质量都要另行验证。

Replay checks the registered decisions, not the correctness of model-generated text, the identity provider or the delivered game. No production approval can be issued from these synthetic records.
