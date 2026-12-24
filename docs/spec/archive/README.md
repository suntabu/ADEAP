# ADEAP 历史资料

　　此目录保留既有 Unity v1、v2 JSON 及旧跑次复核所需的参考制品。它们沿用原版本的定义和取证方式。ADEAP v0.7 的活动规范、Schema 和一致性验证以 [协议正文](../protocol.md) 及 [核心示例](../examples/README.md) 为入口。

| 内容 | 保留范围 |
| --- | --- |
| [v0.7 修订 2026-12-20.1](reference-artifacts-v0.7-2026-12-20.1/spec-revision.json) | 保留原始[正文](reference-artifacts-v0.7-2026-12-20.1/protocol.md)和 [Schema](reference-artifacts-v0.7-2026-12-20.1/schemas/protocol.schema.json)。完整旧示例和程序见 Git 标签 `v0.1.0-preview.10`。 |
| [v0.7 修订 2026-11-27.3](reference-artifacts-v0.7-2026-11-27.3/spec-revision.json) | 保留当时的[正文](reference-artifacts-v0.7-2026-11-27.3/protocol.md)、[Schema](reference-artifacts-v0.7-2026-11-27.3/schemas/protocol.schema.json)和[示例](reference-artifacts-v0.7-2026-11-27.3/examples/core/README.md)。[原窗口复算器](../../../tests/fixtures/archive/adeap-live-window-2026-11-27.3/)只复核旧登记条件。 |
| [v0.7 修订 2026-11-27.2](reference-artifacts-v0.7-2026-11-27.2/spec-revision.json) | 原始[正文](reference-artifacts-v0.7-2026-11-27.2/protocol.md)、[Schema](reference-artifacts-v0.7-2026-11-27.2/schemas/protocol.schema.json)和当时配对、运行保障示例的引用闭包。用于对照新修订的离线复算。 |
| [v0.7 修订 2026-11-27.1](reference-artifacts-v0.7-2026-11-27.1/spec-revision.json) | 保留[正文](reference-artifacts-v0.7-2026-11-27.1/protocol.md)及 [Schema](reference-artifacts-v0.7-2026-11-27.1/protocol.schema.json) 的原始字节，供定时 Unity 及登记示例按原修订复算。 |
| [v0.5 协议](reference-artifacts-v0.5/protocol.md)、[核心示例](reference-artifacts-v0.5/examples/core/README.md) | 保留 v0.5 的正文、Schema、JSON、参考复算器和一致性向量，可用原摘要复算。 |
| `unity-game-team-v1/`、`unity-game-team-v2/` | 原有文件字节保持不变。 |
| `reference-artifacts-v0.4/protocol.schema.json` | 精简前的 Schema 快照，供历史运行报告按原格式复核。 |
| `reference-artifacts-v0.4/examples/` | 四份冷却示例决策的必要引用闭包，以及历史 PoC 使用的功能任务输入。 |
| `reference-artifacts-v0.4/example-artifact-references.json` | 历史冷却复算器使用的引用目录。 |
| [旧 Unity 对照记录](reference-artifacts-v0.4/unity-super-agent-comparison.md) | 原文及已有统计和来源摘要。新读者可先看 [精简后的实跑观察](../examples/core/unity-observations.md)。 |

　　历史冷却复算入口仍为 `python -B archive/fixtures/AdeapUnityCooldown/verify_app_cooldown_demo.py`，其输入已经固定到本目录。Unity 交付试点的 `aggregate_frozen.py` 也固定读取这里的 Schema 快照。运行包、原始模型请求、源码、Unity XML 和持久检查点继续保存在原来的跑次目录中。

　　在仓库根目录运行以下命令可复核 v0.5 核心示例与旧版一致性向量。

```powershell
python -B docs/spec/archive/reference-artifacts-v0.5/verify_adeap_documents.py
```
