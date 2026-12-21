"""Host-owned delivery notebooks. Never write model-supplied paths or execute generated content."""

from pathlib import Path
import json


def register(host):
    rules = Path(__file__).with_name("delivery.json")
    host.dependency("delivery.json", rules)
    teams = json.loads(rules.read_bytes())

    def writer(path):
        def save(args, files, evidence):
            return {"saved": True}, {path: args}
        return save

    def observer(paths):
        def check(artifacts, evidence):
            keys = [artifacts.get(p, {}).get("featureId") for p in paths]
            return {"linked": bool(keys[0]) and len(set(keys)) == 1}
        return check

    for team, parts in teams.items():
        for stage, path in parts.items():
            host.tool(f"urn:{team}:write:{stage}", "save_" + stage, "write", writer(path))
        host.checker(team + "-links", observer(parts.values()))
