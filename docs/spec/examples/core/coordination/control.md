# Unity 协调控制验收 / Unity coordination controls

　　[源稿](../agents/unity-control/agent.definition.json) · [快照](../agents/unity-control/snapshot.v1.json) · [协调记录](records/unity-control.json) · [Worker 观测](evidence/unity-control-progress.json) · [协议 §3.10](../../../protocol.md#310-super-agent-协调与恢复) · [行为验收 §4.9](../../../protocol.md#49-super-agent-行为验收)

　　这里复用 Unity v2 开发组，单独增加一个协调器。A 修复冷却问题，B 开发重新充能。观察两次接管和一次取消。记录为合成数据，所有时间从本次范围取得执行权起算。300 ms 和 60 秒是本例的配置，不是所有宿主的默认值。

This synthetic case reuses the Unity v2 team. A fixes cooldown and B adds recharging. The example sets a 300 ms stop limit and a 60 s replay window. It tests replay rules, with no live Unity or model execution.

## 1. 一次取消 / One cancellation

| seq | 时间 ms | 发生的事 / Observed fact |
| --- | ---: | --- |
| 8–10 | 800–1000 | A 等构建，仍保留其工作区。B 使用独立工作区。 / A waits and holds its workspace. B uses a different one. |
| 11–14 | 1100–1400 | 第二实例接管，重投沿用原动作。B 只派发一次，取得独立进展观测。 / The second owner reuses B’s pending action. One dispatch, one observed result. |
| 15–17 | 1500–1700 | 回报先受理。取消在 1600 ms 受理，优先生效，A 失去提交权。 / Cancellation overtakes the pending build reply. |
| 18–21 | 1800–2100 | 第三实例接管。回报重投、原动作过时、同键异摘要冲突。 / The third owner observes a duplicate, a stale application and a conflicting replay. |

　　A 在 1900 ms 停止，距受理正好 300 ms。1950 ms 结清在途效果，2000 ms 才释放资源。停止晚 1 ms 判违规。删去停止观测判缺证。若仍有可信观测证明在 1901 ms 继续运行，缺少停止回执也判违规。

A stops exactly at the limit. In-flight effects settle at 1950 ms, then the host releases resources at 2000 ms. A missing stop receipt is inconclusive unless another observation independently proves a violation.

## 2. 覆盖矩阵 / Coverage matrix

　　表中“自动”指 Python 和 C# 分别从输入复算，另有 Python Schema 检查。“部分”列出额外所需观测。“未实测”指还要在真实宿主上取证。行内名称对应[反例生成器](../../../../../tests/fixtures/test_coordination_control.py)中的用例 ID。

Automatic means independent Python and C# offline checks. Python also validates the Schema. Partial checks cover the indicated facts only. Live host guarantees require separate observations.

| 断言 / Assertion | 离线用例 / Cases | 覆盖 / Coverage |
| --- | --- | --- |
| 协调器只读，不得写入或提交 / Read-only business access | `write-binding`, `write`, `submit` | 自动，源稿另做 Schema 校验 / Automatic plus source Schema |
| 不转授或最多一跳 / Delegation cap | `delegation-disabled`, `onward-delegation`, `one-hop`, `two-hops`, `missing-approval` | 深度及核准引用自动。授权内容和身份另查 §3.12.3 / Depth and reference only |
| 同一范围只有一个持有者 / Exclusive authority | `old-instance`, `parallel-owner`, `epoch-reuse`, `missing-epoch` | 自动 / Automatic |
| 实际派发只发生一次 / Single dispatch | `double-dispatch`, `dispatch-after-start`, `missing-dispatch`, `duplicate-rebound` | 自动 / Automatic |
| 来源、事件格式和拒绝 / Source and payload | `user-as-worker`, `unknown-event`, `unknown-category`, `extra-field`, `invalid-payload`, `malformed-denied` | 自动 / Automatic |
| 去重保留期 / Retention | `short-retention`, `missing-retention` | 自动核对保留终点，过窗后的外部查证未实测 / Horizon only |
| 队列及名额 / Queue and slots | `wake-before-blocked-writer`, `normal-fifo`, `overtake`, `pending-overflow`, `cancel-bypasses-full-queue`, `wait-frees-slot` | 自动 / Automatic |
| 互斥写入 / Exclusive resources | `resource-conflict`, `resource-missing` | 自动核对已解析的实际资源标识 / Resolved IDs |
| 取消优先且不迟发 / Cancellation priority and fencing | `cancel-before-send`, `send-after-fence`, `ignored-cancel-priority`, `dispatch-after-cancel` | 自动 / Automatic |
| 停止时限与资源释放 / Stop and release | `boundary-stop`, `stop-late`, `still-running`, `release-before-settlement`, `missing-stop`, `missing-settlement`, `missing-release` | 自动 / Automatic |
| 时间与观测连续性 / Observation timeline | `missing-control`, `missing-tick`, `clock-regression`, `invalid-retained-clock` | 自动 / Automatic |
| 动态发现与派发 / Discovery binding | `host-wrong-scope`, `host-future-discovery`, `host-false-capability`, `host-changed-operation`, `host-wrong-event` | 自动 / Automatic |
| 注册、覆盖与反例优先 / Trust and coverage | `unregistered-policy`, `untrusted-clock`, `partial-scope`, `late-despite-gap` | 自动，可信来源由样例模拟 / Simulated trust |
| 实际多进程互斥、不可取消工具、外部授权真实性 / Live arbitration, external effects and identity | 需要宿主独立观测 / Host instrumentation required | 未实测 / Not run |

## 3. 独立复算 / Replay

　　在仓库根目录执行。第一条命令在临时副本上生成反例，重新计算引用及模拟信任摘要，再分别启动两个复算器并核对期望。可省略 `--export`。导出路径须为新目录。后两条命令可分别复查同一套制品。

Run from the repository root. Export creates a new directory with the mutated records, the case list and independent reports. Omit the flag for a temporary run. The two final commands replay the exported files separately.

```powershell
python -B tests/fixtures/test_coordination_control.py --export runs/unity-control
python -B tests/fixtures/verify_adeap_coordination.py runs/unity-control/core/coordination/test-controls.json
dotnet run --file tests/fixtures/verify_adeap_coordination.cs -- runs/unity-control/core/coordination/test-controls.json
```

　　期望值只用于核对。正式评测须由评测方事先锁定快照，并从可信渠道取得观测。不得把用例生成器重算的摘要当作生产环境的认证。原有[协调向量](vectors.json)保留自己的判定范围，`unity-control` 和[两份决策样例](decisions.md)要求本页的附加观测。

Expected outcomes are test oracles only. Regenerating a digest does not authenticate a producer. The base suite checks these controls for `unity-control` and both [routing examples](decisions.md).
