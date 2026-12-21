# Component support · 实现范围

The [protocol](../spec/protocol.md) and the programs implementing it have separate identities. The authoritative specification revision is [2026-12-20.1](../spec/examples/core/spec-revision.2026-12-20.1.json).

| Component | Identifier in this preview | Scope |
|---|---|---|
| ADEAP Protocol | 0.7, revision 2026-12-20.1 | Document and Schema |
| ADEAP Editor | 0.1.0-preview.1 | Desktop editing, inspection and comparison |
| ADEAP Runtime | [0.1.0-preview.1](../../runtime/python/VERSION) | [Portable task CLI](../tutorials/runner.md) and local coordination experiment |
| ADEAP Evaluator | 0.7.3 reference verifier | [Declared capabilities](../spec/examples/core/support.json) and selected independent controls |

For untagged revisions, also record the source archive SHA-256 or reviewed Git commit. A matching protocol number does not identify an exact implementation. Verify the revision digests before combining artifacts.

| 能力 | 协议 | 编辑器 | 参考运行器 | 离线验证 |
|---|---|---|---|---|
| Agent / 组定义 | 有 | JSON、表单、导航 | 单 Agent、组 | 结构与引用 |
| 读取快照 | 有 | 预览、差异 | 已有快照绑定 | 摘要与身份 |
| 源稿生成新快照 | 有 | 已登记组的候选和差异 | 绑定草稿与快照 | 源稿与引用 |
| 发布、切换与回退 | 有 | 已登记组本地发布 | 按默认快照准备计划 | 并发、回退及历史复算 |
| 开发集评测 | 宿主流程 | 执行、复算、历史对比 | 订单履约、Unity 和行程 | 通用任务和协调实验均支持 Python 与 C# 独立复算 |
| 工具与模型绑定 | 有 | 查看 | 显式注册插件 | 示例规则 |
| 委派与提交 | 有 | 计划与记录 | 依赖分批、并行、多产物 | 有 |
| 复核与返工 | 有 | 查看策略 | 有限轮次 | 有 |
| 多组动态调度 | 有 | 查阅定义 | 无 | 部分 |
| Super-agent | 有 | 查阅定义和记录 | 有限窗口 | 指定协调案例 |
| MemoryAgent | 有 | 编辑定义 | 无 | 部分 |
| 持久恢复 | 有 | 阅读记录 | 通用入口支持批次边界续跑 | 指定反例 |
| 正式配对验收 | 有 | 浏览制品 | 仅开发集 | 资格和统计复算 |

　　Windows 是当前验证平台。测试使用 .NET 10 SDK 和 CPython 3.14。Linux 和 macOS 暂无完整验证。离线验证表示对应规则有测试，不能用来证明真实模型、长期运行或第三方宿主已经达标。
