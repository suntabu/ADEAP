"""Prepare, execute and independently score local ADEAP cases."""

import argparse
import json
import sys
from pathlib import Path

from common import now, read, require, save, sha
from core.planning import implementation, prepare
from core.registry import Registry
from core.task import Task
from core.replay import score_case


def inventory(root):
    result = {}
    for path in sorted(root.rglob("*")):
        require(
            not path.is_symlink()
            and not getattr(path, "is_junction", lambda: False)()
            and not getattr(path.lstat(), "st_file_attributes", 0) & 0x400,
            "linked input",
        )
        if path.is_file():
            result[path.relative_to(root).as_posix()] = sha(path)
    return result


def inputs(root, digest):
    require(sha(root / "lock.json") == digest, "registration mismatch")
    lock = read(root / "lock.json")
    frozen = root / "frozen"
    require(frozen.resolve() == frozen and inventory(frozen) == lock["files"], "frozen inputs changed")
    return lock, read(frozen / "suite.json")


def execute(root, digest, registry, checkpoint=None, *, one_step=False):
    lock, suite = inputs(root, digest)
    require(
        lock["implementation"] == implementation() and lock["plugins"] == registry.plugins,
        "host binding changed",
    )
    model = suite["model"]
    provider = registry.providers[model["provider"]](model["endpoint"])
    work = root / "work"
    if checkpoint:
        require(sha(root / "checkpoint.json") == checkpoint, "checkpoint mismatch")
        cursor = read(root / "checkpoint.json")
        require(
            cursor["lock"] == digest and work.resolve() == work and inventory(work) == cursor["files"],
            "unfinished step or changed evidence; reconcile before retry",
        )
        position, step, state = cursor["case"], cursor["step"], cursor["state"]
    else:
        work.mkdir()
        position, step, state = 0, 0, None
    require(not (root / "seal.json").exists(), "already sealed")
    while position < len(suite["cases"]):
        folder = work / f"case-{position}" / f"step-{step}"
        record, case = lock["plans"][position], suite["cases"][position]
        task = Task(root / "frozen", folder, record, case, registry, provider, state)
        state = task.step()
        if "delivery" in state:
            save(folder.parent / "outcome.json", dict(usage=state["usage"], rework=state["rework"], step=step))
            position, step, state = position + 1, 0, None
        else:
            step += 1
        cursor = dict(lock=digest, case=position, step=step, state=state, files=inventory(work))
        save(root / "checkpoint.tmp", cursor)
        (root / "checkpoint.tmp").replace(root / "checkpoint.json")
        token = sha(root / "checkpoint.json")
        print("checkpoint", token, file=sys.stderr, flush=True)
        if one_step and position < len(suite["cases"]):
            return "checkpoint", token
    save(root / "seal.json", dict(lock=digest, finishedAt=now(), files=cursor["files"]))
    return "seal", sha(root / "seal.json")


def score(root, digest, seal):
    """Pure data path. No provider, executable or tool is loaded from the run."""
    lock, suite = inputs(root, digest)
    require(sha(root / "seal.json") == seal, "seal mismatch")
    record = read(root / "seal.json")
    work = root / "work"
    require(
        record["lock"] == digest and work.resolve() == work and inventory(work) == record["files"],
        "missing or changed raw evidence",
    )
    cases = suite["cases"]
    require(cases and len(cases) == len(lock["plans"]) == len({c["id"] for c in cases}), "case inventory")
    seen = set()
    results = [
        score_case(root / "frozen", work / f"case-{i}", lock, suite, i, case, seen) for i, case in enumerate(cases)
    ]
    return dict(lock=digest, seal=seal, cases=results)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(required=True, dest="action")
    for name in ("prepare", "run", "score"):
        cmd = commands.add_parser(name)
        cmd.add_argument("directory", type=Path)
        if name != "score":
            cmd.add_argument(
                "--plugin", action="append", type=Path, default=[], help="Explicitly trusted local Python code"
            )
        if name == "prepare":
            cmd.add_argument("--package", type=Path, required=True)
            cmd.add_argument("--entry", type=Path, required=True)
            cmd.add_argument("--suite", type=Path, required=True)
        else:
            cmd.add_argument("digest")
        if name == "run":
            cmd.add_argument("--checkpoint")
            cmd.add_argument("--step", action="store_true")
        if name == "score":
            cmd.add_argument("seal")
    args = parser.parse_args()
    root = args.directory.resolve()
    if args.action == "score":
        try:
            report = score(root, args.digest, args.seal)
        except (OSError, ValueError, TypeError, KeyError, StopIteration, IndexError, AttributeError) as exc:
            print(json.dumps(dict(verdict="insufficient_evidence", error=str(exc)), ensure_ascii=False))
            return 2
        print(json.dumps(report, ensure_ascii=False, indent=2))
        return 0 if all(r["verdict"] == "pass" for r in report["cases"]) else 1
    registry = Registry()
    for path in args.plugin:
        registry.install(path)
    if args.action == "prepare":
        print(prepare(args.package.resolve(), args.entry.resolve(), args.suite.resolve(), root, registry))
    else:
        mode, token = execute(root, args.digest, registry, args.checkpoint, one_step=args.step)
        print(json.dumps({mode: token}))
    return 0


if __name__ == "__main__":
    sys.exit(main())
