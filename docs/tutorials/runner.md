# 用同一套运行器接入新业务

　　[通用命令行入口](../../runtime/python/runner.py)读取单 Agent 或组的定义、快照或清单。宿主用例提供任务和验收规则，工具通过命令行显式授权。下面的订单履约示例只用 Python、本机模型和仓库内的协议 Schema。

## 1. 运行订单履约组

　　在仓库根目录安装 [Python 依赖](../../requirements.txt)。样例使用本机 OpenAI 兼容服务，地址为 `http://127.0.0.1:18742/v1/chat/completions`，模型别名见 [cases.json](../../examples/fulfillment/cases.json)。可修改测试文件中的地址、别名和绑定版本。内置网络适配器仅直连回环地址，不跟随重定向。服务必须返回模型别名、工具调用、结构化输出和用量。每次试验使用新目录。

```powershell
$r = "runtime/python/runner.py"
$p = "examples/fulfillment"
$out = "runs/order-" + [guid]::NewGuid().ToString("N")
$lock = python -B $r prepare $out --package $p --entry "$p/agent.definition.json" --suite "$p/cases.json" --plugin "$p/tools.py"
if ($LASTEXITCODE) { throw "prepare failed" }
$run = python -B $r run $out $lock --plugin "$p/tools.py" | ConvertFrom-Json
if ($LASTEXITCODE) { throw "run failed" }
python -B $r score $out $lock $run.seal
```

　　`prepare` 仅绑定和登记。它按 ADEAP 0.7 Schema 校验定义，解析成员和模板，保存生效快照与每题的 `TaskPlan`。入口为清单时采用 `currentSnapshot`，组快照使用成员的固定引用。直接传定义时读取当前草稿。清单激活门槛、长期协调和记忆管理需要其他宿主能力，通用入口不接管这些职责。

　　`run` 为每题创建独立工作区。专员查询库存，再调用保存工具。工具接收一次订单号以及模型决定的动作和通知代码，返回两份 JSON。公开检查只看两张单的编号是否关联。主管按当前产物和检查结果复核。`score` 还会核对每张单的原订单号、动作和通知代码。即使两张单一致，也可能一起填错。用例预期值不会作为任务输入发送。

| 用例 | 下单数量 | 库存 | 发货动作 | 通知 |
|---|---:|---:|---|---|
| R101 | 5 | 5 | `ship` | `ready` |
| R102 | 3 | 2 | `backorder` | `waiting` |

　　要单独试专员，把 `--entry` 指向 `"$p/clerk/agent.definition.json"`，其余参数和两道题不变。此时没有主管复核。要试 Unity，使用下面的登记命令，然后沿用上面的 `run` 和 `score`，把插件路径换为 `$plugin`。先设置受信任的 `ADEAP_UNITY_EDITOR`，并检查 [Unity 测试环境](../../examples/unity-cooldown/README.md)。此处使用单 Agent 的现行快照。

```powershell
$r = "runtime/python/runner.py"
$p = "docs/spec/examples/core"
$plugin = "runtime/python/adapters/unity/tools.py"
$out = "runs/cooldown-" + [guid]::NewGuid().ToString("N")
$lock = python -B $r prepare $out --package $p --entry "$p/agents/solo/agent.manifest.json" --suite examples/unity-cooldown/runner-suite.json --plugin $plugin
if ($LASTEXITCODE) { throw "prepare failed" }
$run = python -B $r run $out $lock --plugin $plugin | ConvertFrom-Json
if ($LASTEXITCODE) { throw "run failed" }
python -B $r score $out $lock $run.seal
```

## 2. 新业务要提供什么

| 输入 | 谁维护 | 契约 |
|---|---|---|
| [组定义](../../examples/fulfillment/agent.definition.json)、[执行者](../../examples/fulfillment/clerk/agent.definition.json)、[主管](../../examples/fulfillment/supervisor/agent.definition.json) | Agent 作者 | 标准 ADEAP JSON，引用限制在 `--package` 内。提交者与受派成员的范围分别声明。 |
| [工具和观察函数](../../examples/fulfillment/tools.py) | 受信任的宿主开发者 | 仅 `--plugin` 指定的本地代码能注册。可多次指定，不从 Agent、用例或证据自动导入。 |
| [用例](../../examples/fulfillment/cases.json)、[库存](../../examples/fulfillment/stock.json)、[复核规则](../../examples/fulfillment/review.json) | 测试方 | 声明模板、模型绑定、预算、初始值、输出路径、公开检查与独立断言。用例文件是本地测试约定，协议版本不变。 |

　　受信任的插件定义 `register(host)`。`host.tool(id, name, access, handler, version="1")` 把工具 ID 映射到模型函数名。`handler(args, files, evidence)` 得到已验证参数、当前工作区的隔离副本和本次证据目录，返回 `(模型可见结果, 路径到新值的字典)`。读工具必须返回空变更。运行器检查访问级别、参数和返回值 Schema，写入只能落到本题声明且获授权的具体产物上。宿主保存逻辑路径到 JSON 值的映射。摘要按各值的 JCS 字节计算。二进制、真实进程和隔离环境由适配器处理。

　　`host.checker(name, observe)` 注册公开观察函数。`observe(artifacts, evidence)` 保存原始证据并返回 JSON，`checks` 用 `observer` 选它，用 `equals` 对 `/observation/...` 判断。组的检查 ID 必须与 `requiredChecks` 相同，复核单独使用 `reviewRule`。`assertions` 对交付对象的 `/artifacts`、`/output` 和 `/checks` 应用等值断言。宿主只在运行结束后评分。公开检查用于当轮决策。离线复算还要求评分器能从留存材料独立推导该观察，详见第 6 节。

　　`host.dependency(name, path)` 固定额外文件。`host.provider(name, factory)` 注册其他模型传输。`factory(endpoint)` 返回 `(folder, body) -> answer` 函数，按[内置传输](../../runtime/python/core/providers.py)保存 `response.json` 和传输证据。模型参数默认来自定义，若用例显式提供 `model.parameters`，整组替换并记入生效快照。服务自报别名不能证明底层权重身份。

　　插件拥有当前进程的本机权限。只安装自己审核过的代码，严禁接受模型指定的插件或凭据。文件范围约束适用于返回的变更，不能沙箱化任意 Python。用例的输入、初始文件、同组先前结果可能发给模型，只放本次获准共享的信息。

## 3. 分工与续跑

　　用例可用 `members` 收窄 `on_demand` 组，用 `dependsOn` 声明成员间的先后关系。未指定时采用全名单，`all` 要求全部参与。主成员授权的分工由宿主预先编成计划，主成员负责最终输出。各批次读取同一份起始副本。仅在依赖完成、写入集合不相交且 `maxParallel` 和预算允许时并行。需要读取另一成员刚写的值时必须声明依赖。每次模型调用可发出一个工具请求，回执进入下一轮，最后一轮留给结构化输出。每次请求均计数。组内预留收尾预算。自动返工需要单一明确写入者、公开检查的失败诊断及足够的模型轮次与预算。重新派发该写入者及依赖它的下游分工。

　　调试时可在上面完成 `prepare` 后把一次 `run` 拆成两次。第一条命令完成一批后退出，第二条命令先核对上次打印的检查点摘要，再接着执行。

```powershell
$step = python -B $r run $out $lock --plugin "$p/tools.py" --step | ConvertFrom-Json
$run = python -B $r run $out $lock --plugin "$p/tools.py" --checkpoint $step.checkpoint | ConvertFrom-Json
python -B $r score $out $lock $run.seal
```

　　续跑继承调用、用量、已写产物、返工轮数和截止时间，暂停时间也占额度。已完成的批次不会重放。若某次调用后意外中断，工作区与最后一个可信检查点不符，停止并先核对外部效果。此实现只支持批次边界恢复。它不自动重发效果未知的调用。

## 4. 核对结果

　　分别保存登记摘要和最终证据摘要，复算时从受信位置传入。`score` 不需要加载插件、启动模型或使用原始源稿。它核对登记与证据清单、成员和轮次、工具回执、授权变更、产物、公开检查及复核，再复算断言。退出码 `0` 表示全部通过，`1` 表示业务未通过，`2` 表示缺证或无法核对。执行中断未产生完整封存时应视为缺证。模型失败或中途报错仍保留已写的材料。

| 文件 | 内容 |
|---|---|
| `lock.json`、`frozen/` | 核心与插件摘要、快照、任务计划、初始状态、检查规则和用例 |
| `work/case-N/step-M/mXX/` | 成员、模型请求和响应、工具意图、回执或结构化输出 |
| `work/case-N/step-M/check-K/` | 观察函数的原始材料、检查证据和回执 |
| `work/case-N/step-M/delivery.json` | 实际交付、产物内容、摘要和提交判定 |
| `seal.json` | 运行材料的文件摘要与登记引用 |

　　这是开发集复算。计时和文件采集由本机宿主提供。复算器核对已支持的原始格式，不提供第三方签名。正式配对、长期协调各有额外要求。Unity＋行程协调实验仍使用[专用入口](../../runtime/python/README.md)。

## 5. 用两种语言独立复算

　　安装 .NET 10 SDK 后，可把同一个运行目录和事先保存的两个摘要交给 [C# TaskReplay](../../runtime/csharp/TaskReplay/)。C# 不调用 Python，也不读取 Python 的结论。沿用上面的 `$out`、`$lock` 和 `$run.seal`。

```powershell
dotnet build runtime/csharp/TaskReplay
dotnet runtime/csharp/TaskReplay/bin/Debug/net10.0/TaskReplay.dll $out $lock $run.seal
python -B runtime/python/runner.py score $out $lock $run.seal
python -B runtime/python/task_compare.py $out $lock $run.seal
```

　　最后一条命令运行两个评分器并比较完整报告，输出 `python`、`csharp` 和 `verdict`。除了通过与否，还核对每条断言、公开检查、主管复核、实际提交、返工次数、预算和用量。两边都先从原始证据重算每轮公开观察，与当时的观察和回执核对，再按固定的 JSON 等值规则计分。复算不会执行插件或重新运行测试。

| 退出码 | 对比结果 |
|---|---|
| 0 | 两边一致，全部通过 |
| 1 | 两边一致，至少一题失败 |
| 2 | 两边均判证据不足 |
| 3 | 两份报告存在差异，暂停该侧计分 |
| 4 | 复算工具不可用或执行异常 |

　　[编辑器](development.md)按基线和候选分别执行对比。默认构建为 Debug。命令行使用 Release 构建时设置 `$env:ADEAP_BUILD_CONFIGURATION = "Release"`。

## 6. 从原始材料复算公开检查

　　[Python](../../runtime/python/core/observations.py) 和 [C#](../../runtime/csharp/TaskReplay/Observers.cs) 分别实现解析和判定。两个评分器共用[受信任的检查配置](../../runtime/observers.json)，其中只列输入字段、测试名单和固定摘要。用例中的 `observer` 只能选择已支持的配置，不能加载评分代码。C# 在构建时嵌入配置，修改后须重新构建。

| 观察函数 | 原始证据 | 复算规则 |
|---|---|---|
| `editmode` | 每轮的 `input.cs`、`process.jsonl` 和 NUnit `results.xml` | 核对登记的测试源码摘要和本轮送测源码。进程须正常结束且未超时，XML 中的进程号和测试时间须符合进程记录。同一运行内不能重复使用同一次进程记录。要求 EditMode、指定的测试全名各出现一次、套件及根节点计数一致。退出码 0 且测试、套件和整次运行均通过才算成功。已完成的失败需与退出码 2 一致。 |
| `linked-records` | 每轮经工具写入的 `dispatch.json` 和 `notice.json` | 先从写入回执重建两张单据，按非空且相同的 `orderId` 复算关联。最终交付须与重建内容一致。另用冻结的用例断言逐项核对原订单号、动作与通知代码。 |
| `all-equal` | 逻辑产物集合 | 与用例为该检查指定的非空值 `value` 逐一比较，输出 `ok`。适合简单 JSON 回归用例。 |

　　每条结果中的 `rawChecks` 按轮记录检查 ID、步骤、配置摘要、产物集合摘要、判定和关键事实。例如 Unity 报告含进程号、退出码、源码及 XML 摘要、每个测试的结果。订单报告含两张单据的关联字段。公开检查通过后仍须核对主管复核、提交、用量和业务断言。

　　缺少必要材料、检查类型未知、插件观察与原始证据冲突或回执不一致时，受影响的一侧返回 `insufficient_evidence`。证据完整并确认未达要求才计业务失败。没有交付源码时，核实没有该轮测试材料后按未提供候选处理，不能声称执行过测试。

　　新业务可复用现有规则。新的原始格式需要在两种语言中分别补充解析及反例测试。宿主仍须保证采集和封存可信。进程记录与 XML 的一致性无法证明外部系统未被篡改，单据核验也不能证明真实库存和物流状态。

## 单 Agent 模板

　　[新建需求分流](../getting-started/README.md)自动提供可执行的清单和开发集。使用原始 [decision](../spec/examples/core/operational-assurance/roles/decision.definition.json) 或 [research-report](../spec/examples/core/operational-assurance/roles/research.definition.json) 时，宿主需绑定定义中的模型 ID、渲染器、模板和工具。参考入口在套件的 `model.parameters` 指定实际参数（例如 `{"temperature":0,"maxOutputTokens":512}`），仅支持这两项和可选的 `seed`。没有覆盖时，源稿内不支持的推理参数会导致拒绝。调研还需要绑定只读工具、提供可引用材料。

　　运行器只为对应类型展开协议 Schema 内的 DecisionOutput 和 ResearchReportOutput，拒绝其他外部引用。查看[模板测试](../../tests/test_first_use.py)可了解如何绑定这两个原始样例。固定回复用于核对模板和评分器，不能证明模型具备调研能力。
