# ADEAP

[中文](README.zh-CN.md) · [Protocol 0.7](docs/spec/protocol.md) · [Quick start](docs/getting-started/README.md) · [Examples](docs/examples/README.md) · [Security](SECURITY.md)

**Agent Definition, Execution and Acceptance Protocol** makes an agent's responsibilities, tools and acceptance criteria inspectable as JSON. Which policy ran? Did the change actually pass its tests? What did it cost? ADEAP links a snapshot to work products and evidence so separate implementations can check the answers.

[Run order fulfillment with the portable CLI](docs/tutorials/runner.md) using a local model, a tool plugin and two test cases. No Unity installation is required.

[Evaluate a saved fulfillment or Unity team draft](docs/tutorials/development.md) using two local runs and a previous result.

**Standalone preview.** The specification is broader than the reference runner. Start with the offline examples on Windows. You need no model account or Unity installation for them.

## Start offline

With the Windows x64 preview ZIP, extract all files and open **ADEAPEditor.exe**. Keep both Engine and Examples beside the executable. No Python installation, SDK, model account or Unity is required. [Explore four synthetic records](examples/offline/README.md), inspect their evidence and change a temporary copy. The ZIP includes independent Python and C# verifiers. Open **Development projects** to prepare, publish, switch and roll back snapshots locally. Live comparison requires a loopback model service. [Full-stack and Unity production teams](examples/teams.md) accept a custom brief. Only the Unity cooldown regression needs a licensed Unity Editor and PowerShell 7.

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

Install Python 3.14, then use a disposable environment. The first restore requires network access or a package cache.

```powershell
python -m venv .venv
.\.venv\Scripts\python -m pip install -r requirements-lock.txt
.\.venv\Scripts\python -B evaluation/window/regress.py
```

The 11 offline controls exercise pass, failure and missing evidence. To check the full distribution, use `.\.venv\Scripts\python -B verify.py --checkout` with Git installed. These tests do not measure a live model's ability.

## What works today

| Capability | Specification | Editor | Python runner | Offline checks |
|---|---|---|---|---|
| Agent, group and snapshot | Defined | Edit drafts, inspect snapshots | Bind drafts and snapshots | Structure, references, digests |
| Draft to new snapshot | Defined | Registered team candidate and diff | Bind both sides | Draft and pin controls |
| Local publication | Defined | Publish, switch and roll back team snapshots | Plan with the current manifest | Conflict and recovery controls |
| Development comparison | Host workflow | Run, recheck, compare history | Order fulfillment and Unity | Independent Python and C# replay for tasks and coordination |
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
