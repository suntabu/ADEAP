# 五分钟创建、运行和评测一个 Agent

[English](#english) · [支持范围](../reference/support.md) · [开发组教程](../tutorials/development.md)

　　先让一个决策 Agent 给需求分流，看看它为什么把「调整移动端布局」分给了其他组。修改两个关键词后，重新评测同一批题。整个练习不联网、不调用模型，也不需要 Unity。五分钟从打开独立版算起。

## 1. 创建自己的项目

　　Windows x64 用户请将 **ADEAP-Editor-win-x64-0.1.0-preview.10.zip** 完整解压到空目录，保留 Engine 和 Examples，再打开 **ADEAPEditor.exe**。本地打包后文件位于 `artifacts/0.1.0-preview.10/`。从源码开始请先完成[环境准备](#source)。

　　在首页点 **创建我的第一个 Agent** 或右上角 **新建**，选择 **需求分流 · 决策型**，填写名称并选择父目录，点 **创建并打开**。每次创建都会分配独立的 Agent ID 和新目录。记下保存位置，之后可通过「最近打开」回到同一个项目。

![新建项目，默认选择需求分流](../media/new-project.png)

| 文件 | 用途 |
|---|---|
| `agent.manifest.json` | 重新打开项目的入口，指向源稿、已发布快照和默认快照 |
| `agent.definition.json` | 在这里编辑问题、选项和分类依据 |
| `cases.json` | 可替换的本地开发集，包含输入与预期选项 |
| `snapshot.v1.json` | 创建时的基线。保留原件，直接编辑源稿即可 |
| `renderer.json`、`templates.json`、`spec-revision.*.json` | 宿主绑定的渲染规则、提示模板和规范标识 |

## 2. 先看失败的题

　　点 **开发集评测**，保留 **离线关键词模拟**。基线选 v1，可给快照填写名称和修改说明，例如「初始分流」「保留模板规则」。名称和说明随本地候选及批次保存，不影响运行参数。点 **评测当前源稿**。编辑器自动生成候选并执行，完成后打开 **结果与历史**。第一次源稿没改，两侧应同为 **8/10**。点 **核验并对比交付物**，勾选 **仅看错题**。在下拉框选题，或点 **上一题 / 下一题** 查看输入、实际输出和预期值。双版对比会列出任一侧答错的题。取消筛选后选择 **全部题目** 可还原完整 JSON。

| 题号 | 输入 | v1 | 预期 |
|---|---|---|---|
| R04 | 调整移动端布局 | other | frontend |
| R08 | 修复鉴权失败 | other | backend |

　　模拟器只看请求中的需求和选项。在最后一项之前，逐类统计命中的不同关键词，逗号或中文逗号分隔，不区分大小写。最高分并列或均为零时选最后一项。预期值只供评分使用。模拟请求不产生模型 Token 费用，成绩只说明规则在这批题上的表现。

## 3. 只改源稿，比较两次结果

　　关闭评测窗口，在 **模块编辑 → Agent 类型参数** 中找到 `choices`。**模型参数** 用于配置模型推理。默认用表格编辑。把前两行的「判断依据」改为下列内容，保留第三行。可增删或上下移动选项，离线模拟把最后一行当作兜底。点 **JSON** 可批量编辑整个数组。点 **应用到草稿**，保存后重新打开评测，基线仍选 v1。点击 **评测当前源稿**。

　　**新评测** 页只需选基线和运行环境。想先核对配置，可点 **仅生成候选**，在 **已有候选** 中查看差异并执行。已有候选始终使用生成时锁定的基线。**结果与历史** 页只显示所选批次，按需从 **附加对比** 选取同条件下更早的结果。

![新评测页面，基线 v1 与已保存的源稿对比](../media/evaluate-draft.png)

```json
[
  { "id": "frontend", "criteria": "按钮,页面,表单,布局" },
  { "id": "backend", "criteria": "接口,数据库,缓存,鉴权" },
  { "id": "other", "criteria": "无法确定" }
]
```

　　预期 v1 **8/10**、候选 **10/10**。历史对比只列出测试条件一致的批次。选中原批次，点 **复算本批次**。两种语言分别读取原始记录，缺失必要材料时保留证据不足。

![同一批 10 道题的基线和候选结果，R04、R08 的实际选项已修正](../media/first-evaluation.png)

　　需要启用新快照时，在 **新评测 → 已有候选** 中选择并发布候选，再在 **管理默认快照** 中设为默认，分别确认。发布只加入清单，切换才改变默认值。点 **回退上次切换** 回到 v1，再复算已保存批次。开发集成绩不授权正式上线。

　　如果源稿和候选不一致，编辑器会提示哪些文件有变化。要评测新改动，点 **评测当前源稿**。只有想重跑旧快照时才勾选忽略当前源稿。底部显示所选批次的基线和候选成绩。Python 与 C# 复算一致只说明评分相同，答错的题仍计为失败。

　　对比交付时，先看有变化的题数和新通过、新失败的题数，再看文本差异。同一道题的结果和复核意见同时变化只算一题。双栏默认同步滚动，可取消勾选后分别查看。

　　**如何看 `rawVerified`**　结果中基线和候选各有自己的标记。`true` 表示 Python 和 C# 复算一致，且每道题至少有一项检查从原始测试记录或业务产物复算。它不保证所有检查都覆盖，也不保证答对。`false` 表示未满足这一覆盖条件。离线关键词分流只核对输出的选项与预期答案，没有这类原始产物检查，所以即使满分也会显示 `false`。先看 `state` 和 `agreed` 确认复算情况，再看 `cases` 的逐题判定。字段缺失时不能推断已经核验。

## 4. 换成自己的业务

　　在源稿里把问题改为「哪个组负责售后工单？」，前两项 ID 改为 `returns` 和 `shipping`，关键词分别改为「退款,退货」和「快递,物流」。保留兜底项 other。保存源稿。进入 **运行环境 → 编辑测试集**，默认显示表格。点 **清空重建 → 确认清空**，填写第一题，用 **新增用例** 或 **复制** 添加其余题，从下拉框选择预期结果，可删除多余行。点击 **保存测试集** 后再运行。

　　选项列表来自已保存的源稿。若旧答案已经失效，表格会保留原值并提示重新选择。测试集和源稿分别保存，编辑测试集不会自动更新已生成的候选。切换到 **JSON** 可以粘贴以下三道题，也可以直接在表格里按相同内容填写。

```json
[
  { "id": "A1", "text": "我想退款", "expected": "returns" },
  { "id": "A2", "text": "怎么查物流", "expected": "shipping" },
  { "id": "A3", "text": "退货快递费由谁承担", "expected": "other" }
]
```

　　JSON 模式会随输入更新题数。结构无法解析时显示「— / 100」，请按提示修正格式或用例内容。

![表格可直接编辑输入和预期选项，也可切到 JSON](../media/case-table.png)

　　这次选项 ID 集合与模板 v1 不同，点击 **评测当前源稿** 时只运行候选。模板不执行、不计分。若某题的预期 ID 在候选中不存在，请先更新测试集。第三题两组各命中一次，按规则选 other。候选应得 **3/3**。

　　要让本版成为后续比较的起点，在 **结果与历史** 中点 **发布并用作基线** 并确认，无需切换默认快照。已发布的版本直接点 **用作基线**。关闭评测窗口，修改源稿并保存。回到同一项目评测时确认所选基线，再点 **评测当前源稿**。编辑器重启后可在 **对比基线** 重新选择。两版选项 ID 集合相同即可执行两侧评测。请自行确认同一 ID 的业务含义没有改变。

　　也可以先做一次错误答案对照。将 A1 的预期值改为 shipping，在 **已有候选** 选中刚才的候选重跑，候选应降到 **2/3**。这一步验证评分器会识别错误答案。测试集按批次保存，改题后不会与旧批次混作同条件比较。可填写 1–100 题，ID 不能重复。继续扩展时先固定一批未用来改规则的题目。

　　每批生成的 `evaluation/suite.json` 是 ADEAP EvalSuite，旁边有初始状态和检查规则。它从本次开发集导出供查阅。执行和复算使用登记时锁定的两侧输入，修改导出件不会改变成绩。项目目录之外的评测记录位于独立版的 `%LOCALAPPDATA%\ADEAPEditor\Runs` 或源码版的 `runs/editor`。移动项目会改变本地历史索引。请求和答复可能含私有信息，请勿直接公开。

## 5. 连接模型或排查问题

- 真实模型需要本机服务支持 `GET /v1/models` 和结构化输出。去掉离线勾选，填写本机聊天地址、实际模型 ID 和版本。两侧共用绑定。每题每侧最多一次模型请求，10 题最多 20 次。实测成绩可能不同。
- 按钮不可用时，先保存源稿，再从清单打开项目。通用、调研、超级和记忆模板只创建源稿，需另配宿主。订单组模板需要模型。
- 如提示缺少复算器，源码用户先完成下方构建。独立版请完整解压并核对校验和。不要把其他版本的 Engine 混进来。
- 证据不足时，检查该批次的 `runtime.log`、登记文件和两侧原始响应。修复环境后新建批次，保留原记录。

<a id="source"></a>
## 从源码启动 · Source

　　Windows x64、Python 3.14、.NET 10 SDK，首次还原需要网络或本地依赖缓存。在仓库根目录执行以下 PowerShell 命令。最后一条可替换为 `.\.venv\Scripts\python -B tests/test_first_use.py`，自动验证新建到回退的流程。

```powershell
python -m venv .venv
.\.venv\Scripts\python -m pip install -r requirements-lock.txt
dotnet build ADEAP.slnx
dotnet run --project editor/src/ADEAPEditor.Desktop --no-build
```

## English

1. Extract the Windows x64 editor ZIP with Engine and Examples intact. Open ADEAPEditor.exe. Choose **Create my first agent** or **New**, then **Request triage → Create and open**. Keep the project folder and reopen its manifest to retain history.
2. In **Development evaluation**, leave offline keywords enabled. Choose v1, optionally enter a snapshot name and a change note, click **Evaluate draft**. The app prepares a candidate, runs it and opens **Results & history**. Expect 8/10 each. **Verify and compare outputs** shows the two misses, R04 and R08. Select **Failures only** to step through cases failed by either side.
3. Close evaluation. Under **Type parameters**, edit `parameters.choices` in the definition using the three choices in section 3. Use the choice table to edit IDs and criteria, reorder rows, or switch to JSON. Save and click **Evaluate draft** again. Expect 8/10 vs 10/10. Check the run pair. Changing the baseline affects new evaluations. Open **Saved candidates** to rerun an existing pair. **Publish** adds the snapshot locally. **Set as default** activates it. **Undo switch** restores v1. **Recheck batch** verifies old evidence independently in C# and Python.
   After edits, use **Evaluate draft**. Only override the warning to replay an older snapshot. The footer shows the selected run’s scores. Agreement between the two scorers does not mean all answers passed. Output comparisons count changed cases separately from text changes. Uncheck **Sync scrolling** to read each side independently.

   **Reading `rawVerified`** Each side has its own flag. `true` means Python and C# agree and every case has at least one check derived from raw test records or business artifacts. It does not imply that every check used raw evidence or that every answer passed. `false` means this coverage was not established. Offline keyword routing compares choices with expected answers, so even a perfect score normally has `false`. Check `state` and `agreed` for replay status and `cases` for verdicts. A missing flag provides no assurance.

4. Try your own domain. Use choices returns (refund,return), shipping (parcel,tracking) and other. In **Edit cases**, use **Start over**, confirm and enter your cases in the table. Add, copy or delete rows and select the expected ID from your saved draft. Alternatively, switch to **JSON** and replace the list with `[{"id":"A1","text":"refund please","expected":"returns"}]`. Check the live JSON count and any row warnings. Save and click **Evaluate draft**. Keywords separated by commas count once. A tie or no match selects the last choice. The provider sees no expected answers. Changed cases start a new comparison context.

   Different sets of choice IDs trigger a candidate-only run. The template is skipped and has no score or usage. Fix any expected IDs missing from the candidate first. In **Results & history**, choose **Publish as baseline**. Leave the default unchanged. After editing your rules, confirm the published baseline and click **Evaluate draft**. Compare both sides when the IDs match and still mean the same thing.
5. This measures deterministic rules only. To try a real model, uncheck offline mode and bind a local chat endpoint that supports structured output. Raw evidence stays local. Only project templates marked runnable have evaluation bindings. [See support](../reference/support.md).
