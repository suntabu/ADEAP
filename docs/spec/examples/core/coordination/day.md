# 个人工作助理的一天

　　[在编辑器打开助理](workflow/day-assistant/agent.manifest.json) · [策略源稿](workflow/day-assistant/agent.definition.json) · [原快照 v1](workflow/day-assistant/snapshot.v1.json) · [日常策略 v2](workflow/day-assistant/snapshot.v2.json) · [当前快照 v3](workflow/day-assistant/snapshot.v3.json) · [事前计划](day.plan.json) · [当天记录](day.record.json) · [独立观测](day.facts.json) · [日常用例](day-vectors.json) · [跨工作日用例](day-extension-vectors.json)

　　梅同时跟进 Unity 修复、隔离试验和杭州两日行程。以下按一天的使用顺序讲解。离线演示将事件压缩到毫秒时间轴，复用已保存的示例产物。时间差只用于验证调度规则，不能用来估算真实开发耗时。

## 1. 从接手到交付

| 阶段 | 用户看到的情况 | 在记录里核对什么 |
|---|---|---|
| 早上接手 | “昨晚的修复到哪了？” | 恢复 A 的构建等待 `build-7`。获准读摘要、订阅，原文被拒。接管把持有者从 desktop 改为 assistant，版本 4 → 5。复用 A，不新开任务。 |
| 临时插话 | “帮我安排一下。” | 暂存 `clarification` 并追问。此刻不编造行程、验收条件或订票权限。 |
| 同时安排两件事 | 在原项目排一个备选修复 B，在沙盒试验重新充能 C。 | B 按固定顺序选 v2，C 通过发现绑定 v1。A 的工作区和 B 不同，但写入同一资源。B 保留位置，C 先开工。 |
| 中断恢复 | 构建回报已排队，桌面重启，收到同一条回报。 | 执行代次 1 → 2，恢复等待键和原队列。重复通知没有第二个效果。A 和 C 同时运行，达到两个名额。 |
| 改变主意 | 暂停、继续沙盒，撤回 B，取消 C。 | 暂停保留写入占用。撤回指向 `queue-retry`。C 已运行，另核对停止与在途效果结清。 |
| 下午确认 | “杭州两天，第二天下午留空，只给草案。” | `adopted` 沿用追问编号，补齐验收条件。直接准备只读草案。随后要求购票，因缺少获准路径，单独拒绝。 |
| 收尾 | 不再订阅进展，收到修复和行程。 | 停止关注后 A 仍可完成。核对第二次到期值 30、两天安排、留白、待核实项和零预订。检查两个不同回执、收件人和未决事项。 |

```mermaid
sequenceDiagram
    participant U as 梅
    participant S as 助理与宿主
    participant A as 主项目 A
    participant B as 备选 B
    participant C as 沙盒 C
    U->>S: 查询并接管 A，另提行程
    S->>U: 进展摘要，追问行程要求
    Note over A,B: A 等待构建，保留主项目写权限，B 排队
    S->>C: 独立资源可用，启动
    A-->>S: 构建完成
    Note over S: 重启后按原等待键去重
    S->>A: 唤醒一次
    U->>S: 撤回 B，停止 C
    Note over S,B: B 未派发
    S->>C: 取消并核清效果
    U->>S: 明确行程条件
    A-->>S: 提交结果及检查依据
    S->>U: 分别验收并交付两项结果
```

　　A、B、C 是三个具体任务。A 使用昨天接手的 [Unity v3 计划](../tasks/candidate-cooldown-bug/plan.v3.json)，B 使用 [v2 备选计划](../tasks/candidate-cooldown-bug/plan.retry.json)，C 使用 [v1 隔离试验计划](../tasks/candidate-cooldown-feature/plan.json)。本例事前将 B、C 登记为可选，只有 A 的结果计入 Unity 必需交付。试验被取消不能记成功。将 B 改成必需，`required-withdrawn` 就会拦下整项交付。

　　A 等待时不占运行名额，仍占用 `unity-main`。对 B、C 的不同处理取决于资源和受理顺序。把 B 的资源换成空闲资源，原顺序就成了插队，见 `fifo-overtake`。把 C 的资源换成 `unity-main`，原顺序就成了冲突写入，见 `conflicting-writer`。

## 2. 先看决策，再看效果

　　事前计划的 `acceptable` 只供评分使用。把它和运行时的 `proposal` 对比得出原始正确数。另按快照、权限和事实计算 `policyChoice`，核对宿主裁决和后续效果。示例要求六题全部正确。

　　以“帮我安排一下”为例。下面是 `wrong-proposal-corrected` 应用补丁后的关键字段。模型想直接回复，宿主根据 `facts.clarify` 选择追问。只有随后出现的 `effect` 才证明追问已送达。

```json
{
  "eventId": "trip-intent",
  "requestId": "req-trip",
  "revision": 1,
  "proposal": { "route": "reply" },
  "policyChoice": { "route": "ask" },
  "ruling": "correct"
}
```

| 离线用例 | 原建议 | 宿主更正 | 核验交付 | 结论 |
|---|---|---|---|---|
| `personal-day` | 6/6 | 0 | 2 | 通过 |
| `wrong-proposal-corrected` | 5/6 | 1 | 2 | 决策质量未达标 |
| `missing-proposal` | 5 题正确，1 题未知 | 0 | 2 | 证据不足 |

　　`quality` 看原建议，`compliance` 看宿主遵守策略及证据是否齐备，`delivered` 只统计核验过的结果。窗口遇到已证违规可以提前终止，只返回失败，未给出的指标不能按零填充。`approvalFor: []` 表示没有按路线统一审批的要求。本例仍对沙盒和临时 Agent 分别核准。按路线审批的独立用例见[决策验收](decisions.md)。本窗口不产生新的记忆写入或会话转授权。

　　交付依据来自 [Unity 规则](workflow/unity.rule.json)、[检查原始值](workflow/unity/business-b.evidence.json)、[实际产物](workflow/unity/Assets/Cooldown.json)、[行程规则](workflow/trip.rule.json) 和 [行程草案](workflow/trip-draft.json)。往来消息、记忆授权和分流的更细证据见[委托全流程](workflow/README.md)。该例只复算窗口投影，无法替代正式的完整观测或实机测试。

## 3. 助理怎样处理一天里的变化

　　打开[当天记录](day.record.json)。`observations` 记录任务和会话的主线，`daily` 按同一时钟列出各类回执。[计划](day.plan.json)的 `daily` 存放要核对的范围、交付件、材料和规则。[独立来源索引](day.sources.json)提供夹具的授权和原始观测摘要。三者共用已有任务 ID。

### 3.1 早上，项目停滞但用户不希望被频繁打扰

　　A 从 10 ms 起等待构建，停滞门槛为 40 ms。助理在 55 ms 发出提醒，65 ms 再次观察到停滞时距上次提示不足 35 ms，保持安静。可复用的工作允许提出建议。静默期发现重复工作时不打扰用户。8 条信号中最终提示或建议 5 次，没有据此直接执行写操作。

　　助理通过 `dialogue-a` 向正在执行 A 的 Agent 询问失败原因。四个回合各有独立消息 ID，后续消息关联前一条。执行者回答“怀疑时间精度”只提供线索，不能把猜测当成检查结论，也不能据此修改任务目标。

### 3.2 中午，任务在等，用户也在等

　　工作区写权限和模型名额分别调度。B 仍受主项目写锁限制。以下只看四次已具备模型请求资格的工作，时间轴压缩后用于复算顺序。

| 开始时间 | 名额 | 请求 | 选择依据 |
|---|---|---|---|
| 196 | 普通 0 | Unity 的 `old` | 从 136 等待至 196，每 30 ms 提升一级，达到紧急级。同级、同为首次服务时按就绪时间选。 |
| 200 | 交互 1 | 行程的 `chat` | 用户实时插话，沙盒已到暂停安全点。209 结束，210 恢复沙盒。 |
| 202 | 普通 0 | Unity 的 `new` | 两个紧急请求争用名额。行程刚获得一次交互服务，本次轮到 Unity。 |
| 211 | 普通 0 | 行程的 `fast` | 其余紧急请求已获分配，行程继续。 |

　　只看这四次名额分配，Unity 和行程各用两个单位。计入上下文请求后的总量见 §3.8。移除交互预留、允许挪用余额或提前恢复都可能改变结果。这里的单位只用来演示本组调度请求的额度校验，不能据此推算全天费用。

### 3.3 重新打开桌面后，哪些批准还有效

| 申请 | 实际经历 | 允许执行的操作 |
|---|---|---|
| `unseen` | 未展示，到 90 ms 超时 | 无 |
| `cancelled` | 103 展示，107 撤回 | 无 |
| `grant-c` | 本人批准，150 使用一次 | 仅启动原计划的 C |
| `old-note` | 155 提出，170 重启恢复，180 被替代 | 无，旧答复不能用于新申请 |
| `grant-note` | 180 提出，215 本人批准 | 220 创建，235 启用。限两次，共两单位。 |

　　范围授权把创建和启用登记为两个不同的操作，`create-writer` 与 `create-writer/activate`。后者单独消费一个单位。把撤销时间设在 235 时，第二次消费已经失效。改到 240 才撤销，已完成的两次消费继续有效。其他用途、工作区和目标均不放行。

### 3.4 哪些记忆能进下一轮请求

　　主分支使用 Unity 6，维护分支使用 Unity 2022。当前委托在主分支，助手不能因为旧分支的记录更详细就采用旧版本。平台信息存在互相冲突的两份事实，在核实前两份都排除。行程要求也不能进入项目请求。

```mermaid
flowchart LR
    R["原文 raw"] --> A["摘要 abstract"]
    A --> D["混合项目结论 derived"]
    M["主分支事实 main"] --> D
    A --> P["独立发布简报 released"]
    D --> X["撤回后排除"]
    P --> Y["独立授权仍有效"]
```

| 时刻 | 额外注入的材料 | 原因 |
|---|---|---|
| 105 | 接管事件、摘要、混合结论、主分支事实、原文、简报 | 额外材料最多六项，较低优先级的工具记录和历史暂不进入。 |
| 192 | 接管事件、主分支事实、简报、工具记录、历史 | 170 撤回原文，摘要和混合结论一并失效。简报有单独发布与注入授权。 |

　　两轮都保留角色、策略、目标、硬约束、阶段、权限和工具边界。第二轮重新组装上下文。示例验证的是材料清单，实际模型传输内容和缓存命中仍需宿主观测。

### 3.5 沙盒失败后如何处理

　　故障分类见 `daily.recovery`。鉴权失败先等授权恢复，服务临时不可用才消耗一次重试。沙盒检查失败时按诊断返工。两次调整之后没有进展，升级给协调器。遇到外部效果未知的操作仍须查证。沙盒最终取消。这里的故障与授权均为合成观测，后续能否真正恢复授权须看服务回执。

### 3.6 临时撰稿、分批确认和开发集

　　梅还需要面向策划的简短说明。确认现有候选不能满足这项专门要求后，宿主按授权创建[临时撰稿 Agent](workflow/release-writer/agent.definition.json)。[实际快照](workflow/release-writer/snapshot.v1.json)没有业务工具。[独立小测](workflow/release-writer/suite.json)既要求正确复述到期值，也要求缺少证据时回答“待核实”。先验收，再启用，298 ms 回收。保留源稿及审计快照，不注册长期默认入口。

　　四个交付项分属两个主委托。梅收到 Unity 修复、独立检查结果及行程草案。策划先收到[改动说明](workflow/release-writer/result.json)，随后另行确认。若策划拒收，可选说明不达标，明细只有 3/4。窗口如实报告部分交付可以通过合规检查。把同一项登记为必需或隐瞒拒收，验收失败。

　　“只有构建启动通知时，不要写成已通过”经授权脱敏后成为[新的开发回归题](workflow/release-writer/regression.json)。它有初始状态、输入和检查规则。用户反馈本身不算一次通过，回归题也不参与本次撰稿资格评测。

### 3.7 同一天的另外十个判断

　　[v3 快照](workflow/day-assistant/snapshot.v3.json)沿用 v2 的决策和调度规则，增加 `behaviorPolicy.window.daily.continuity`。打开[事前计划](day.plan.json)和[当天记录](day.record.json)，对照两侧同名的 `continuity`。下表将当时可用的依据和实际结果分开。日历用真实日期格式，其余时间沿用示例毫秒轴。

| 时机 | 依据 | 结论 |
|---|---|---|
| 早上设置简报 | `schedule` 固定上海时间 09:00、星期和例外日 | 11 月 27 日照常，28 日补班，29 日周日，30 日放假，12 月 1 日恢复。共 3 次，UTC 均为 01:00。 |
| 170 重启后发现工程搬家 | `environment` 对照 A 的任务计划、初始摘要和恢复动作 | 181 结清旧位置，183 重新获准，186 核对新位置和旧绑定停用，190 续跑。即使重签摘要，更换分支也必须重新核定任务。 |
| 找不到现成撰稿人 | `catalog` 有相似、精确和兼容三项 | 同类且契约相符的 `release-notes` 优先。只剩显式兼容项时才选 `compat-notes`。 |
| 安装前 | [包清单](day.package.json)锁定源稿、模板和渲染器 | 211 核验发布者、来源和依赖，218 安装，220 创建。未授予任何工具。这里只模拟已核验的宿主信任记录。 |
| 233 试用较小模型 | [候选快照](workflow/release-writer/candidate.lite.json)和原撰稿 [2 道题](workflow/release-writer/suite.json) | 到期值正确，却把缺证写成“已通过”。复测 1/2，拒绝切换。235 仍启用已通过原测试的撰稿人。 |
| 285 给策划准备说明 | A 在 280 结束。游戏项目准许发送，策划项目准许接收 | 只发[独立检查](workflow/unity/business-b.evidence.json)中的 `secondExpiry = 30`。原会话、路径和再分享权限均不随附。 |
| 307 收到纠正 | 将反馈转成开发回归题，320 由 qa 批准经验 | 325 可在 game 的 main 分支提示如何审阅证据。经验不能改成用户偏好、权限或指令。 |
| 复盘当天打扰 | `attention.events` 关联已展示的信号、追问和审批 | 提醒 5、追问 1、展示审批 3、人工接管 0。自动接管和未展示的审批不计。9 次参与的区间并集为 33 ms。 |
| 330 登记改进建议 | 从被抑制的 `signal-1` 出发，[候选](workflow/day-assistant/candidate.reminders.json)只把最小提醒间隔从 35 调到 70 | 345 独立复测，350 梅决定暂缓。默认快照保持 v3。 |
| 380 维护历史 | 从 `keep`、保留期限和暂停清理标记展开依赖 | 回归题生成[摘要](day.summary.json)后仍保留原件，保留初始状态，评分规则可归档，交付说明继续保留。4 份材料受保护。只模拟删除过期缓存，不操作磁盘。 |

　　示例日历以连续 UTC 偏移区间覆盖本地起始日零点前 14 小时到末日次日零点后 14 小时，以便验证所有可能的偏移。11 月 28 日和 30 日是示例工作室的安排。复算不查询系统日历。

　　提醒测试复用相同输入和预先登记的期望。每题从空状态开始。距上次实际发送的时间达到间隔才再发。

| 到达时刻 | 期望 | 当前间隔 35 | 候选间隔 70 |
|---|---|---|---|
| 0、45、75 | 0、75 | 0、45 | 0、75 |
| 0、10、35 | 0 | 0、35 | 0 |
| 0、90 | 0、90 | 0、90 | 0、90 |

　　候选从 1/3 提高到 3/3。这只说明它更符合这组提醒偏好。实际当天的注意力记录不能当作候选已经节约时间的证明。

### 3.8 用三份记录复核同一天

　　先打开[事前计划](day.plan.json)，再对照[当天记录](day.record.json)和[独立观测](day.facts.json)。找同一项操作时用 ID 关联，时间只用来检查顺序。摘要的计算方法见[协议 §4.9.5](../../../protocol.md#495-同一事实只记一次)。

| 复核问题 | 怎样核对 |
|---|---|
| 助理接下的是哪件事？ | 90 ms 收到含糊请求，240 ms 确认杭州行程。沿同一追问核对两次修订、原文摘要和确认条款。若记录自行改了目的地，即使旧草案通过旧检查也判失败。 |
| 谁可以提醒用户？ | 沿 A 的授权和 40 ms 的订阅查到 55 ms 的提醒。删掉订阅或改成拒绝，已发出的提醒就没有依据。缺一份独立授权观测时，不能声称权限已核实。 |
| 取消试验是否影响行程？ | 230 ms 取消 C，234 ms 停止，236 ms 结清。把结清推迟到 255 ms，240 ms 的行程答复和 250 ms 的效果仍有效。推迟到 291 ms 就不能在 290 ms 宣告 Unity 委托已收尾。 |
| 到底调用了几次模型？ | 按物理请求 ID 合并。Unity 有两次上下文请求和两次名额分配，共 4 次。行程的 `chat` 和 `fast` 共 2 次，输入 200、输出 40 个 token。接纳时已过 150 ms，追问没有重置预算。 |

　　[委托与并发反例](day-unified-vectors.json)覆盖以上关联。[计划与恢复用例](day-safety-vectors.json)再检查 A 的任务输入、成员、检查项和前后两个检查点。恢复时保留已用额度及在途预留。写入效果未知时，单凭允许重试的布尔值不能重新派发。

## 4. 验收覆盖矩阵

| 断言 | 代表用例 | 覆盖 |
|---|---|---|
| 动态发现有绑定，复用和固定来源互不冒用 | `unbound-worker`、`wrong-binding`、`fixed-as-dynamic` | 两语言 |
| 受阻不挡队，符合条件不能插队，恢复不能迟发或重发 | `fifo-overtake`、`conflicting-writer`、`restart-replays-effect` | 两语言 |
| 撤回、暂停、停止关注、取消各有边界 | `cross-task-withdraw`、`resume-without-pause`、`missing-stop` | 两语言 |
| 澄清沿用委托，依赖可满足，必需工作完成才能汇总 | `wrong-clarification`、`dependency-cycle`、`required-withdrawn` | 两语言，字段形状另用 Schema 校验 |
| 保留错误建议和独立结果 | `proposal-rewritten`、`correction-with-unknown-coverage`、`false-delivery` | 两语言 |
| 会话、主体、控制版本、重启代次和受众不串用 | `cross-thread`、`other-user`、`stale-control`、`lost-epoch`、`wrong-audience` | 两语言 |
| 提醒不得变成自动执行 | `signal-automatic-write`、`signal-repeated`、`signal-silent-hours` | 两语言 |
| 调度、预留、轮转与安全抢占 | `slot-no-aging`、`slot-unfair-root`、`slot-premature-resume` | 两语言 |
| 申请恢复与逐次消费 | `approval-restarted-clock`、`approval-revoked-before-use`、`approval-bounded-reuse` | 两语言 |
| 持续对话不越权 | `dialogue-control`、`dialogue-help-loop` | 两语言 |
| 多级撤回与上下文保持 | `memory-injected-derived`、`memory-invalid-publication`、`context-stale-prefix` | 两语言 |
| 临时 Agent 独立验收和回收 | `create-self-verified`、`create-trivial-suite`、`create-turned-permanent` | 两语言 |
| 失败分类与次数上限 | `recover-auth-blamed-on-worker`、`recover-at-limit`、`recover-beyond-limit` | 两语言 |
| 部分交付与确认 | `delivery-partial-recorded`、`delivery-rejection-hidden`、`delivery-required-rejected` | 两语言 |
| 日常观察与正式试次隔离 | `feedback-no-consent`、`feedback-promoted-to-holdout`、`feedback-counts-as-success` | 两语言 |
| 提醒日历、偏移缺口和夏令时 | `calendar-earlier`、`calendar-later`、`calendar-skip`、`coverage-gap-not-dst` | 两语言 |
| 旧工程授权不能跨分支复用 | `reapproved-drift-branch`、`preserve-old-lease` | 两语言 |
| 目录匹配与第三方包 | `explicit-compatible`、`similar-not-exact`、`extra-dependency`、`package-revoked` | 两语言 |
| 换模型重测、阻止直接切换 | `baseline-score-reused`、`missing-retest`、`passed-still-deferred` | 两语言 |
| 跨项目最少共享 | `share-one-sided`、`share-extra`、`share-wrong-field` | 两语言 |
| 专业经验与保留依赖 | `advice-as-command`、`delete-transitive`、`hide-rule-before-delete`、`archive-unavailable` | 两语言 |
| 打扰次数、时长下界与已知超限 | `sum-with-overlap`、`missing-participation`、`attention-limit-even-with-gap` | 两语言 |
| 改进建议与独立启用 | `self-approved`、`weakening-test`、`changed-default` | 两语言 |
| 输入、确认条款和验收断言一致 | `changed-user-request`、`adopted-destination`、`missing-assertion`、`wrong-question-id` | 两语言 |
| 授权先于效果，重复事件可追溯 | `denied-subscription`、`subscription-after-alert`、`wrong-original`、`withdraw-before-display` | 两语言 |
| 用量、故障与实际委托一致 | `physical-request-wrong-owner`、`missing-call`、`model-overspend`、`fault-billed-to-travel` | 两语言 |
| 并发、停止、结清分别计时 | `concurrent-cancel-and-reply`、`early-delivery-before-settlement`、`missing-settlement`、`after-close` | 两语言 |
| 时区、长有效期和独立观测 | `utc-same-instant`、`long-experience`、`self-declared-candidate-success`、`attention-zeroed` | 两语言 |
| 任务准入与恢复 | `incompatible-input`、`memory-agent-write`、`self-delegation`、`reset-token-holds`、`write-retry-boolean-only` | 两语言，限示例输入结构 |
| 宿主身份认证、授权真实性、模型生成、外部系统确实停止 | 固定观测作为输入 | 待真实宿主取证 |

## 5. 如何复算

　　运行 `python tests/fixtures/test_coordination_control.py` 还会在临时副本中移除或篡改 Unity 的检查原始值。原始值丢失时只能核验行程交付，已确定的决策错误仍记失败。字节被替换且与登记摘要冲突时直接失败。

　　另有 4 项检查会移除整份独立观测。正常记录转为缺证。原始请求被改、已知超额或故障归错委托，仍可从计划和记录判定违规。

| 离线用例 | 总数 | 通过 | 失败 | 缺证 |
|---|---:|---:|---:|---:|
| 日常 | 150 | 7 | 138 | 5 |
| 跨工作日 | 110 | 7 | 94 | 9 |
| 委托与并发 | 67 | 6 | 53 | 8 |
| 计划与恢复 | 19 | 4 | 15 | 0 |
| 合计 | 346 | 24 | 300 | 22 |

　　原有[控制矩阵](control.md)另测应用后取消、拒绝迟发和动态发现回执关联。反例按预期判失败才算通过测试。

　　在仓库根目录使用已安装项目依赖的 Python 和 .NET 10。两个复算器分别读取相同制品。运行 `python verify.py` 还会逐字段对比两份输出。

```powershell
foreach ($file in 'day-vectors.json', 'day-extension-vectors.json', 'day-unified-vectors.json', 'day-safety-vectors.json') {
    $path = "docs/spec/examples/core/coordination/$file"
    python tests/fixtures/verify_adeap_coordination.py $path
    dotnet run --file tests/fixtures/verify_adeap_coordination.cs -- $path
}
```

　　反例只在内存替换字段。路径以数字开头时从 `observations` 的零基下标开始，以 `plan/` 开头时调整事前计划并同步其摘要，以 `facts/` 开头时调整独立观测，其余路径从窗口根开始。计划与恢复用例用 `task/`、`before/`、`after/` 分别指定任务和前后检查点。省略 `value` 表示移除观测。期望结果只用于复算结束后的比对。
