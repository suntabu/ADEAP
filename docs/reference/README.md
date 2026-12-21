# Integrating ADEAP · 应用接入

## Host checklist

1. Resolve [manifest](../spec/examples/core/agents/unity-team/agent.manifest.json) and source URI inside a trusted package root. Validate against the [Schema](../spec/schemas/protocol.schema.json). Compare target kind and ID, then check each immutable reference and the supported revision.
2. Separate discovery from execution. Resolve model, renderer, templates, checker and tool bindings from the host's trusted registry. Report missing bindings before execution. Pin effective configuration and member snapshots.
3. Apply the host's permissions to the proposed task. Restrict assignments, individual write scopes, deadline and shared budget. Enforce the remaining budget at dispatch and preserve final checks.
4. Capture actual observations and submissions. Pass results and required evidence to an independent evaluator. Preserve failed and unknown trials. Expose the exact snapshot, evaluated checks and limitations.

　　应用可以只接入定义校验和已有快照读取。要声明支持执行或正式验收，还需要自行实现相应宿主能力。当前仓库没有稳定的跨应用 SDK。[支持范围](support.md)列出了可直接复用的部分。

## Add a tool or model

Start with [the portable runner](../tutorials/runner.md). Add your implementations through [the registry](../../runtime/python/core/registry.py) and pass a reviewed module with `--plugin`. See [the complete order tools](../../examples/fulfillment/tools.py).

For the separate Unity development experiment, follow [the local profile](../../runtime/python/independent.json). An existing tool binding looks like this.

```json
{
  "urn:example:tool:edit-project": {
    "resourceId": "local-project-editor",
    "modelName": "edit_project",
    "version": "1",
    "operation": "replace"
  }
}
```

The tool ID identifies the contract. The resource ID selects an approved implementation. The model sees the negotiated name. Keep argument and result validation in the host. Recheck paths after resolution and record the effective artifact digest. In that experiment, a new operation requires an adapter in [resources.py](../../runtime/python/adapters/unity/resources.py) and corresponding replay tests. The sample host permits only its reviewed fixture.

　　新增模型时，参考[消息适配](../../runtime/python/glm_messages.py)和[绑定过程](../../runtime/python/adapters/unity/freeze.py)。明确允许的端点、鉴权方式、工具调用、结构化输出和计量单位。密钥留在环境中。记录实际参数和计量数据，验证原始结果与转换后回执一致。仅修改模型名称无法增加新的供应商协议。

## Related projects

| Project | Primary focus | How to combine it with ADEAP |
|---|---|---|
| [MCP](https://modelcontextprotocol.io/docs/learn/architecture) | Expose tools, resources and prompts | Resolve an approved MCP tool to a local capability binding |
| [A2A](https://a2a-protocol.org/latest/specification/) | Messaging and tasks between agents | An external host adapter can translate a task and retain its local evidence |
| [Microsoft Agent Framework](https://learn.microsoft.com/en-us/agent-framework/overview/) | Agent and workflow development | A host could implement the required permissions and reporting in that framework |
| [Open Agent Spec](https://github.com/oracle/agent-spec) | Portable definitions of agents and workflows | Compare semantics field by field before attempting conversion |

　　这些是可选的集成方向。ADEAP 关注定义、实际生效的配置和可核验的结果。仓库没有提供以上四种现成桥接器，也不声称直接兼容。
