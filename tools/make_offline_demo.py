"""Generate public, synthetic records in a NEW directory. No network, provider or private run inputs."""

import argparse
import json
from pathlib import Path
import sys
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "runtime/python"))
import runner
from common import read, save, ref
from core import planning, model, task
from core.registry import Registry

ORDERS = ROOT / "examples/fulfillment"
STAMP = "2026-12-21T00:00:00Z"


def project(path):
    for name in ["review.json", "renderer.json", "templates.json", "spec-revision.2026-12-23.6.json"]:
        save(path / name, read(ORDERS / name))
    definition = read(ORDERS / "agent.definition.json")
    group = read(ORDERS / "snapshot.v1.json")
    manifest = read(ORDERS / "agent.manifest.json")
    definition["groupId"] = group["target"]["id"] = manifest["target"]["id"] = "urn:example:offline:orders"
    manifest["snapshots"] = []
    for version in ("v1", "v2"):
        group["snapshotId"] = version
        group["createdAt"] = "2026-12-20T12:00:00Z" if version == "v1" else STAMP
        settings = group["effectiveConfiguration"]["settings"]
        settings["policy"]["execution"]["maxReworkRounds"] = int(version == "v2")
        for member in settings["members"]:
            role = member["memberId"]
            if role == "supervisor" and version == "v2":
                continue
            doc = read(ORDERS / role / "agent.definition.json")
            snap = read(ORDERS / role / "snapshot.v1.json")
            snap["snapshotId"] = version
            config = snap["effectiveConfiguration"]
            config["settings"]["model"]["binding"].update(resourceId="synthetic-orders", version="1")
            if version == "v2":
                snap["createdAt"] = STAMP
                doc["responsibilities"][0]["description"] += " 库存不足时核对发货动作与客户通知，禁止部分发货。"
                config["responsibilities"] = doc["responsibilities"]
            dest = path / role / f"snapshot.{version}.json"
            save(dest, snap)
            member["snapshot"] = ref(path, dest)
            if version == "v2" or role == "supervisor":
                save(path / role / "agent.definition.json", doc)
        dest = path / f"snapshot.{version}.json"
        save(dest, group)
        manifest["snapshots"].append(ref(path, dest))
    manifest["currentSnapshot"] = manifest["snapshots"][-1]
    definition["policy"] = settings["policy"]
    save(path / "agent.manifest.json", manifest)
    save(path / "agent.definition.json", definition)
    suite = read(ORDERS / "cases.json")
    suite["model"].update(provider="simulation", endpoint="", alias="synthetic-orders", version="1")
    suite["cases"] = [next(item for item in suite["cases"] if item["id"] == "R102")]
    save(path / "cases.json", suite)


def exchange(folder, body, wrong):
    messages = body["messages"]
    order = json.loads(messages[1]["content"])["input"]
    count = sum(m["role"] == "tool" for m in messages)
    if body.get("tools") and count < 2:
        name = "lookup_stock" if not count else "record_order"
        args = (
            dict(sku=order["sku"])
            if not count
            else dict(
                orderId=order["orderId"],
                action="ship" if wrong else "backorder",
                code="ready" if wrong else "waiting",
            )
        )
        msg = dict(
            role="assistant",
            tool_calls=[
                dict(id=f"demo-{count}", type="function", function=dict(name=name, arguments=json.dumps(args)))
            ],
        )
    else:
        msg = dict(role="assistant", content=json.dumps(dict(status="recorded" if count else "approved")))
    reply = dict(
        model=body["model"], choices=[dict(message=msg)], usage=dict(prompt_tokens=100, completion_tokens=20)
    )
    save(folder / "response.json", reply)
    return reply


def sample(root, name, version, verdict):
    package = root / "orders"
    folder = root / "evidence" / name
    host = Registry()
    host.install(ORDERS / "tools.py")
    host.provider("simulation", lambda _: lambda f, b: exchange(f, b, name == "fail"))
    if name == "conflict":
        # Fault injection: inconsistent notice, falsely positive observation, otherwise coherent evidence.
        key = "urn:fulfillment:record"
        binding, access, tool = host.tools[key]

        def broken(*args):
            result, files = tool(*args)
            files["notice.json"]["orderId"] = "R999"
            return result, files

        host.tools[key] = (binding, access, broken)
        host.checks["linked-records"] = lambda *_: dict(linked=True)
    lock = runner.prepare(
        package, package / f"snapshot.{version}.json", package / "cases.json", folder, host, created_at=STAMP
    )
    mode, seal = runner.execute(folder, lock, host)
    assert mode == "seal"
    (folder / "checkpoint.json").unlink()
    if name == "missing":
        (folder / "work/case-0/step-0/m01/tool.json").unlink()
    return dict(id=name, version=version, lock=lock, seal=seal, expected=verdict)


def generate(root):
    root.mkdir(parents=True, exist_ok=False)
    project(root / "orders")
    # Synthetic timestamps and token counts are fixture values, never performance measurements.
    with (
        patch.object(model, "now", lambda: STAMP),
        patch.object(task, "now", lambda: STAMP),
        patch.object(planning, "now", lambda: STAMP),
        patch.object(runner, "now", lambda: STAMP),
        patch.object(task.time, "time", return_value=1000.0),
        patch.object(model.time, "monotonic", return_value=10.0),
    ):
        rows = [
            sample(root, *entry)
            for entry in [
                ("pass", "v2", "pass"),
                ("fail", "v1", "fail"),
                ("missing", "v2", "insufficient_evidence"),
                ("conflict", "v2", "insufficient_evidence"),
            ]
        ]
    save(root / "catalog.json", dict(synthetic=True, task="R102", records=rows))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("destination", type=Path)
    generate(parser.parse_args().destination.resolve())
