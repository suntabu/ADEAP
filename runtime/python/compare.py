"""Recalculate evidence with local verifiers. Trusting historical code requires explicit opt-in."""
import argparse
import hashlib
import json
import subprocess
import sys
from pathlib import Path

from common import child_environment, local, parse, sha


HERE = Path(__file__).resolve().parent


def registration(root, digest):
    if (root / "lock.json").resolve() != root / "lock.json":
        raise ValueError("Invalid lock path")
    data = (root / "lock.json").read_bytes()
    if "sha256:" + hashlib.sha256(data).hexdigest() != digest:
        raise ValueError("Wrong registration digest")
    lock = parse(data)
    for item in root.rglob("*"):
        if item.is_symlink() or getattr(item, "is_junction", lambda: False)() or (
            getattr(item.lstat(), "st_file_attributes", 0) & 0x400
        ):
            raise ValueError("Linked evidence is not supported")
    frozen = root / "frozen"
    if frozen.resolve() != frozen or not frozen.is_dir():
        raise ValueError("Invalid frozen directory")
    for name, expected in lock["files"].items():
        path = local(frozen, name, frozen)
        if path.relative_to(frozen).as_posix() != name or sha(path) != expected:
            raise ValueError("Changed registration input")
    config = lock["config"]
    if config not in lock["files"]:
        raise ValueError("Unbound configuration")
    settings = parse(local(frozen, config, frozen).read_bytes())
    if not all(k.isidentifier() for k in lock["plans"]) or not lock["plans"]:
        raise ValueError("Invalid arm")
    for rule in settings["assertions"]:
        if not rule["eventId"].isidentifier():
            raise ValueError("Invalid event")
    return lock


def commands(root, digest, *, trust_frozen_code=False):
    lock = registration(root, digest)
    if trust_frozen_code:
        code = root / "frozen"
        names = {p.relative_to(code).as_posix() for p in code.rglob("*") if p.is_file()}
        if names != set(lock["files"]) or not {"replay.py", "Replay.dll"}.issubset(names):
            raise ValueError("Historical code does not match the registration")
        dll = code / "Replay.dll"
    else:
        code = HERE / "adapters/unity"
        dll = HERE / "Replay/bin/Debug/net10.0/Replay.dll"
        if not dll.is_file() or code.is_relative_to(root):
            raise ValueError("Run compare.py from a separate trusted checkout after dotnet build ADEAP.slnx")
    return {"python": [sys.executable, "-I", "-B", code / "replay.py"], "csharp": ["dotnet", dll]}


def compare(root, digest, *, trust_frozen_code=False, arm=None):
    results = {}
    if arm is not None and arm not in registration(root, digest)["plans"]:
        raise ValueError("Unregistered arm")
    for name, cmd in commands(root, digest, trust_frozen_code=trust_frozen_code).items():
        p = subprocess.run([*cmd, root, digest, *([arm] if arm is not None else [])], cwd=HERE, env=child_environment(),
                           capture_output=True, timeout=120)
        if p.returncode:
            raise ValueError(f"{name} could not verify the evidence (exit {p.returncode})")
        results[name] = parse(p.stdout)
    if results["python"] != results["csharp"]:
        raise ValueError("Independent results disagree")
    return results


def summary(results):
    # Never export an arbitrary event name, prompt, file name, raw reply or provider ID.
    output = []
    for arm in results["python"].values():
        counts = {k: v for k, v in arm.items() if k in (
            "modelRequests", "toolCalls", "inputTokens", "outputTokens", "reworkRounds"
        ) and type(v) is int and v >= 0}
        counts.update({key: sum(value == key for value in arm.values()) for key in ("pass", "fail")})
        output.append(counts)
    return output


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("run", type=Path)
    parser.add_argument("digest")
    parser.add_argument("--trust-frozen-code", action="store_true",
                        help="Execute Python and .NET from a reviewed, trusted historical run")
    parser.add_argument("--summary-only", action="store_true", help="Only show aggregate counts in registration order")
    args = parser.parse_args()
    results = compare(args.run.resolve(), args.digest, trust_frozen_code=args.trust_frozen_code)
    print(json.dumps(summary(results) if args.summary_only else results, ensure_ascii=False, indent=2))
