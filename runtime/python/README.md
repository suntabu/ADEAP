# ADEAP 本地运行器与 Unity 开发集

　　新增业务请从 [runner.py](runner.py) 和[订单履约教程](../../docs/tutorials/runner.md)开始。通用任务共用 [core](core/) 的绑定、模型请求、工具权限和预算。Unity 项目、源码限制和测试进程在 [adapters/unity](adapters/unity/) 内，只有选择相应入口或插件时才加载。

　　[通用任务复算](../../docs/tutorials/runner.md)支持单独运行 Python 或 [C#](../csharp/TaskReplay/)，也可用 [task_compare.py](task_compare.py) 对比两份结果。编辑器对新的开发集评测和手动复算都使用双语言核对。两种实现按[已登记的观察类型](../observers.json)分别解析 Unity 测试记录或重建订单单据，不加载业务插件。

## Unity＋行程协调实验

　　以下是独立的 ADEAP 0.7 协调实验，使用一个全局 Super-agent、一个可发现的组、组内按需串行委派和独立的只读回复。组内支持一个提交者、一个可写产物、一项公开进程检查、按规则复核和有限返工。模型必须自己选择协调动作和成员，发出原生工具调用。执行失败会保留当次材料，不能在同一个登记目录重开。

　　从[编辑器开发集入口](../../docs/tutorials/development.md)可使用已保存的源稿生成候选，用通用运行器对比订单履约或 Unity 冷却任务。下文的协调实验从已有快照开始，历史记录在编辑器中仍可复算。

用组清单启动新计划时，向 `freeze.py` 指定 `--manifest`，生成单侧 `current` 并保留默认组的返工额度。请使用对应的 Unity 组清单。

## 1. 入口和控制边界

| 文件 | 责任 |
| --- | --- |
| [freeze.py](freeze.py) | 从协议示例的 manifest 读取当前快照，核对规范、成员身份和引用。保存原快照，生成带本地绑定的派生快照和候选 TaskPlan。按事件预编候选，只有实际派发才启动。 |
| [engine.py](engine.py) · [协调窗口](adapters/unity/window.py) | 按快照拼装模板、角色、任务和授权反馈。根据事件权限及交付要求形成动作选项，由模型选择。根据授权名单派发成员，核对工具、范围、额度和检查结果。 |
| [resources.py](adapters/unity/resources.py) | 描述本机可执行的两类工具适配器，受限写入及 EditMode 检查。允许的源码语法沿用原 Unity 夹具限制。独立验收在另一份目录执行，结果不反馈给模型。 |
| [replay.py](adapters/unity/replay.py) · [C#](adapters/unity/Program.cs) | 各自读取锁、实际响应、工具证据、进程日志、XML 和提交物。分别判定，互不读取对方结果。C# 复用已有的 JCS 和 JSON 访问辅助代码。 |
| [compare.py](compare.py) · [controls.py](controls.py) | 比较复算结果，并在临时副本中篡改角色、回执、检查结果和返工次数，检验两侧是否拒绝。 |

　　核心运行器没有成员名、冷却题、行程目的地、分派次序或标准答案。宿主给读写工具绑定本地资源。组长每次用模型提出一个分工或审核决定，成员收到的是其职责和当前可见工具。授权判断在操作生效前执行。产物改变后旧检查失效。已证失败后的写入分工计入返工，原样写回会停止。首次开发不计返工。任务要求中的自然语言顺序不会自动升级为强制权限。

　　该子集只解释已有快照及本地绑定文件，支持 llama.cpp 的 OpenAI 兼容接口与 GLM Messages 接口。绑定文件里的 contracts、profiles、host、assertions 是试验宿主配置。工具、预算、角色和验收依据各有来源，不能把这些扩展当成新协议字段。协调动作、快照、计划、检查回执和工作流复核记录按现有 Schema 约束。每次成员工具分工只接受一次调用，不支持任意工具链、多组路由、长期记忆、重启续跑或正式配对报告。

## 2. 模型和案例

　　在仓库根目录构建 `dotnet build ADEAP.slnx`，按[快速开始](../../README.md)安装 Python 依赖。下列命令里的 `python` 指已安装依赖的解释器。真实执行还需要 PowerShell 7、Unity Editor（案例使用 6000.3.0f1）以及模型服务。

| 配置 | 用途 |
|---|---|
| [independent.json](independent.json) | 本机 Qwen，无人工修法 |
| [glm-independent.json](glm-independent.json) | 智谱 GLM-5.2 Messages 接口，无人工修法。请求和源码将发往云端 |
| [experiment.json](experiment.json) · [calibrated.json](calibrated.json) | 含精度提示的开发集，用来对照提示词 |
| [diagnosed.json](diagnosed.json) · [developer-only.json](developer-only.json) | 给组长和开发或仅给开发明确修法，仅适合检查执行流程 |

　　每个配置分别生成两份组快照，生效配置只改 `maxReworkRounds`（0 与 2）。角色、工具和提示来自 [Unity 组](../../docs/spec/examples/core/agents/unity-team/agent.manifest.json) 与 [全局助理](../../docs/spec/examples/core/coordination/workflow/coordinator/agent.manifest.json) 的当前快照和对应的实验绑定。起始候选和工具都在 [Unity 示例](../../examples/unity-cooldown/README.md) 中。脚本定位资源时使用仓库根目录。每次运行使用全新目录，不在同一登记下重试。

## 3. 绑定与执行

　　在当前进程设置以下环境变量。请使用已有文件的绝对路径。配置只能引用表中各自对应的环境变量，不能指定其他可执行文件。只有真实运行才需要这些资源。登记时将所选文件的绝对路径和摘要保存在本机输出中。

| 变量 | 何时需要 |
|---|---|
| `ADEAP_UNITY_EDITOR` | 两种配置，Unity 编辑器可执行文件 |
| `ADEAP_MODEL_SERVER` | 本地配置，已启动的 llama-server 可执行文件 |
| `ADEAP_MODEL_WEIGHTS` | 本地配置，对应 GGUF 权重 |
| `ADEAP_GLM_API_KEY` | GLM 调用时由进程环境提供，不写入 JSON，不读取桌面应用的账户配置 |

　　本地模型服务需自行启动并支持工具调用与结构化输出。端点固定为 `http://127.0.0.1:18742/v1/chat/completions`，模型别名为 `Qwen3-4B-Instruct-2507-Q4_K_M`。云端适配只使用配置指定的智谱 Messages 地址，禁止重定向。云端保存脱离鉴权头的原生请求和响应体，并独立核对它们与转换后记录的一致性。模型别名不能证明服务商具体使用的权重版本。

```powershell
$src = "runtime/python"
$config = "independent.json"  # 使用云端时改为 glm-independent.json
$run = "runs/" + [guid]::NewGuid().ToString("N")
$lock = python -B "$src/freeze.py" "$src/$config" $run
if ($LASTEXITCODE -ne 0) { throw "登记失败" }
$lock
python -B "$run/frozen/engine.py" $run $lock
if ($LASTEXITCODE -ne 0) { throw "运行未完成，请检查原始记录" }
python -B "$src/compare.py" $run $lock
python -B "$src/controls.py" $run $lock
```

　　不要运行他人提供的 `frozen/engine.py`。最后两条命令只复算证据。请保存登记时输出的摘要。默认使用本仓库构建的两份复算器，调用前请注明当前工具修订。仅在独立审核历史代码、核对外部保管的登记摘要并隔离环境后，才能显式使用 `--trust-frozen-code`。这个选项会执行包内程序。每个 mNN 目录代表一次模型请求。宿主独立验收单列，耗时不计入任务窗口。缺证或不一致时应检查原始记录。工具只做本地完整性检查，没有第三方时间戳。单次开发集不能说明长期可靠性。

## 只读查看与对外分享

　　只查看一侧的宿主计数时，运行 `python -I -B runtime/python/view.py "$run/allow/outcomes.json"`。输出标为未验证，不加载运行包代码。需要复算时，从可信副本执行 `python -B runtime/python/compare.py $run $lock --summary-only`。只输出各侧的计数，顺序与登记表一致。不要公开完整的 runs 目录。详见[安全边界](../../SECURITY.md)。
