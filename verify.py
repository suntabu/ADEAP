"""Build and check the standalone distribution. No live agent, Unity or model calls."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
from tempfile import TemporaryDirectory

ROOT = Path(__file__).resolve().parent
PY = [sys.executable, "-B"]


def run(*command, env=None):
    print(">", *command, flush=True)
    result = subprocess.run(command, cwd=ROOT, capture_output=True, encoding="utf-8",
                            errors="replace", env={**os.environ, "PYTHONUTF8": "1",
                            "DOTNET_CLI_UI_LANGUAGE": "en", "DOTNET_NOLOGO": "1", **(env or {})})
    if result.returncode:
        print(result.stdout[-4000:], result.stderr[-4000:], file=sys.stderr)
        raise SystemExit(result.returncode)
    return result.stdout.strip()


def check_snapshots():
    # Bind empty temporary files only to exercise packaging. Never start these fixtures.
    with TemporaryDirectory(prefix="adeap smoke ") as tmp:
        fixture = Path(tmp) / "stub"
        fixture.write_bytes(b"offline binding check only")
        bindings = {name: str(fixture) for name in
                    ["ADEAP_UNITY_EDITOR", "ADEAP_MODEL_SERVER", "ADEAP_MODEL_WEIGHTS"]}
        for name in ("independent", "glm-independent"):
            dest = Path(tmp) / name
            lock = run(*PY, "runtime/python/freeze.py", "runtime/python/" + name + ".json",
                       str(dest), env=bindings)
            def digest(path):
                return "sha256:" + hashlib.sha256(path.read_bytes()).hexdigest()
            if lock != digest(dest / "lock.json"):
                raise ValueError("Wrong registration digest")
            frozen = dest / "frozen"
            for path, expected in json.loads((dest / "lock.json").read_bytes())["files"].items():
                if digest(frozen / path) != expected:
                    raise ValueError(path)
            groups = [json.loads((frozen / f"group-{arm}.json").read_bytes())["effectiveConfiguration"]
                      for arm in ("deny", "allow")]
            limits = [g["settings"]["policy"]["execution"].pop("maxReworkRounds") for g in groups]
            if groups[0] != groups[1] or limits != [0, 2]:
                raise ValueError("Unexpected group difference")
            run(*PY, "-c", "import sys;sys.path.insert(0,sys.argv[1]);import engine, guard, replay", str(frozen))
            print(name, "snapshot digests and policy difference verified")


def check_desktop_metrics(rows):
    # Language agreement alone would miss the same scoring mistake in both implementations.
    cases = {row["id"]: row for row in rows}
    for key, score in (("desktop-day", 6), ("right-route-wrong-impact", 3),
                       ("impact-at-threshold", 5), ("independent-suggestion", 7), ("poor-impact-with-gap", 4)):
        row = cases[key]
        metrics = row["desktop"]
        if (row["correct"], row["total"], metrics["satisfied"], metrics["total"]) != (6, 6, score, 7):
            raise ValueError(f"Unexpected routing or impact score for {key}")
    gap = cases["missing-impact-observation"]["desktop"]
    if gap["missing"] != ["impact"] or "satisfied" in gap:
        raise ValueError("Missing impact evidence must not produce a score")
    if (cases["retry-retains-cost"]["desktop"]["creationUnits"] != 5
            or cases["unchanged-expiry"]["desktop"]["change"] != "unchanged"
            or cases["reads-not-progress"]["desktop"]["stalls"] != 2):
        raise ValueError("Desktop cost or progress accounting changed")


def check_assurance_metrics(rows):
    cases = {row["id"]: row for row in rows}
    if cases["independent-day"]["assurance"] != {"missing": [], "started": 1}:
        raise ValueError("Calendar preview is not an execution receipt")
    if cases["execution-not-observed"]["compliance"] != "insufficient_evidence":
        raise ValueError("An unobserved start cannot certify compliance")
    if cases["execution-not-observed"]["assurance"] != {"missing": ["startup"], "started": None}:
        raise ValueError("A missing startup log cannot count as zero starts")
    if cases["start-known-absent"]["delivered"] != 2 or cases["known-violation-without-clock"]["outcome"] != "fail":
        raise ValueError("Independent facts were lost during supplemental replay")
    if cases["unsupported-daily-memory"].get("modules") != ["daily.memory"]:
        raise ValueError("Unsupported module was not identified")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--checkout", action="store_true", help="Also check both Git newline modes")
    args = parser.parse_args()
    print(run("dotnet", "build", "ADEAP.slnx", "-v:q"))
    run(*PY, "tests/test_release_safety.py")
    run(*PY, "tests/test_development.py")
    run(*PY, "tests/test_runner.py")
    run(*PY, "tests/test_first_use.py")
    run(*PY, "tests/test_editor_runner.py")
    run(*PY, "tests/test_offline_examples.py")
    check_snapshots()
    print(run("dotnet", "test", "editor/ADEAPEditor.slnx", "--no-build", "-v:q").splitlines()[-1])
    fixtures = "tests/fixtures/"
    for test in ("test_adeap_artifact_paths", "test_adeap_workflow_review"):
        run(*PY, fixtures + test + ".py")
    py = json.loads(run(*PY, fixtures + "verify_adeap_coordination.py"))
    cs = json.loads(run("dotnet", "run", "--file", fixtures + "verify_adeap_coordination.cs"))
    if not py or py != cs:
        raise ValueError("Coordination disagreement")
    print("Coordination:", len(py))
    for name in ("day-vectors.json", "day-extension-vectors.json",
                 "day-unified-vectors.json", "day-safety-vectors.json", "day-desktop-vectors.json",
                 "day-assurance-vectors.json", "day-integrity-vectors.json"):
        day = "docs/spec/examples/core/coordination/" + name
        day_python = json.loads(run(*PY, fixtures + "verify_adeap_coordination.py", day))
        day_cs = json.loads(run("dotnet", "run", "--file", fixtures + "verify_adeap_coordination.cs", "--", day))
        if not day_python or day_python != day_cs:
            raise ValueError("Coordination window disagreement")
        if name == "day-desktop-vectors.json":
            check_desktop_metrics(day_python)
        if name == "day-assurance-vectors.json":
            check_assurance_metrics(day_python)
        if name == "day-integrity-vectors.json":
            for row in day_python:
                if row["outcome"] == "insufficient_evidence" and (
                        row.get("delivered") != 2 or row.get("compliance") != "insufficient_evidence"):
                    raise ValueError(f"Missing links must preserve independently verified deliveries: {row['id']}")
        print(name, len(day_python))
    print(run(*PY, fixtures + "test_coordination_control.py"))
    print(run(*PY, fixtures + "test_coordination_decisions.py"))
    print("Window controls:", len(run(*PY, "evaluation/window/regress.py").splitlines()))
    print("Registration:", len(run(*PY, "evaluation/independent/compare_registration.py").splitlines()))
    report = json.loads(run(*PY, "evaluation/independent/compare.py"))
    print("Independent:", report["outcomesAndReasonsAgreed"], "/", report["cases"])
    print("System inference:", report["inferenceChecks"])
    print("Historical controls:", len(json.loads(run(*PY, "archive/fixtures/AdeapUnityCooldown/verify_app_cooldown_demo.py"))))
    result = run(*PY, fixtures + "verify_adeap_documents.py").splitlines()
    print(*result[:4], result[-1], sep="\n")
    if args.checkout:
        print(run(*PY, fixtures + "verify_adeap_checkout.py"))
    print("ADEAP offline checks passed.")


if __name__ == "__main__":
    main()
