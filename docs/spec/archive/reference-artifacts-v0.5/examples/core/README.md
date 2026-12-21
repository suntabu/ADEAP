# ADEAP 本地核心示例

　　同一套 Unity 通用开发组处理修 Bug 和加功能两种任务。组定义只约束组长、开发人员和测试人员如何协作，冷却逻辑的业务要求放在任务和套件中。所有回执、用量与配对结果均为离线演示数据。[协议正文](../../protocol.md)

| 阅读顺序 | 内容 |
| --- | --- |
| [1. 定义与冻结](agents/README.md) | Agent 与组使用统一发现入口，固定实际模型、模板和工具，查看版本差异与回退。 |
| [2. 执行与续跑](tasks/README.md) | 直接执行、按需选成员、分配写入范围、共享预算、等待未知写入和宿主提交。 |
| [3. 业务评测](evaluation/README.md) | 固定任务、初始条件和独立检查规则，从原始观测复算通过与失败。 |
| [4. 配对验收](paired/README.md) | 强单 Agent 与协作组逐对对照，复算质量差与实际资源。 |
| [5. 既有 Unity 观测](unity-observations.md) | 已有真实跑次的取证范围与结论。 |

```powershell
python -B tests/fixtures/verify_adeap_documents.py
```
