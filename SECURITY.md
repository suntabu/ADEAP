# Security policy · 安全边界

We review reports against the current ADEAP 0.7 preview and the tools in this source tree. Archived examples and earlier revisions have no maintenance promise. Please report privately through **Security → Report a vulnerability** on the official repository when enabled. Before a public channel exists, contact the maintainer privately through the channel that provided the checkout. If neither is available, ask publicly for a private contact without disclosing details. Include the revision, OS and a minimal synthetic case. Never attach keys, original runs or private source.

Before enabling public downloads, confirm a working private reporting channel and name it here. Do not submit private reports, diagnostic directories or tokens to public issues. The [distribution guide](docs/distribution.md) explains local package verification. The Windows preview is unsigned.

## Choose how much to trust

| Operation | What runs | Trust required |
|---|---|---|
| `python -I -B runtime/python/view.py runs/demo/allow/outcomes.json` | Local standard-library reader, no scoring | Unverified counts from one small file |
| `python -B runtime/python/compare.py $run $lock --summary-only` | Current checkout's Python verifier and locally built Replay.dll | Trusted checkout and interpreter, separately retained lock digest, static evidence copy |
| Add `--trust-frozen-code` | Historical Python and .NET programs in the package | Explicit review of the entire package and a disposable, isolated environment |
| Freeze and execute a run | Selected local tools, model provider and generated Unity code | Reviewed inputs, trusted host resources and restricted execution account |

A hash proves equality to specific bytes. It cannot establish the identity of the registrar or the truth of a recorded event. A hash supplied alongside a download is insufficient. Keep the digest separately at registration. A newer verifier may reach a different decision. Record its revision. Raw reports may contain prompts, replies, tool arguments, source, paths and provider identifiers. Share only reviewed counts. Even counts can be sensitive.

## Host responsibilities

- Treat imported definitions, prompts, tool outputs and paths as untrusted data. Open an isolated copy. Inspect every linked file and binding before execution. A tool declaration grants no filesystem, network or model access. The host decides what is callable and enforces the actual write scope.
- The portable runner executes each explicit `--plugin` with full Python process privileges during prepare and run. Review the plugin and its dependencies first. Only use trusted test suites, providers and local endpoints. Treat initial files, model messages and raw tool evidence as sensitive. Keep the lock, checkpoint and final seal digests separately. Offline `score` loads no plugins.
- Use an isolated work directory and a low-privilege account without production credentials. No links, concurrent writers or shared project trees. Parsing arbitrary files can consume resources. Use a disposable, network-restricted environment for external evidence. The path checks and Unity source guard do not provide OS sandboxing.
- Only the provider process needs `ADEAP_GLM_API_KEY`. Supply it temporarily via a secret manager. Local verifier and Unity child processes receive a limited environment. They can still access files readable by their OS user. Never evaluate downloaded `engine.py`, project scripts or DLLs under your normal account.
- Limit provider spending and network access. Treat failed or interrupted writes as potentially effective until checked. Keep `runs/` private, retain evidence only as long as authorized, and rotate any exposed secret.
- CI uses read-only repository permissions. Do not expose deployment credentials or model keys to pull requests. Check [source release instructions](docs/reference/publication.md) before publishing any material.

## 中文摘要

　　当前维护范围为 0.7 预览版。发现安全问题请通过仓库私密漏洞报告或原分发渠道私信维护者。没有私密入口时，公开询问联系方式即可。请勿公开漏洞细节、密钥、原始请求或运行包。

　　第三方 Agent 定义只能表达意图。宿主必须逐项核准工具、模型、路径与预算。查看计数用 `view.py`，复算用可信工作区的 `compare.py` 和独立保存的登记摘要。历史回放开关会执行包内代码。对外部材料请使用隔离、限权的临时环境。只分享经审核的摘要。
