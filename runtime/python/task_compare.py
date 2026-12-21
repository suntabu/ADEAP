"""Run both portable task scorers on the same externally pinned directory."""

import argparse
import json
import os
from pathlib import Path
import subprocess
import sys

from common import child_environment, jcs, parse, require
import runner

HERE = Path(__file__).resolve().parent
INVALID = (OSError, ValueError, KeyError, TypeError, IndexError, AttributeError, StopIteration)


def verifier():
    if os.environ.get("ADEAP_PORTABLE") == "1":
        app = HERE.parents[2] / "ADEAPEditor.exe"
        require(app.is_file() and app.resolve() == app, "missing_task_replay")
        return app
    config = os.environ.get("ADEAP_BUILD_CONFIGURATION", "Debug")
    require(config in ("Debug", "Release"), "invalid_configuration")
    dll = HERE.parent / "csharp/TaskReplay/bin" / config / "net10.0/TaskReplay.dll"
    require(dll.is_file() and dll.resolve() == dll, "missing_task_replay")
    return dll


def csharp(root, digest, seal):
    dll = verifier()
    require(not dll.is_relative_to(root), "use an independent verifier checkout")
    command = [dll, "--task-replay"] if dll.suffix == ".exe" else ["dotnet", dll]
    proc = subprocess.run(
        [*command, root, digest, seal], cwd=HERE, env=child_environment(), capture_output=True, timeout=120
    )
    if proc.stderr:
        print(proc.stderr.decode("utf-8", "replace")[-500:], file=sys.stderr)
    require(proc.returncode in (0, 1, 2), "task_replay_failed")
    report = parse(proc.stdout)
    if proc.returncode == 2:
        require(report == {"verdict": "insufficient_evidence"}, "task_replay_failed")
    else:
        require(
            report["lock"] == digest
            and report["seal"] == seal
            and report["cases"]
            and (proc.returncode == 0) == all(c["verdict"] == "pass" for c in report["cases"]),
            "task_replay_failed",
        )
    return report


def compare(root, digest, seal):
    # Never send the Python result, the batch report or installed plugin to TaskReplay.
    root = root.resolve()
    try:
        py = runner.score(root, digest, seal)
    except INVALID as error:
        print(f"Python: {type(error).__name__}: {error}", file=sys.stderr)
        py = {"verdict": "insufficient_evidence"}
    cs = csharp(root, digest, seal)
    if jcs(py) != jcs(cs):
        verdict = "disagreement"
    elif "cases" not in py:
        verdict = "insufficient_evidence"
    else:
        verdict = "pass" if all(c["verdict"] == "pass" for c in py["cases"]) else "fail"
    return dict(verdict=verdict, python=py, csharp=cs)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    parser.add_argument("lock")
    parser.add_argument("seal")
    args = parser.parse_args()
    try:
        result = compare(args.directory, args.lock, args.seal)
    except (*INVALID, subprocess.SubprocessError) as exc:
        print(f"{type(exc).__name__}: {exc}", file=sys.stderr)
        sys.exit(4)
    print(json.dumps(result, indent=2, ensure_ascii=False))
    sys.exit({"pass": 0, "fail": 1, "insufficient_evidence": 2, "disagreement": 3}[result["verdict"]])
