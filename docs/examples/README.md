# Example map · 示例导航

[Create and run a new decision project](../getting-started/README.md) before exploring the prebuilt files. 新建需求分流项目可直接修改分类依据和测试集。

Start with the [offline editor lab](../../examples/offline/README.md) to compare four synthetic records without a model.

Open a manifest with **Open Agent**. Use **Open JSON** for a single definition or a record. All paths below belong to this checkout.

| Try | Open | Check |
|---|---|---|
| One decision | [Decision draft](../spec/examples/core/operational-assurance/roles/decision.definition.json) | One model round, allowed choices |
| Single worker | [Solo](../spec/examples/core/agents/solo/agent.manifest.json) | Source identity and snapshot |
| Group policy | [Unity team](../spec/examples/core/agents/unity-team/agent.manifest.json) | Compare v1 and v2, inspect v3 separately |
| Scheduling | [Coordinator](../spec/examples/core/coordination/workflow/coordinator/agent.manifest.json) · [scenario vectors](../spec/examples/core/coordination/vectors.json) | Scoped dispatch and interruption |
| Memory | [MemoryAgent](../spec/examples/core/agents/memory-organizer/agent.manifest.json) | Materials, proposals and authorization |
| Evaluation | [Paired cases](../spec/examples/core/paired/) · [independent comparison](../../evaluation/independent/README.md) | Quality, resource use and unknowns |
| Order fulfillment | [Team](../../examples/fulfillment/agent.definition.json) · [Tools](../../examples/fulfillment/tools.py) · [Run it](../tutorials/runner.md) | Check inventory, write two records, review, score |
| Development run | [Unity project](../../examples/unity-cooldown/README.md) · [settings](../../runtime/python/independent.json) | A single public check and separate independent tests |

　　示例目录中的组快照 v1 和 v2 用于观察配置变化。运行器的 `deny` 和 `allow` 则从同一组快照派生，仅改变返工上限。不要将两组对比混为一谈。

[Offline controls](../../evaluation/window/README.md) are synthetic. [Archived fixtures](../../archive/README.md) provide historical context. Neither constitutes a new service benchmark.
