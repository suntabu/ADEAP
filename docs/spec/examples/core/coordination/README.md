# Unity 本地协调示例

　　从[个人工作助理的一天](day.md)开始，查看跨会话接管、追问、候选选择、并行、撤回、重启和分别交付。[桌面操作](day.md#39-重启后谁还能操作工程)继续追踪人工编辑、改参审批、拆分合入、资源冲突和最终决策效果。[跨记录核对](day.md#312-把不同记录对到一起)演示如何核对实际预算、等待键、拆分授权、停止与交付。

　　[同一批请求，两种协调策略](decisions.md)展示审批、资源排队与决策质量的逐题对比。

　　查看[执行权、事件契约、取消时限和验收覆盖矩阵](control.md)。新示例沿用 v2 开发组，原有 v3 组内协调示例如下。

　　Unity 组 v3 固定协调器 v2。协调器使用 `binding: "owner-group"`，协调记录的 `ownerGroupSnapshot` 与任务计划的 `targetSnapshot` 都指向组 v3。[Unity 组入口](../agents/unity-team/agent.manifest.json) · [协调器 v2](../agents/unity-coordinator/snapshot.v2.json) · [宿主协作示例](host/README.md)

　　A 等待第 7 次构建时，B 在序号 13 启动，序号 14 记录进展。复算将该进展与执行方观测及产物字节核对。[任务 A](../tasks/candidate-cooldown-bug/plan.v3.json) · [任务 B](../tasks/candidate-cooldown-feature/plan.v3.json) · [执行方观测](evidence/unity-team-v3-b-progress.json) · [产物](../tasks/candidate-cooldown-feature/Assets/Cooldown.json) · [组内协调记录](records/unity-team-v3-overlap.json) · [独立协调器 v1 示例](records/unity-overlap-restart-and-cancel.json)

| 确认什么 | 怎样核对 |
| --- | --- |
| 组内绑定 | 所属组须固定实际协调器，任务计划须指向同一组快照。省略所属组、使用无协调成员的 v2 或换成其他快照均失败。 |
| 重投与迟到 | 崩溃重投只启动一次。回执须匹配原任务和操作，已取消任务保持关闭。 |
| 授权 | 应用前核对工作区、当前授权和受众。拒绝后不启动。发送后以独立观测核对受众和消息摘要。 |
| 进展与缺证 | 核对启动、输入摘要、发生序号和产物字节。不一致判 `fail`。执行方观测缺失、未经认证或渠道覆盖不足，判 `insufficient_evidence`。已证实的重复启动仍判 `fail`。 |

　　在仓库根目录复算同一组行为向量。Python 同时校验 Schema，C# 独立读取。向量中的 `trustedObservationDigests` 模拟评测方从记录外取得的可信观测。[行为向量](vectors.json) · [协调规则](../../../protocol.md#310-super-agent-协调与恢复) · [验收规则](../../../protocol.md#49-super-agent-行为验收)

```powershell
python -B tests/fixtures/verify_adeap_coordination.py
dotnet run --file tests/fixtures/verify_adeap_coordination.cs
```

　　离线向量验证给定观测范围内的协调规则。可用性、Unity 交付和模型业务能力各需实跑证据。
