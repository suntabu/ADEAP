# Component support · 实现范围

　　**如何看 `rawVerified`**　结果中基线和候选各有自己的标记。`true` 表示 Python 和 C# 复算一致，且每道题至少有一项检查从原始测试记录或业务产物复算。它不保证所有检查都覆盖，也不保证答对。`false` 表示未满足这一覆盖条件。离线关键词分流只核对输出的选项与预期答案，没有这类原始产物检查，所以即使满分也会显示 `false`。先看 `state` 和 `agreed` 确认复算情况，再看 `cases` 的逐题判定。字段缺失时不能推断已经核验。

**Reading `rawVerified`** Each side has its own flag. `true` means Python and C# agree and every case has at least one check derived from raw test records or business artifacts. It does not imply that every check used raw evidence or that every answer passed. `false` means this coverage was not established. Offline keyword routing compares choices with expected answers, so even a perfect score normally has `false`. Check `state` and `agreed` for replay status and `cases` for verdicts. A missing flag provides no assurance.

The [protocol](../spec/protocol.md) and the programs implementing it have separate identities. The authoritative specification revision is [2026-12-24.3](../spec/examples/core/spec-revision.2026-12-24.3.json).

　　本工作区的协议修订与已发布的 `v0.1.0-preview.10` 有别。复核该预览版时使用[原修订](../spec/archive/reference-artifacts-v0.7-2026-12-20.1/spec-revision.json)及对应标签的程序。新增的协调控制使用源码中的离线复算器。

The published `v0.1.0-preview.10` uses revision `2026-12-20.1`. Use that tag to replay its reports. The [new coordination controls](../spec/examples/core/coordination/control.md) run from this source tree.

| Component | Identifier in this source tree | Scope |
|---|---|---|
| ADEAP Protocol | 0.7, revision 2026-12-24.3 | Document and Schema |
| ADEAP Editor | 0.1.0-preview.10 | Project creation, local evaluation and publication |
| ADEAP Runtime | [0.1.0-preview.10](../../runtime/python/VERSION) | [Portable task CLI](../tutorials/runner.md) and local coordination experiment |
| ADEAP Evaluator | 0.7.3 reference verifier | [Declared capabilities](../spec/examples/core/support.json) and selected independent controls |

　　[复算模块清单](../spec/examples/core/support.json)的 `replayModules` 分别列出审批、记忆、触发、桌面接管等核验能力。遇到 `unsupported_module` 时，查看结果的 `modules` 数组。已支持日历展开的工具不一定能核对授权与实际启动。参见[隔天复核](../spec/examples/core/coordination/day.md#311-隔天复核哪些结论还成立)。

The [replay manifest](../spec/examples/core/support.json) lists individual verification modules. An `unsupported_module` result names the missing modules. Checking calendar slots and verifying authorized starts are separate capabilities.

## What can I run? · 新建模板与执行入口

| Template | Editor · 编辑器 | Host · 执行条件 |
|---|---|---|
| decision | New project, cases, candidates, history and publication · 可离线运行 | Generated triage projects only. Deterministic keywords by default or local structured chat. No tools. |
| group | New order team · 订单组 | Local model with tool calls. Other registered examples are available in development projects. |
| general | Draft · 可编辑 | Bind tools and a task suite through the [runner](../tutorials/runner.md). |
| research-report | Draft · 可编辑 | Task runner requires the registered read tool, supplied sources and model binding. No automatic fact checking. |
| super-agent | Draft · 可编辑 | [Multi-task replay](../spec/examples/core/coordination/day.md) and bounded coordination examples. No persistent background host. |
| memory-agent | Draft · 可编辑 | Definition and selected offline controls only. No runnable memory service. |

　　[新建教程](../getting-started/README.md)中的本机项目根据清单身份和宿主登记选择执行入口。源稿不具备加载插件或指定可执行文件的权限。单独打开协议示例中的定义文件只支持编辑和校验。离线分流不会测试提示词质量，正式业务效果还需独立评测。

For untagged revisions, also record the source archive SHA-256 or reviewed Git commit. A matching protocol number does not identify an exact implementation. Verify the revision digests before combining artifacts.

| 能力 | 协议 | 编辑器 | 参考运行器 | 离线验证 |
|---|---|---|---|---|
| Agent / 组定义 | 有 | JSON、表单、导航 | 单 Agent、组 | 结构与引用 |
| 读取快照 | 有 | 预览、差异 | 已有快照绑定 | 摘要与身份 |
| 源稿生成新快照 | 有 | 需求分流和已登记组的候选和差异 | 绑定草稿与快照 | 源稿与引用 |
| 发布、切换与回退 | 有 | 需求分流和已登记组本地发布 | 按默认快照准备计划 | 并发、回退及历史复算 |
| 开发集评测 | 宿主流程 | 执行、复算、历史对比 | 需求分流、订单、全栈和 Unity | 通用任务和协调实验均支持 Python 与 C# 独立复算 |
| 工具与模型绑定 | 有 | 查看 | 显式注册插件 | 示例规则 |
| 委派与提交 | 有 | 计划与记录 | 依赖分批、并行、多产物 | 有 |
| 复核与返工 | 有 | 查看策略 | 有限轮次 | 有 |
| 多组动态调度 | 有 | 查阅定义 | 无 | 部分 |
| Super-agent | 有 | 查阅定义和记录 | 有限窗口 | [个人工作助理的一天 / A day with the assistant](../spec/examples/core/coordination/day.md) · [协调控制覆盖矩阵 / Coverage](../spec/examples/core/coordination/control.md) · [决策质量 / Routing quality](../spec/examples/core/coordination/decisions.md) |
| MemoryAgent | 有 | 编辑定义 | 无 | 部分 |
| 持久恢复 | 有 | 阅读记录 | 通用入口支持批次边界续跑 | 指定反例 |
| 正式配对验收 | 有 | 浏览制品 | 仅开发集 | 资格和统计复算 |

　　Windows 是当前验证平台。测试使用 .NET 10 SDK 和 CPython 3.14。Linux 和 macOS 暂无完整验证。离线验证表示对应规则有测试，不能用来证明真实模型、长期运行或第三方宿主已经达标。
