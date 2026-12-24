"""Run independent ADEAP verifiers against the same blinded fixture package."""

import argparse
from hashlib import sha256
import json
from pathlib import Path
from random import SystemRandom
from secrets import token_hex
import shutil
import subprocess
import sys
from tempfile import TemporaryDirectory

import rfc8785


HERE = Path(__file__).resolve().parent
REPOSITORY = HERE.parents[1]
HISTORICAL = ("2026-11-27.1", "2026-11-27.2")
PROFILES = ("2026-12-24.2", "2026-11-27.2")
SUITES = {
    "system-pairing": Path("examples/core/coordination/system-pairing/offline-vectors.json"),
    "operational-assurance": Path("examples/core/operational-assurance/offline-vectors.json"),
}


def copy_normative_history(source, package):
    for revision in HISTORICAL:
        name = f"reference-artifacts-v0.7-{revision}"
        candidates = (source / "archive" / name, source.parent / name)
        archived = next((candidate for candidate in candidates if (candidate / "protocol.md").is_file()), None)
        if archived is None:
            continue
        # Only bring the rule bytes, never the old fixtures with oracle labels.
        for file in (Path("protocol.md"), Path("protocol.schema.json"), Path("schemas/protocol.schema.json")):
            original = archived / file
            if original.is_file():
                dest = package / "archive" / name / file
                dest.parent.mkdir(parents=True, exist_ok=True)
                shutil.copyfile(original, dest)


def blind_package(source, package):
    package.mkdir()
    shutil.copyfile(source / "protocol.md", package / "protocol.md")
    shutil.copytree(source / "schemas", package / "schemas")
    shutil.copytree(source / "examples", package / "examples")
    copy_normative_history(source, package)
    oracle = {}
    for suite, relative_path in SUITES.items():
        vector_file = package / relative_path
        document = json.loads(vector_file.read_bytes())
        for vector in document["vectors"]:
            opaque_id = token_hex(16)
            name = vector["id"]
            oracle[(suite, opaque_id)] = (name, vector.pop("expected"))
            vector["id"] = opaque_id
        SystemRandom().shuffle(document["vectors"])
        vector_file.write_bytes((json.dumps(document, ensure_ascii=False, indent=2) + "\n").encode("utf-8"))
    return oracle


def check_revision(source):
    revision = next((value for value in PROFILES if (source / f"examples/core/spec-revision.{value}.json").is_file()), None)
    if revision is None:
        raise ValueError("Expected ADEAP 0.7 revision 2026-11-27.2 or 2026-12-24.2")
    record = json.loads((source / f"examples/core/spec-revision.{revision}.json").read_bytes())
    prose = (source / "protocol.md").read_bytes()
    schema = json.loads((source / "schemas/protocol.schema.json").read_bytes())
    if record["revision"] != revision or record["protocolVersion"] != "0.7":
        raise ValueError(f"Expected ADEAP 0.7 revision {revision}")
    if record["normativeDocumentDigest"] != "sha256:" + sha256(prose).hexdigest():
        raise ValueError("The protocol text differs from the frozen revision")
    if record["schemaDigest"] != "sha256:" + sha256(rfc8785.dumps(schema)).hexdigest():
        raise ValueError("The JSON Schema differs from the frozen revision")
    return record


def invoke(command):
    completed = subprocess.run(command, capture_output=True, encoding="utf-8", errors="replace", check=False)
    if completed.returncode:
        raise RuntimeError(f"{command[0]} exited with {completed.returncode}\n{completed.stdout}{completed.stderr}")
    if completed.stderr:
        sys.stderr.write(completed.stderr)
    return completed.stdout


def read_rows(output, expected_keys, language):
    rows = {}
    decoded = json.loads(output)
    if not isinstance(decoded, list):
        raise ValueError(f"{language} did not emit a JSON array")
    for row in decoded:
        if not isinstance(row, dict) or not {"suite", "id", "outcome", "reason"} <= row.keys():
            raise ValueError(f"{language} emitted a malformed result row")
        key = row["suite"], row["id"]
        if key in rows:
            raise ValueError(f"{language} emitted a duplicate key {key!r}")
        rows[key] = {field: row[field] for field in ("outcome", "reason")}
        if not all(isinstance(value, str) and value for value in rows[key].values()):
            raise ValueError(f"{language} emitted an empty or invalid decision for {key!r}")
    missing = expected_keys - rows.keys()
    extra = rows.keys() - expected_keys
    if missing or extra:
        raise ValueError(f"{language} returned missing keys {sorted(missing)} or unexpected keys {sorted(extra)}")
    return rows


def compare(oracle, python, csharp):
    results = []
    for key, (name, expected) in oracle.items():
        results.append({
            "suite": key[0],
            "id": name,
            "python": python[key],
            "csharp": csharp[key],
            "expected": expected,
        })
    disagreements = [row for row in results if row["python"] != row["csharp"]]
    oracle_mismatches = [row for row in results if row["python"] != row["expected"] or row["csharp"] != row["expected"]]
    return {
        "cases": len(results),
        "outcomesAgreed": sum(row["python"]["outcome"] == row["csharp"]["outcome"] for row in results),
        "outcomesAndReasonsAgreed": len(results) - len(disagreements),
        "pythonOracleMatches": sum(row["python"] == row["expected"] for row in results),
        "csharpOracleMatches": sum(row["csharp"] == row["expected"] for row in results),
        "disagreements": disagreements,
        "oracleMismatches": oracle_mismatches,
        "results": results,
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("adeap", type=Path, nargs="?", default=REPOSITORY / "docs/spec")
    args = parser.parse_args()
    project = HERE / "CSharp/AdeapIndependent.csproj"
    source = args.adeap.resolve(strict=True)
    revision = check_revision(source)
    with TemporaryDirectory(prefix="adeap-independent-") as directory:
        temporary = Path(directory)
        package = temporary / "input"
        oracle = blind_package(source, package)
        build = temporary / "csharp"
        invoke(["dotnet", "build", str(project), "--nologo", "-v:q", "-o", str(build)])
        expected_keys = oracle.keys()
        python = read_rows(invoke([sys.executable, "-B", str(HERE / "verify.py"), str(package)]), expected_keys, "Python")
        csharp = read_rows(invoke(["dotnet", str(build / "AdeapIndependent.dll"), str(package)]), expected_keys, "C#")
        inference_count = 0
        if revision["revision"] == PROFILES[0]:
            from verify import system_inference
            samples = json.loads((source / "examples/core/coordination/system-pairing/inference-vectors.json").read_text(encoding="utf8"))["samples"]
            expected = [s.pop("expected") for s in samples]
            test_input = temporary / "inference.json"
            test_input.write_text(json.dumps(samples), encoding="utf8")
            actual = json.loads(invoke(["dotnet", str(build / "AdeapIndependent.dll"), "--inference", str(test_input)]))
            replay = [system_inference(s["policy"], {p["key"]: (p["baseline"], p["candidate"]) for p in s["pairs"]})
                      for s in samples]
            if not samples or replay != expected or actual != expected:
                raise ValueError("Independent paired inference mismatch")
            inference_count = len(samples)
    report = {"specRevision": revision, "inferenceChecks": inference_count, **compare(oracle, python, csharp)}
    # Write UTF-8 even when stdout is redirected by a Windows shell.
    sys.stdout.buffer.write((json.dumps(report, ensure_ascii=False, indent=2) + "\n").encode("utf-8"))
    return int(bool(report["disagreements"] or report["oracleMismatches"]))


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (OSError, ValueError, RuntimeError) as error:
        print(error, file=sys.stderr)
        sys.exit(2)
