# ADEAP v0.7 跨语言离线复算

　　本目录复算修订 `2026-12-24.2`，并保留 `2026-11-27.2` 的对照。Python 和 C# 分别从同一份协议、Schema 和制品目录取输入，独立实现判定。运行对象是合成材料。

## 1. 如何复算

　　需要 .NET 10 SDK 和 Python。首次安装 Python 依赖后，从仓库根目录执行下面的命令。

```powershell
python -m pip install -r requirements.txt
python -B evaluation/independent/compare.py
dotnet build evaluation/independent/CSharp
python -B evaluation/independent/compare_registration.py
python -B evaluation/independent/compare.py docs/spec/archive/reference-artifacts-v0.7-2026-11-27.2
```

　　对照器先核验适用修订的正文原始字节与 Schema 的 JCS 摘要，然后复制制品到临时目录，把向量中的预期结论移出，随机替换用例 ID 并打乱顺序。两套程序收到同一临时目录。运行结束后，对照器恢复原用例名，逐项输出两种语言的 `outcome`、`reason` 和原向量期望。对照结果有差异时退出码为 `1`，输入、构建或运行出错时为 `2`。

　　向量修改发生在各自的内存副本中。两侧各自重算受影响的引用摘要。审计原始修订时读取已归档的制品及 Schema，保留当时的诊断词汇。[系统配对向量](../../docs/spec/examples/core/coordination/system-pairing/offline-vectors.json) · [运行保障向量](../../docs/spec/examples/core/operational-assurance/offline-vectors.json)

## 2. 对照结果

| 修订 | 判定一致 | 判定和原因码均一致 |
| --- | ---: | ---: |
| `.2` 归档对照 | 39 / 39 | 21 / 39 |
| `.3` 系统配对 | 17 / 17 | 17 / 17 |
| `.3` 运行保障 | 32 / 32 | 32 / 32 |
| `2026-12-24.2` 系统配对 | 28 / 28 | 28 / 28 |
| `2026-12-24.2` 运行保障 | 32 / 32 | 32 / 32 |

　　当前修订的 60 条结果和原因均与事先锁定的向量一致。另有 [10 条独立推断用例](../../docs/spec/examples/core/coordination/system-pairing/inference-vectors.json)，在两侧复算前移除期望值。另用 `compare_registration.py` 对照 13 条登记用例，涵盖单目标登记资格和配对适用规范。外层程序生成合成制品和可信观测清单，C# 只接收制品与清单，重新核对引用、规则修订和登记绑定。这里仅对照登记门槛，业务评分由核心复算器另行检查。旧修订的表格行保留当时的结果。

　　`.3` 两侧的 49 条判定与原因也都匹配预先给出的向量。`.2` 仍以退出码 `1` 报告原有的 18 项原因码差异，`.3` 以退出码 `0` 结束。

## 3. 新增边界

| 领域 | 两侧一致的判定 |
| --- | --- |
| 写入生效 | 期限内实际生效，即使回执晚到也通过。实际生效恰在到期时判失败。只见晚回执而无生效证据时判证据不足。可信上界早于到期时通过，上界等于到期时仍不足以证明实际超期。 |
| 物理输出上限 | 实际上限等于预留时通过，超过预留时优势不成立。缺派发上限观测时判证据不足。 |
| 检查器 | 未知版本返回 `insufficient_evidence / unsupported_checker`。现有两项交付用随制品提供的 `json-fields` 配置执行。 |
| 诊断 | 多个已证原因按协议阶段与优先级选择。复合向量同时提供重复写入证据和身份变化，两侧以 `duplicate_effect_observed` 为主原因。 |

　　原 `.2` 的额外探针曾把重发设在 `08:00:01.200Z`，去重保证到 `08:00:01.250Z`，回执观测在 `08:00:01.290Z`。Python 判证据不足，C# 以观测时刻作可能生效的上界而判失败。`.3` 保留这组时间关系并移除可信生效时点，两个实现均判 `insufficient_evidence / required_evidence_missing`。[工具规则](../../docs/spec/protocol.md#36-工具调用与未知效果)

　　这些结论覆盖所列离线制品。正式宿主仍须提供可信来源、实际派发证据和真实业务评分。自由文本汇报的措辞需由已声明的独立检查器核实，合成观测不能作为正式运行证明。
