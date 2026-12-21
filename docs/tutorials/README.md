# Specialize, delegate and measure · 定义、分工与评测

[Start with your own decision project](../getting-started/README.md). The standalone definitions below illustrate the protocol without the local execution profile.

[Run an order fulfillment team](runner.md) with local tools, explicit permissions, checkpoints and offline scoring.

## 1. Choose a precise task

Start with [a complete decision definition](../spec/examples/core/operational-assurance/roles/decision.definition.json). A worker that decides whether to resume a run needs a closed set of choices and a rule for incomplete evidence. This fragment belongs under `parameters`.

```json
{
  "question": "Can regression testing resume?",
  "choices": [
    {"id": "resume", "criteria": "A matching independent check confirms recovery."},
    {"id": "hold", "criteria": "Recovery failed or was not verified."}
  ],
  "onInsufficientInput": "ask"
}
```

　　分流任务只选一次，用 `decision`。需要调查并整理来源时看 `research-report`。开发人员用 `general` 描述职责、输入输出及工具。给工具声明读写范围后，宿主仍须独立核准。整理记忆和跨任务协调另有专门类型。

Test a matching receipt, a receipt for a different artifact and a missing receipt. Check the returned choice or request for clarification against your criteria. A valid JSON response alone cannot prove a good decision.

## 2. Define a development team

Copy the entire [core directory](../spec/examples/core/) into a private working folder. Open the copied [team definition](../spec/examples/core/agents/unity-team/agent.definition.json). Keep each person's responsibilities in their definition. Use member links for assignment and scope. A developer position looks like this.

```json
{
  "memberId": "developer",
  "agent": {
    "agentId": "urn:example:agent:developer",
    "uri": "../developer/agent.definition.json"
  },
  "writeScope": ["Assets/"]
}
```

For a new team, assign a fresh `groupId` and matching manifest target. Preserve the member URI base. Do not reuse the previous team's snapshot links for the new identity. Have the publisher validate and pin approved snapshots before activation. The editor can publish a candidate for the existing Unity team. Creating a new group identity requires a host binding of its own.

　　练习时先修改开发人员职责，再把组策略里的 `policy.execution.maxReworkRounds` 从 2 改成 0。对比当前改动和已发布的快照。`on_demand` 允许按任务选人。计划收窄到具体可写文件后，开发人员仍不能写整个 Assets。只有获准提交者满足复核和公开检查后，宿主才能提交。独立验收另算。

## 3. Measure a change

[Run the complete Unity editor comparison](development.md) with saved drafts and an earlier result.

1. Fix the task inputs, starting files, model settings, permissions, budget and independent tests before the run. Keep a registration digest separately. Compare one policy change at a time.
2. Try `python -B evaluation/window/regress.py` after setup. Inspect an altered case next to the original. These are synthetic controls. For live work use the [trusted Unity setup](../../runtime/python/README.md).
3. For each side collect delivery, artifacts, actual test evidence, requests, tool calls, input and output tokens and elapsed time. A price estimate requires a stated rate and date. Use a bill for actual costs.
4. Run the independent verifiers. Distinguish a failed check from a missing receipt and from a job that never started. Record disagreements and denominators. A valid submission still needs independent business acceptance.
5. To claim an advantage, preregister a strong baseline, independent held-out cases and quality and resource thresholds under [chapter 5](../spec/protocol.md). One development comparison cannot establish superiority.

　　判断返工是否值得，先看两侧交付物是否独立过检，再看额外用了多少时间和请求。把失败、未启动、缺证分别列出。两个复算器同意，表示对现有材料的判定一致，不能证明材料来自可信的真实运行。
