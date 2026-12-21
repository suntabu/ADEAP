# ADEAP

[English](README.md) · [五分钟上手](docs/getting-started/README.md) · [核心概念](docs/concepts/README.md) · [开发组教程](docs/tutorials/README.md) · [示例导航](docs/examples/README.md) · [安全说明](SECURITY.md)

**Agent Definition, Execution and Acceptance Protocol · Agent 定义、运行与验收协议**

　　用 JSON 定义 Agent 和组，生成可核对的快照，并根据产物与回执独立判断任务有没有完成。本仓库包含 ADEAP 0.7 规范、Avalonia 编辑器、Python 参考运行器，以及 Python 和 C# 评测工具。

　　[从源稿到开发集评测](docs/tutorials/development.md)介绍如何在编辑器内为[订单履约组](examples/fulfillment/agent.manifest.json)和 Unity 开发组生成候选，执行评测并对比历史结果。

　　[用同一套运行器接入新业务](docs/tutorials/runner.md)用订单履约组演示如何绑定工具、执行任务和离线评分。无需安装 Unity。

## 离线体验

　　将 Windows x64 独立版 ZIP 完整解压，双击 **ADEAPEditor.exe**。保留同目录下的 Engine 和 Examples。离线使用无需安装 Python、.NET SDK、Unity 或模型。查看[四份合成记录](examples/offline/README.md)，试着修改交付副本并重新核验。独立版支持双语言复算、候选发布、切换默认快照和回退。启动本机模型后，可运行订单履约、Unity 冷却回归，或为[全栈开发与 Unity 全流程组](examples/teams.md)填写自定义需求。

![订单履约离线体验](docs/media/offline-demo.zh-CN.png)

## 1. 先打开一个开发组

　　在仓库根目录执行下列 PowerShell 命令。只用编辑器需安装 .NET 10 SDK。首次构建会还原 NuGet 依赖。

```powershell
dotnet build ADEAP.slnx
$agent = (Resolve-Path docs/spec/examples/core/agents/unity-team/agent.manifest.json).Path
dotnet run --project editor/src/ADEAPEditor.Desktop --no-build -- $agent
```

　　先看组成员和快照，再对比两份快照的生效配置。也可以打开 [单 Agent](docs/spec/examples/core/agents/solo/agent.manifest.json)、[全局助理](docs/spec/examples/core/coordination/workflow/coordinator/agent.manifest.json) 或 [MemoryAgent](docs/spec/examples/core/agents/memory-organizer/agent.manifest.json)。练习编辑时建议复制整个 `docs/spec/examples/core`，保留相对引用。编辑器中的保存操作会修改源稿。查看快照、运行任务和生成评测报告是分开的操作。

　　下图是开发组快照 v1 与 v2 的生效配置对比。右侧新增了复核条件、两轮返工上限，以及为最终检查和提交保留的预算。

![Unity 组快照差异](docs/media/snapshot-diff.png)

## 2. 离线验证

　　推荐使用 Windows、Python 3.14 和 .NET 10 SDK。在 PowerShell 中运行以下命令。首次安装依赖需要网络或本地软件包缓存。

```powershell
python -m venv .venv
.\.venv\Scripts\python -m pip install -r requirements-lock.txt
.\.venv\Scripts\python -B verify.py
```

　　验证会构建解决方案、测试编辑器、检查协议引用和用例、比对两种语言的判定，并在临时目录用占位文件验证两种模型配置的快照生成。不会读取模型密钥、访问模型服务或启动 Unity。加 `--checkout` 可额外检查 Git 的两种行尾设置。

　　想先看一个具体例子，可以在构建并安装依赖后单独执行 `python -B evaluation/window/regress.py`。11 个离线对照展示通过、失败和证据不足。它们使用脱敏的合成样本，不计入模型成绩。

## 3. 仓库导航

| 目录 | 用途 |
|---|---|
| [协议正文](docs/spec/protocol.md) · [Schema](docs/spec/schemas/README.md) | 修订 2026-12-20.1。正文、Schema 和修订记录由本仓库统一维护 |
| [协议示例](docs/spec/examples/core/README.md) | Agent、组、快照、任务、记忆、协调、运行保障及配对验收 |
| [编辑器](editor/README.md) | 独立的桌面应用和测试工程，直接嵌入协议目录的 Schema |
| [运行器](runtime/python/README.md) | 从 manifest 和绑定配置生成快照、派发任务，保存模型请求和工具回执 |
| [Unity 冷却案例](examples/unity-cooldown/README.md) | 起始缺陷源码、项目、受限写入和 EditMode 启动脚本 |
| [跨语言评测](evaluation/independent/README.md) · [窗口回归](evaluation/window/README.md) | 独立检查规则、登记资格和离线反例 |
| [一致性检查](tests/fixtures/) | 正文示例、引用、路径、复核返工、协调及检出验证 |
| [历史规范](docs/spec/archive/README.md) · [历史工具](archive/README.md) | 旧修订的定义、原有标识和对应评测脚本 |

## 4. 运行真实模型

　　按[运行说明](runtime/python/README.md)设置 Unity 和模型资源。默认推荐从无人工修复提示的独立诊断配置开始。实跑需要本机外部软件或模型服务，可能产生费用。仅运行自己审核和信任的代码。运行输出放在 `runs/`，不要分享带有密钥、机器路径、私有源码或个人信息的原始记录。

　　通用命令行支持独立任务、并行分工和多产物。独立的 Unity＋行程协调实验保留单产物、串行委派和有限返工。协议中的全部能力不一定都由这个运行器实现。历史实跑观察和合成回归不能作为新模型或新配置的验收结果。

## 5. 目前能做什么

| 能力 | 协议 | 编辑器 | 参考运行器 | 离线验证 |
|---|---|---|---|---|
| Agent / 组定义 | 有 | JSON、表单、导航 | 单 Agent、组 | 结构与引用 |
| 读取快照 | 有 | 预览、差异 | 已有快照绑定 | 摘要与身份 |
| 源稿生成新快照 | 有 | 已登记组的候选和差异 | 绑定草稿与快照 | 源稿与引用 |
| 发布、切换与回退 | 有 | 已登记组本地发布 | 按默认快照准备计划 | 并发、回退及历史复算 |
| 开发集评测 | 宿主流程 | 执行、复算、历史对比 | 订单履约、Unity 和行程 | 通用任务和协调实验均支持 Python 与 C# 独立复算 |
| 工具与模型绑定 | 有 | 查看 | 显式注册插件 | 示例规则 |
| 委派与提交 | 有 | 计划与记录 | 依赖分批、并行、多产物 | 有 |
| 复核与返工 | 有 | 查看策略 | 有限轮次 | 有 |
| 多组动态调度 | 有 | 查阅定义 | 无 | 部分 |
| Super-agent | 有 | 查阅定义和记录 | 有限窗口 | 指定协调案例 |
| MemoryAgent | 有 | 编辑定义 | 无 | 部分 |
| 持久恢复 | 有 | 阅读记录 | 通用入口支持批次边界续跑 | 指定反例 |
| 正式配对验收 | 有 | 浏览制品 | 仅开发集 | 资格和统计复算 |

　　Windows 是当前验证平台。测试使用 .NET 10 SDK 和 CPython 3.14。Linux 和 macOS 暂无完整验证。离线验证表示对应规则有测试，不能用来证明真实模型、长期运行或第三方宿主已经达标。

　　详见[各组件版本](docs/reference/support.md)、[应用接入与工具扩展](docs/reference/README.md)、[Super-agent 架构](docs/architecture/README.md)。发布之前请查看[源码包制作与隐私检查](docs/reference/publication.md)。

[参与贡献](CONTRIBUTING.md) · [更新记录](CHANGELOG.md) · [路线图](ROADMAP.md) · [Apache-2.0](LICENSE) · [第三方许可](THIRD-PARTY-NOTICES.md)
