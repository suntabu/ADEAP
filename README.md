# ADEAP

[中文](README.zh-CN.md) · [Protocol 0.7](docs/spec/protocol.md) · [Quick start](docs/getting-started/README.md) · [Examples](docs/examples/README.md) · [Security](SECURITY.md)

**Agent Definition, Execution and Acceptance Protocol** makes an agent's responsibilities, tools and acceptance criteria inspectable as JSON. Which policy ran? Did the change actually pass its tests? What did it cost? ADEAP links a snapshot to work products and evidence so separate implementations can check the answers.

## Create and evaluate your own agent

**[Choose a download and verify it](docs/distribution.md)** · Windows x64 developer preview. On the repository page, look for **Releases → v0.1.0-preview.10 → Assets**. If there is no published release yet, [build from source](docs/getting-started/README.md#source). The two optional data ZIPs contain no executable.

**Using only the ZIP?** The standalone release README works offline. After extraction, open `START-HERE.txt` or `docs/getting-started/README.md` in the extracted folder. The repository links below are for source users.

1. Extract **ADEAP-Editor-win-x64-0.1.0-preview.10.zip** on Windows x64 and open **ADEAPEditor.exe**. Keep Engine and Examples beside it. No SDK, Python, account or model required.
2. Click **Create my first agent → Request triage → Create and open**. In **Development evaluation**, click **Evaluate draft** with offline mode enabled. Each scores **8/10**.
3. Add two keywords to the draft, save and evaluate the same cases again. Compare **8/10 → 10/10**, inspect both answers and replace the cases in the table or JSON view. These are deterministic rule checks, not live model benchmarks.

**[Follow the five-minute guide](docs/getting-started/README.md#english)** · [Start from source](docs/getting-started/README.md#source) · [What can I run?](docs/reference/support.md)

## Explore other projects

[Replay four synthetic order records](examples/offline/README.md) in C# and Python. Remove evidence from a disposable copy and see why a score cannot be confirmed.

[Use a local model with a team](docs/tutorials/development.md) or [register a business plugin](docs/tutorials/runner.md). The [full-stack and game teams](examples/teams.md) generate proposals. Only the Unity cooldown regression requires Unity and PowerShell 7.

![Offline verification of an order](docs/media/offline-demo.png)

## See what changed

With the .NET 10 SDK installed, run these commands from the repository root in PowerShell.

```powershell
dotnet build ADEAP.slnx
$agent = (Resolve-Path docs/spec/examples/core/agents/unity-team/agent.manifest.json).Path
dotnet run --project editor/src/ADEAPEditor.Desktop --no-build -- $agent
```

Open **Compare snapshots**, select v1 and v2, then inspect the effective configuration. The team gained a review rule, a limit of two rework rounds and a reserve for final checks. Switching snapshots in this view leaves the default unchanged.

![The desktop editor highlights the new review and rework policy in a Unity team snapshot](docs/media/snapshot-diff.png)

## Try independent scoring

Install Python 3.14 and the .NET 10 SDK, then use a disposable environment. The first restore requires network access or a package cache.

```powershell
python -m venv .venv
.\.venv\Scripts\python -m pip install -r requirements-lock.txt
dotnet build ADEAP.slnx
.\.venv\Scripts\python -B evaluation/window/regress.py
```

The 11 offline controls exercise pass, failure and missing evidence. To check the full distribution, use `.\.venv\Scripts\python -B verify.py --checkout` with Git installed. These tests do not measure a live model's ability.

## What works today

| Capability | Specification | Editor | Python runner | Offline checks |
|---|---|---|---|---|
| Agent, group and snapshot | Defined | Edit drafts, inspect snapshots | Bind drafts and snapshots | Structure, references, digests |
| Draft to new snapshot | Defined | Decision or registered team candidate and diff | Bind both sides | Draft and pin controls |
| Local publication | Defined | Publish, switch and roll back local snapshots | Plan with the current manifest | Conflict and recovery controls |
| Development comparison | Host workflow | Run, recheck, compare history | Triage, orders, full stack and Unity | Independent Python and C# replay for tasks and coordination |
| Delegation, tools and rework | Defined | Inspect plan and policy | Scoped parallel batches, multiple outputs, bounded retries | Evidence and limits |
| Super-agent and recovery | Defined | View records | Bounded routing, separate task CLI resumes between batches | Scenario controls |
| MemoryAgent | Defined | Edit definition | Unavailable | Selected rules |
| Formal paired acceptance | Defined | Browse artifacts | Development comparisons only | Independent checks |

[Component versions and full support matrix](docs/reference/support.md) · [Live Unity guide](runtime/python/README.md). Running trusted live examples can write files, send data to a provider and incur costs. Review [trust boundaries](SECURITY.md) first.

## Find your next step

- [Create an agent](docs/getting-started/README.md) · [Follow the JSON links](docs/concepts/README.md) · [Design a specialist or a team](docs/tutorials/README.md)
- [Assess results](docs/tutorials/README.md#3-measure-a-change) · [Integrate a host and extend bindings](docs/reference/README.md) · [Understand Super-agent](docs/architecture/README.md)
- [Specification](docs/spec/protocol.md) · [Schema](docs/spec/schemas/README.md) · [Editor](editor/README.md) · [Evaluators](evaluation/independent/README.md) · [Historical material](archive/README.md)

The normative text and several guides are in Chinese. Contributions in either language are welcome. [Contributing](CONTRIBUTING.md) · [Changelog](CHANGELOG.md) · [Roadmap](ROADMAP.md) · [Apache-2.0](LICENSE) · [Third-party notices](THIRD-PARTY-NOTICES.md).
