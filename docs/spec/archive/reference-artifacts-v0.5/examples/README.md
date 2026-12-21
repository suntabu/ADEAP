# ADEAP 核心示例

　　这些示例用一套 Unity 通用开发组，串起“编辑定义、固定版本、执行任务、业务评测、配对验收”的过程。先从完整示例理解文件之间的关系，再按协议和 Schema 核对具体规则。

| 阅读目的 | 入口 |
| --- | --- |
| 看完整过程和对应 JSON | [核心示例](core/README.md) |
| 查运行、权限和验收规则 | [ADEAP v0.5 协议正文](../protocol.md) |
| 查字段格式和必填要求 | [Schema 使用说明](../schemas/README.md) |
| 看已有 Unity 实跑结果及其适用范围 | [Unity 历史观察](core/unity-observations.md) |
| 复核旧报告当时使用的材料 | [历史参考说明](../archive/README.md) |

　　核心示例展示单 Agent 和按需选择成员的本地组，说明配置、版本、任务结果和评测报告怎样相互引用。示例中的离线结果用于检查协议规则。

　　历史观察保留原始跑次的数据、统计限制和运行包摘要。复核旧结果时，使用当时的规则和证据范围。

　　在仓库根目录执行以下命令，可检查活动 Schema、JSON 引用和一致性向量。

```powershell
python -B tests/fixtures/verify_adeap_documents.py
```

　　[配置编辑器设计](../../plans/2026-11-23-adeap-configuration-editor.md) 说明 JSON 源编辑、生效参数与提示词预览的数据流，供后续实现参考。
