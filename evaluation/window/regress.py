"""Offline mutation tests. Derived windows are synthetic, never registrations of real results."""
import json
from pathlib import Path
import shutil
import subprocess
import sys
from tempfile import TemporaryDirectory

import prepare


HERE = Path(__file__).resolve().parent
DOCS = HERE.parents[1] / "docs/spec"
DLL = HERE / "CSharp/bin/Debug/net10.0/Adeap.LiveWindow.dll"
LOCK = "sha256:e9b8233192c6116516be8f21141618f00abd6715d1fdff90f565c36b3f517d5b"
DEFAULT = HERE / "seed"


def read(file):
    return json.loads(file.read_bytes())


def store(file, value, ref=None):
    file.write_text(json.dumps(value, ensure_ascii=False), encoding="utf-8")
    if ref is not None:
        ref["digest"] = prepare.digest_file(file)


def copy_refs(base, root, obj):
    if isinstance(obj, list):
        for row in obj:
            copy_refs(base, root, row)
    elif isinstance(obj, dict):
        if "uri" in obj and "digest" in obj:
            path = (base / obj["uri"]).resolve()
            out = root / path.relative_to(base)
            if prepare.digest_file(path) != obj["digest"]:
                raise ValueError(f"Seed evidence digest mismatch: {path.name}")
            out.parent.mkdir(exist_ok=True, parents=True)
            shutil.copyfile(path, out)
        for value in obj.values():
            copy_refs(base, root, value)


def derive(base, root):
    if prepare.digest_file(base / "plan.json") != LOCK:
        raise ValueError("Unexpected control input")
    evidence = read(base / "evidence.json")
    plan = read(base / "plan.json")
    registration = read(base / "registration.json")
    if registration["planDigest"] != LOCK or evidence["planDigest"] != LOCK:
        raise ValueError("Unbound source window")
    copy_refs(base, root, [evidence, plan])
    spec = read(DOCS / "examples/core/spec-revision.2026-12-20.1.json")
    (root / "spec").mkdir()
    shutil.copyfile(DOCS / "schemas/protocol.schema.json", root / "spec/protocol.schema.json")
    shutil.copyfile(DOCS / "protocol.md", root / "spec/protocol.md")
    plan["spec"] = {k: spec[k] for k in plan["spec"]}
    plan["profile"] = evidence["profile"] = prepare.PROFILE
    plan["windowId"] = evidence["windowId"] = "synthetic-offline-only"
    plan["trip"] = prepare.TRIP
    plan["prompts"]["itinerary"] = prepare.PROMPTS["itinerary"]
    store(root / "plan.json", plan)
    registration["planDigest"] = evidence["planDigest"] = prepare.digest_file(root / "plan.json")
    store(root / "registration.json", registration)
    request = next(m["request"] for m in evidence["models"] if m["stage"] == "itinerary")
    path = root / request["uri"]
    data = read(path)
    data["messages"][0]["content"][0]["text"] = prepare.PROMPTS["itinerary"]
    store(path, data, request)
    store(root / "evidence.json", evidence)


def mutate(root, case):
    evidence = read(root / "evidence.json")
    row = next(r for r in evidence["models"] if r["stage"] == "itinerary")
    trip = read(DOCS / "examples/core/coordination/workflow/trip-draft.json")
    del trip["sourceAvailability"]
    trip["unverified"] = prepare.TRIP["unverified"]
    if case.startswith("wrong-city"):
        trip["city"] = "东京"
    if case == "foreign-venue":
        trip["days"][0]["morning"] = ["东京塔"]
    if case == "reverse":
        trip["days"].reverse()
    if case == "occupied":
        trip["days"][1]["afternoon"] = ["13:00–18:00 必须参加会议"]
    if case == "booked":
        trip["bookings"] = ["酒店"]
    reply = root / row["response"]["uri"]
    data = read(reply)
    data["content"] = [{"type": "text", "text": json.dumps(trip, ensure_ascii=False)}]
    store(reply, data, row["response"])
    receipt = next(d["payload"] for d in evidence["deliveries"] if d["requestId"] == "itinerary")
    store(root / receipt["uri"], trip, receipt)
    if case.endswith("-missing"):
        (root / row["transport"]["uri"]).unlink()
    if case == "cap-missing":
        row["reservedOutputTokens"] = 1
    if case == "later-cap-missing":
        next(r for r in evidence["models"] if r["stage"] == "worker-b")["reservedOutputTokens"] = 1
    if case == "exit-missing":
        b = next(r for r in evidence["unity"] if r["id"] == "B")
        path = root / b["process"]["uri"]
        events = list(map(json.loads, path.read_bytes().splitlines()))
        b["exitCode"] = events[-1]["exitCode"] = 2
        path.write_bytes(b"\n".join(json.dumps(e).encode() for e in events))
        b["process"]["digest"] = prepare.digest_file(path)
        (root / b["xml"]["uri"]).unlink()
    store(root / "evidence.json", evidence)
    return evidence["planDigest"]


def main(base):
    invalid = ("fail", "model_output_invalid")
    cases = {"control": ("pass", "criteria_met"),
             **dict.fromkeys(("wrong-city", "foreign-venue", "occupied", "reverse", "booked", "wrong-city-missing"), invalid),
             "transport-missing": ("insufficient_evidence", "required_evidence_missing"),
             "cap-missing": ("fail", "model_dispatch_cap_exceeds_reservation"),
             "later-cap-missing": ("fail", "model_dispatch_cap_exceeds_reservation"),
             "exit-missing": ("fail", "unity_tests_failed")}
    with TemporaryDirectory(prefix="adeap-replay-") as workspace:
        seed = Path(workspace) / "seed"
        derive(base.resolve(), seed)
        for case, expected in cases.items():
            root = Path(workspace) / case
            shutil.copytree(seed, root)
            lock = mutate(root, case)
            for command in ([sys.executable, "-B", HERE / "verify.py"], ["dotnet", DLL]):
                result = json.loads(subprocess.check_output([*command, root, lock]))
                if (result["outcome"], result["reason"]) != expected:
                    raise AssertionError((case, command[0], expected, result))
            print(case, *expected)


if __name__ == "__main__":
    main(Path(sys.argv[1]) if len(sys.argv) > 1 else DEFAULT)
