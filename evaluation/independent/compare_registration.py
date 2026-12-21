"""Compare registration eligibility only, using synthetic host locks and no model or Unity."""
from copy import deepcopy
import json
from pathlib import Path
import subprocess
import sys
from tempfile import TemporaryDirectory

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parents[1] / "tests/fixtures"))
import verify_adeap_documents as core


def store(path, data):
    path.parent.mkdir(exist_ok=True, parents=True)
    path.write_bytes(json.dumps(data, ensure_ascii=False).encode())


def prepare(original, case, directory):
    single = case["check"] == "acceptance"
    package = deepcopy(original)
    core.formal_fixture(package, single=single)
    for item in case.get("omit", []):
        del package.documents[package.root / item["file"]][item["field"]]
    for item in case.get("mutations", []):
        core.replace(package.documents[package.root / item["file"]], item["pointer"], item["value"])
    if case.get("rehashReferences"):
        package.rehash_references()
    package.unavailable = {package.root / path for path in case.get("unavailable", [])}
    trusted = [core.digest(package.document(package.root / file)) for file in case["trustedSources"]]
    for file, value in package.documents.items():
        if file not in package.unavailable:
            store(directory / file.relative_to(package.root), value)
    store(directory / "input.json", dict(source=case["source"], trusted=trusted, check=case["check"]))
    path = package.root / case["source"]
    if single:
        outcome, reason = core.acceptance(package, path, package.document(path), trusted)
        return "eligible" if outcome == "accept" else reason
    return core.paired_result(package, path, package.document(path), trusted)["reason"]


def main():
    data = json.loads(core.VECTORS.read_bytes())
    package = core.Package()
    rows = []
    with TemporaryDirectory(prefix="adeap-registrations-") as folder:
        for vector in data["vectors"]:
            if vector.get("fixture") != "single-registered" and vector["id"] not in ("pair-no-spec", "paired-wrong-spec"):
                continue
            case = {**data["fixtures"][vector["fixture"]], **vector}
            py = prepare(package, case, Path(folder) / f"{len(rows):03}")
            expected = "eligible" if case["expected"][0] == "accept" else case["expected"][1]
            rows.append((case["id"], expected, py))
        command = ["dotnet", HERE / "CSharp/bin/Debug/net10.0/AdeapIndependent.dll",
                   core.ADEAP, "--registration", folder]
        cs = json.loads(subprocess.check_output(command))
    for (name, expected, py), actual in zip(rows, cs, strict=True):
        print(name, expected, py, actual)
    if not rows or any(expected != py or expected != actual for (_, expected, py), actual in zip(rows, cs)):
        raise SystemExit(1)


if __name__ == "__main__":
    main()
