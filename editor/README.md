# ADEAP 配置编辑器

独立桌面工具，用于浏览和编辑 ADEAP 0.7 的 Agent 与组。应用随程序内置 Schema，可在本机读取整套关联配置。

　　Windows x64 独立版解压后直接启动 `ADEAPEditor.exe`。首页提供[订单和 Unity 示例、四份模拟记录与环境检测](../examples/offline/README.md)。随包 Python 与 C# 复算器分别读取封存材料。运行 `ADEAPEditor.exe --check-offline` 可执行无窗口自检，退出码 0 表示示例快照与预期复算结果通过检查。若证据被修改，请重新解压原包。

　　在 Windows 上从仓库根目录运行 `python -B tools/package_editor.py`，生成 `artifacts/ADEAP-Editor-win-x64.zip` 和对应的 `.sha256`。制作包需要 .NET 10 SDK 和 Python 3.14。脚本使用独立构建目录，按[SHA-256 清单](../tools/portable-runtime.lock.json)下载并校验嵌入式 CPython 与依赖，缓存位于 `runs/portable-cache`。打包后在受限 PATH 的解压副本执行示例、双语言复算、四组候选发布、切换与回退，并验证篡改时会停止。桌面程序未签名。

　　独立版和源码版共用[开发集评测](../docs/tutorials/development.md)，支持订单履约、Unity 冷却回归、全栈开发和 Unity 全流程。可生成候选、查看成员差异、运行本机模型与对应业务检查、用 Python 和 C# 逐题独立复算并比较历史批次。通过同一窗口发布候选、切换默认快照或回退。仅源码版需要自行构建并安装 Python 依赖。独立版的 Engine 文件只供宿主使用，编辑时从首页打开工作副本。

仅浏览或编辑时，在本目录使用 .NET 10 SDK 构建并启动。

```powershell
dotnet build ADEAPEditor.slnx
dotnet run --project src/ADEAPEditor.Desktop
```

通过「打开 Agent」选择 `agent.manifest.json`。左侧列出源定义、组成员、快照和模板等文件。可以直接编辑组及它所引用的成员源定义。打开单独对象时可以用「打开 JSON」。尝试编辑前可将 `../docs/spec/examples/core` 复制到任意工作目录。

```powershell
dotnet run --project src/ADEAPEditor.Desktop -- (Resolve-Path ../docs/spec/examples/core/agents/solo/agent.manifest.json).Path
dotnet run --project src/ADEAPEditor.Desktop -- (Resolve-Path ../examples/fulfillment/agent.manifest.json).Path
dotnet run --project src/ADEAPEditor.Desktop -- (Resolve-Path ../docs/spec/examples/core/agents/unity-team/agent.manifest.json).Path
dotnet run --project src/ADEAPEditor.Desktop -- (Resolve-Path ../docs/spec/examples/core/agents/unity-coordinator/agent.manifest.json).Path
```

每份快照对应左侧的一份只读 JSON，例如「当前快照 v2」和「历史快照 v1」。附带的源文件副本显示为「源稿存档」。可在「生效参数预览」切换快照，查看保存的模型、工具绑定、轮次或成员设置。「提示词材料」显示该快照引用的模板和渲染规则。检查使用本地文件和 JCS 摘要，缺文件、身份或摘要不一致等问题会标在对应的引用上。

打开 Unity 开发组后，可在「组成员」下编辑 Unity 项目协调器，或查看它在组快照 v3 中锁定的 v2 快照。协调器的执行方绑定为所属组，业务任务仍由组长、开发人员和测试人员按计划执行。

先在左侧选择文件，再在旁边的「协议模块」列选择模型、提示词、成员或策略。右侧顶部说明所选文件在协议里的作用。「JSON 源编辑」提供行号、语法高亮和模块色带，选模块即跳到对应字段。使用 `Ctrl+F` 搜索当前文档，勾选「整套 Agent」可跨关联文件查找。`F3` 和 `Shift+F3` 跳到下一项或上一项。

「模块编辑」沿用同一列模块选择，右侧用表单编辑字段。对象和数组使用对应的 JSON 片段。「应用到草稿」把这些改动映射回源文本，「保存草稿」也会应用表单改动并写入磁盘。

工具栏的「最近打开」保留最近 20 个成功打开的入口，重启后可以直接选择。搜索框左侧的前进和后退可以回到当前会话里访问过的文件、模块和引用位置，也可用 `Alt+←` 和 `Alt+→`。

已加载文件的 ADEAP 引用和内嵌 Schema 的本地 `$ref` 会在 JSON 中加下划线。可编辑源码用 `Ctrl+点击`，只读 JSON 可直接点击。「引用跳转」菜单和模块表单也能打开引用，定位到目标文件或定义字段。切换文件前请先保存或处理未保存的草稿。

「JSON 关系图」显示当前 Agent 或组实际加载的文件引用。点击节点打开文件，点击箭头跳到发起引用的 JSON 字段。错误引用会在图中标出。

通过「打开 JSON」可浏览 `../docs/spec/examples/core/coordination/records/unity-team-v3-overlap.json`。记录和关联文件以只读方式打开，关系图中可跳到所属组快照、进展记录和任务计划。编辑器核验进展产物的原始字节摘要。协调行为的验收判定由独立复算器负责。

「运作流程」从包内 `tasks/` 读取与所选快照匹配的任务计划。计划图标明所用快照，展示委派、复核、检查和返工。点击带下划线的委派节点可定位到任务计划的对应条目，复核和返工节点可定位到快照的对应字段。用「后退」返回查看原计划。「实际记录」可查看对应任务结果引用的运行记录及回执。Unity 组 v2 和 v3 各有修复冷却和新增充能两份计划，实际记录显示「暂无运行记录」。

工具栏的「对比」提供两个入口，使用同一个双栏窗口。选「对比当前改动」时，左侧显示打开或上次保存时的原文，右侧显示内存草稿。出现保存冲突时，左侧切换为检测到的磁盘内容。选「对比快照」可挑选当前 Agent 或组的两份快照，默认查看生效配置，也能切到完整 JSON。打开 Unity 组时默认比较 v2 和 v3，可切到 v1 查看历史变更。窗口内用「上一处改动」和「下一处改动」逐项查看差异。

选中诊断即可跳到源文件的行列。发生外部保存冲突时，可以查看磁盘版本并保留当前草稿。入口通过目标类型和 ID 找到可编辑定义。身份可确认时，带 Schema 错误的草稿仍可在原入口修复，引用会标出错误。读取快照时会核对成员或执行方的目标身份和快照摘要。左栏浏览快照不会改变默认值。Unity 组的本地发布与切换需要在「开发集评测」窗口中单独确认。

```powershell
dotnet test ADEAPEditor.slnx
```

如需在未安装 .NET 的 Windows x64 机器上使用，可生成自包含版本。发布后请保留 `publish` 目录中的全部文件，通过 `ADEAPEditor.Desktop.exe` 启动。

```powershell
dotnet publish src/ADEAPEditor.Desktop --configuration Release --runtime win-x64 --self-contained true
```

编辑器直接嵌入仓库的 [Schema](../docs/spec/schemas/protocol.schema.json) 和 [规范修订](../docs/spec/examples/core/spec-revision.2026-12-24.2.json)。测试与编辑器使用同一套 [示例](../docs/spec/examples/core/README.md)。打开包时核对入口的 `spec`，修订不符的快照无法通过核验。

也可打开[记忆整理 Agent](../docs/spec/examples/core/agents/memory-organizer/agent.manifest.json) 或[全局助理](../docs/spec/examples/core/coordination/workflow/coordinator/agent.manifest.json)。

```powershell
dotnet test ADEAPEditor.slnx
```
