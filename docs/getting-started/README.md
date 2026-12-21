# Create your first Agent · 五分钟创建一个 Agent

With Python 3.14 and .NET 10 SDK installed on Windows, start at the repository root. Allow extra time the first time packages download. The following script makes a standalone **draft** in an ignored directory. It stops if the file already exists. No credentials, Unity project or agent execution are involved.

　　这个练习复制一份决策型 Agent，保留原有输入输出契约，把问题改成是否恢复回归。首次还原依赖需要网络。请在仓库根目录用 PowerShell 依次执行。

```powershell
python -m venv .venv
.\.venv\Scripts\python -m pip install -r requirements-lock.txt
dotnet build ADEAP.slnx
@'
import json
from pathlib import Path
from jsonschema import Draft202012Validator

base = Path("docs/spec")
template = base / "examples/core/operational-assurance/roles/decision.definition.json"
draft = json.loads(template.read_bytes())
draft["agentId"] = "urn:local:agent:resume-review"
draft["name"] = "Resume review"
draft["parameters"]["question"] = "Has the independent recovery check passed?"
schema = json.loads((base / "schemas/protocol.schema.json").read_bytes())
Draft202012Validator(schema).validate(draft)
path = Path("runs/first/agent.definition.json")
path.parent.mkdir(parents=True, exist_ok=True)
with path.open("x", encoding="utf-8") as out:
    json.dump(draft, out, ensure_ascii=False, indent=2)
print("Valid draft:", path)
'@ | .\.venv\Scripts\python -B -
dotnet run --project editor/src/ADEAPEditor.Desktop --no-build
```

1. Choose **Open JSON** and open `runs/first/agent.definition.json`. Find `parameters.choices`. The allowed choice IDs are `resume` and `hold`.
2. Change `maxModelRounds` from 1 to 2. The decision template allows one round. Restore 1 and save. Inspect the changed file in the editor.
3. Use **Open Agent** with [the Unity manifest](../spec/examples/core/agents/unity-team/agent.manifest.json) to see a complete package. Copy the entire [core example](../spec/examples/core/) before editing linked files.

　　打开 JSON 后把 `maxModelRounds` 设为 2，观察字段报错，再改回 1。保存只改源稿。用「打开 Agent」查看完整开发组。要练习修改关联文件，请先复制整个 core 目录。

A Schema pass checks document structure. Publication also needs identity checks, host bindings and a new immutable snapshot. The [fulfillment and Unity team workflow](../tutorials/development.md) can prepare candidates from saved group and member drafts. [Learn how the files fit](../concepts/README.md) or [try offline scoring](../../README.md#try-independent-scoring).
