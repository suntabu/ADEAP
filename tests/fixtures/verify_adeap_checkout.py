"""Verify ADEAP fixtures after real Git checkouts with both autocrlf settings."""

import json
from pathlib import Path
import shutil
import subprocess
import sys
from tempfile import TemporaryDirectory


ROOT = Path(__file__).resolve().parents[2]


def run(command, cwd):
    result = subprocess.run(command, cwd=cwd, capture_output=True, text=True)
    if result.returncode:
        raise ValueError(f"Command failed: {command}\n{result.stdout}\n{result.stderr}")
    return result.stdout


def main():
    git = shutil.which("git")
    if git is None:
        raise ValueError("Git is required to verify checkout filters")
    directories = (ROOT / "docs/spec/examples", ROOT / "docs/spec/schemas")
    files = [path for directory in directories for path in directory.rglob("*") if path.is_file()]
    files.extend(ROOT / name for name in (
        "docs/spec/protocol.md",
        "tests/fixtures/adeap_workflow_review.py",
        "tests/fixtures/verify_adeap_documents.py",
        "tests/fixtures/verify_adeap_coordination.py",
        "tests/fixtures/verify_adeap_coordination.cs",
        "tests/fixtures/verify_adeap_checkout.py",
        "tests/fixtures/adeap_core_vectors.json",
    ))
    contents = {path.relative_to(ROOT): path.read_bytes() for path in files}
    for path, data in contents.items():
        if b"\r" in data:
            raise ValueError(f"Active ADEAP artifact is not LF: {path}")

    with TemporaryDirectory(prefix="adeap-checkout-") as directory:
        temporary = Path(directory).resolve()
        repository = temporary / "repository"
        repository.mkdir()
        run([git, "init", "--quiet"], repository)
        shutil.copyfile(ROOT / ".gitattributes", repository / ".gitattributes")
        for path, data in contents.items():
            destination = repository / path
            destination.parent.mkdir(parents=True, exist_ok=True)
            destination.write_bytes(data)
        run([git, "-c", "core.autocrlf=false", "add", "--all"], repository)

        for autocrlf in ("false", "true"):
            checkout = temporary / f"checkout-{autocrlf}"
            checkout.mkdir()
            run([git, "-c", f"core.autocrlf={autocrlf}", "checkout-index", "--all", "--force",
                 f"--prefix={checkout.as_posix()}/"], repository)
            for path, expected in contents.items():
                if (checkout / path).read_bytes() != expected:
                    raise ValueError(f"core.autocrlf={autocrlf} changed bytes: {path}")
            output = run([sys.executable, "-B", "tests/fixtures/verify_adeap_documents.py"], checkout)
            print(f"core.autocrlf={autocrlf}: {len(contents)} active files retained exact LF bytes.")
            print(output.strip().splitlines()[-1])
            coordination = run([sys.executable, "-B", "tests/fixtures/verify_adeap_coordination.py"], checkout)
            print(f"Passed {len(json.loads(coordination))} Super-agent coordination vectors.")


if __name__ == "__main__":
    main()
