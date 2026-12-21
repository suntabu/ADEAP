# 编辑器开发集评测

　　初次使用可先[创建离线分流 Agent](../getting-started/README.md)。下文介绍接入真实模型的组项目。

　　保存组和成员源稿，选择一个已发布快照作为基线，生成候选，再用相同的测试条件分别运行两侧。生成、评测、发布和切换默认快照是独立操作。这些组共用[通用任务运行器](runner.md)。

| 开发集 | 组入口 | 工作成员 | 评分依据 |
|---|---|---|---|
| 订单履约 | [清单](../../examples/fulfillment/agent.manifest.json) | 专员、主管 | [R101 和 R102](../../examples/fulfillment/cases.json) 核对库存恰好足够和库存不足时的发货单与客户通知 |
| Unity 冷却 | [清单](../spec/examples/core/agents/unity-team/agent.manifest.json) | 开发者、测试者、组长 | [cooldown](../../examples/unity-cooldown/team-suite.json) 检查源码产物、真实 EditMode 测试和组长复核 |
| 全栈开发 | [清单](../../examples/full-stack/agent.manifest.json) | 需求、服务端、前端、测试、运维与负责人 | 核对五份交付物的需求编号和组长结论 |
| Unity 全流程 | [清单](../../examples/unity-studio/agent.manifest.json) | 策划、工程、场景资源、交互、测试、发行与负责人 | 核对六份交付物的需求编号和组长结论 |

## 1. 打开工作副本

### 1.1 Windows 独立包

　　完整解压，双击 `ADEAPEditor.exe`。在首页「开发集评测」下选择组。上方「模拟订单组」只用于解释公开历史记录。每次点首页的组按钮都会创建新副本，继续已有项目请用「最近打开」。请勿直接编辑 `Engine`。

　　编辑、候选生成、发布、切换、回退及历史复算不需要模型或联网。独立版从 `Engine` 读取宿主登记的套件与工具，调用前按内置摘要核对目录。工作副本在 `%LOCALAPPDATA%\ADEAPEditor\Examples`，批次与候选在同级 `Runs` 下。直接跳到第 2 节。

### 1.2 从源码构建

　　在 Windows 上安装 .NET 10 SDK 和 Python 3.14。从仓库根目录执行以下 PowerShell 命令。副本只创建一次。后续打开相同路径即可看到该工作副本的历史。

```powershell
python -m venv .venv
.\.venv\Scripts\python -m pip install -r requirements-lock.txt
dotnet build ADEAP.slnx
New-Item -ItemType Directory -Force runs/work | Out-Null
if (!(Test-Path runs/work/fulfillment)) { Copy-Item examples/fulfillment runs/work/fulfillment -Recurse }
if (!(Test-Path runs/work/core)) { Copy-Item docs/spec/examples/core runs/work/core -Recurse }
$orders = (Resolve-Path runs/work/fulfillment/agent.manifest.json).Path
$unity = (Resolve-Path runs/work/core/agents/unity-team/agent.manifest.json).Path
$manifest = $orders
dotnet run --project editor/src/ADEAPEditor.Desktop --no-build -- $manifest
```

　　可把 `$manifest` 改成 `$unity`，也可用编辑器的「打开 Agent」选择组清单。仅打开单个 JSON 没有组级评测入口。保留清单和依赖的相对位置。控制器优先使用仓库内的 `.venv`。

## 2. 修改源稿并生成候选

1. 从左栏选择订单专员，在模块或 JSON 中修改 `responsibilities[0].description` 并保存。可要求专员核对通知单和发货单上的订单号。Unity 示例可修改开发者的 `maxModelRounds`，或者修改组的 `policy.execution.maxReworkRounds`。
2. 点「开发集评测」，确认组名和套件。新建时基线默认为当前快照。订单示例从 v1 开始，Unity 可选 v2、v3，Unity 的 v1 缺少复核策略。
3. 点「仅生成候选」，在「已有候选」点「查看差异」。左侧为所选基线，右侧为读取已保存源稿后生成的组和成员配置。生成不需要启动模型或 Unity。当前宿主允许调整职责、能力说明、模型轮次、已授权模板选择、工具说明、收尾预算和返工上限。扩大权限、替换成员和改变复核规则会被拒绝。
4. 选择已有候选可再次执行。候选保留原基线与成员快照，后续编辑只影响重新生成的候选。更改顶部的基线选择不会重新配对已有候选。

## 3. 执行与历史对比

　　展开「运行环境」，填写本机模型服务、别名与版本。请先启动支持工具调用和结构化输出的本机服务。仅支持 HTTP 回环地址，须指定端口，不接受密钥、查询参数或外部地址。版本由使用者声明。示例使用 `127.0.0.1:18742` 上的 `Qwen3-4B-Instruct-2507-Q4_K_M`，服务需要提供 `/v1/models` 和 `/v1/chat/completions`。启动方法见[本机服务说明](../../runtime/python/README.md)。服务返回的别名不能证明实际加载的权重。

　　[全栈和游戏组](../../examples/teams.md)可填写本批需求。两侧共用同一份输入和物理模型绑定。改变需求、地址、模型名或版本后，旧批次不再列入可比历史。请勿输入敏感资料。只有 Unity 冷却回归需要 PowerShell 7，并需要选择可信 Unity Editor 可执行文件，或在启动编辑器前设置 `ADEAP_UNITY_EDITOR`。冷却任务只派发给计划中的工作成员。组快照保留协调器引用，任务层核验后不派发协调器。开发者写入，测试者依赖最新改动进行只读检查，宿主启动 EditMode，组长依据实际结果复核。公开检查失败且仍有额度时，返工会重新执行受影响的分工。

　　点「评测当前源稿」自动生成并执行。要复用刚才核对的候选，在「已有候选」点「重跑两侧」。控制器先登记两侧，核对相同的套件、模型绑定、插件、初始状态和预算，再按顺序运行。每个用例的工作区彼此隔离。点「复算本批次」无需启动模型或 Unity。完成后改一处源稿，保存并生成下一份候选，再评测一次。可在「结果与历史 → 附加对比」中选择较早批次的候选作为第三列。套件、实现、协议 Schema 或插件资源摘要改变时，历史仍可查看，但不会进入同条件对比。

| 结果 | 解读 |
|---|---|
| 快照摘要 / 运行快照摘要 | 前者是已发布或候选快照，后者是本次绑定工具、模型和模板后的运行快照 |
| 证据复算 | 通用任务使用 Python 和 C# TaskReplay 独立复算。原 Unity＋行程协调实验仍使用独立的 Replay 工具 |
| 通过率及各用例 | 逐题给出结果。有未知项时不显示通过率，避免把缺证当成失败或通过 |
| 返工、耗时、调用和用量 | 显示该侧各用例合计。请求、工具及 token 来自实际记录 |

　　选择历史批次后点击「复算本批次」。两种语言分别读取同一侧封存的原始材料，无需连接模型或启动 Unity。「原始证据复算一致」表示两种实现都从 Unity 原始测试记录或订单单据重建了各轮公开观察，逐题结果相同。业务仍可能失败。详见[原始材料复算](runner.md#6-从原始材料复算公开检查)。若某侧有分歧或缺证，该侧显示未知，另一侧可独立计分。「核验并对比交付物」会重新复算，再展示已核实的各题产物与组长结论。未核实的一侧只显示状态。运行器缺失时请重新构建解决方案。

　　历史列表显示上次保存的结果。标为「仅 Python」或「双语言一致」的旧记录可手动复算以核验原始材料。复算缓存写入批次目录的 `recheck.json`，不覆盖原始 `report.json`。缓存不参与下一次核验。若要核查当前磁盘材料，请再次复算。正式配对还需要另行登记。

## 4. 核对原始材料

　　源码版数据位于 `runs/editor/<工作副本标识>/`，标识由清单绝对路径计算。`candidates` 保存两侧快照，`batches` 保存评测记录。每批有 `registration.json`、`runtime.log`、`report.json`。新批次中每侧都有独立的 `lock.json`、`frozen/`、`work/` 和完成后的 `seal.json`。查看 `work/case-N/step-M/mXX/` 可核对模型请求和工具回执。

```powershell
$cli = "runtime/python/development.py"
$index = .\.venv\Scripts\python -B $cli list $manifest | ConvertFrom-Json
$batch = $index.history[0]
.\.venv\Scripts\python -B $cli rescore $manifest $batch.id
$run = Join-Path $index.root ("batches/" + $batch.id)
```

　　例如，单独核对候选侧时，从事先保存的登记和原报告提取两个摘要。以下示例假定本机的原始文件可信。

```powershell
$lock = (Get-Content "$run/registration.json" -Raw | ConvertFrom-Json).arms.candidate.lock
$seal = (Get-Content "$run/report.json" -Raw | ConvertFrom-Json).results.candidate.seal
.\.venv\Scripts\python -B runtime/python/task_compare.py "$run/candidate" $lock $seal
```

　　详见[通用评分命令](runner.md)。应在可信位置另存登记和结果摘要。不要公开运行目录，详见[安全说明](../../SECURITY.md)。

## 5. 发布、切换和回退

- **发布候选**会把选中候选及所需成员快照加入当前组副本的清单，保留原始 ID 和摘要。不会将后续源稿修改混入，也不会更新成员自己的默认入口。
- **设为默认**经确认后更新 `currentSnapshot`。下次新建候选以它作为默认基线。
- **回退上次切换**恢复前一个默认快照，可按切换历史依次回退。历史记录继续指向原快照。

　　其他窗口已更改清单时，请刷新后重新确认。已有快照不可覆盖。发布与切换仅影响本地文件，不表示正式验收通过。需要 `activationGate` 的组不在此入口的支持范围内。

## 6. 登记另一套开发集

　　由宿主维护[开发集登记表](../../runtime/python/development-profiles.json)，用组 ID 关联可信包根目录、组相对路径、支持的基准快照、用例、工具插件和必需资源。`versions` 最后一项提供候选绑定所用的成员与权限上限，`exclude` 标记仅供查阅的快照。套件定义见[运行器教程](runner.md)。登记表随桌面工程构建，修改后须重建。工作副本只提供配置数据，不能指定可执行插件或请求地址。新资源种类或新界面标题需要宿主和语言包支持。

## English quick path

Open an order or Unity group manifest from the working copies above. Edit a member, save, choose **Development evaluation**, select a baseline and click **Prepare only**. Inspect the diff and check the model under **Runtime**. Only the Unity suite requires Unity Editor. Under **Saved candidates**, rerun the pair, then compare the candidate with a previous batch under the same conditions. Recheck evidence offline. Publishing a candidate and changing the default are separate actions.
