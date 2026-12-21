# ADEAP 核心示例

　　这些示例用一套 Unity 通用开发组，串起“编辑定义、生成快照、执行任务、业务评测、配对验收”的过程。先从完整示例理解文件之间的关系，再按协议和 Schema 核对具体规则。

| 阅读目的 | 入口 |
| --- | --- |
| 看完整过程和对应 JSON | [核心示例](core/README.md) |
| 看 Super-agent 的跨任务协调和恢复 | [Unity 本地协调](core/coordination/README.md) |
| 查运行、权限和验收规则 | [ADEAP v0.7 协议正文](../protocol.md) |
| 查字段格式和必填要求 | [Schema 使用说明](../schemas/README.md) |
| 看已有 Unity 实跑结果及其适用范围 | [Unity 历史观察](core/unity-observations.md) |
| 复核旧报告当时使用的材料 | [历史参考说明](../archive/README.md) |

　　核心示例展示单 Agent、按需选择成员的本地组和 Super-agent 协调入口，说明配置、快照、任务结果和评测报告怎样相互引用。示例中的离线结果用于检查协议规则。

　　历史观察保留原始跑次的数据、统计限制和运行包摘要。复核旧结果时，使用当时的规则和证据范围。

　　在仓库根目录执行以下命令，可检查活动 Schema、JSON 引用和一致性向量。

```powershell
python -B tests/fixtures/verify_adeap_documents.py
```

　　在编辑器里打开 [Unity 组定义](core/agents/unity-team/agent.definition.json)，可查看组配置、三位成员及其快照。打开 [开发组长定义](core/agents/lead/agent.definition.json) 可单独检查组长的配置。完整生效配置保存在相应的 `snapshot.vN.json`。
