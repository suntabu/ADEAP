"""Inspect the index and create a history-free, source-only ZIP. Never push or rewrite refs."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import subprocess
import tempfile
import zipfile

ROOT = Path(__file__).resolve().parents[1]
VENDOR = ROOT / "third_party/json-everything"
DISALLOWED = {"jsonschema.net", "jsonpointer.net", "json.more.net", "json.more"}


def git(*args):
    return subprocess.check_output(["git", *args], cwd=ROOT)


def check_history():
    lines = git("log", "--all", "--format=%ae%n%ce").decode().splitlines()
    if not lines or any(not a.lower().endswith("@users.noreply.github.com") for a in lines):
        raise SystemExit("Non-noreply author/committer found or no commits. Do not publish this history.")
    print("Author/committer addresses passed. Check display names and the intended public account separately.")


def check_files():
    if git("diff", "--name-only"):
        raise SystemExit("Unstaged edits detected. Review the exact candidate in an isolated Git index.")
    paths = [Path(p.decode()) for p in git("ls-files", "-z").split(b"\0") if p]
    for path in paths:
        item = ROOT / path
        if (not item.is_file() or item.is_symlink() or not item.resolve().is_relative_to(ROOT)
                or set(path.parts) & {"bin", "obj", "TestResults", ".venv", "__pycache__", ".git"}
                or path.parts[0] in ("runs", "artifacts")
                or item.name.startswith(".env") or item.suffix.lower() in (
                    ".user", ".dll", ".exe", ".pdb", ".gguf", ".nupkg", ".zip", ".pem", ".key", ".pfx", ".pyc")):
            raise SystemExit(f"Unexpected file: {path}")
        if path.parts[0] not in {"third_party"} and item.suffix != ".png":
            if re.search(rb"(?i)\b[A-Z]:[\\/]+(?:Users[\\/]+|LibiCrabot\b|ADEAP(?:Editor)?[\\/])|chatcmpl-[a-zA-Z0-9]{12,}", item.read_bytes()):
                raise SystemExit(f"Machine path or provider request ID: {path}")
    hashes = json.loads((VENDOR / "source-hashes.json").read_bytes())
    actual = {p.relative_to(VENDOR).as_posix(): hashlib.sha256(p.read_bytes()).hexdigest()
              for p in (ROOT / path for path in paths) if p.is_relative_to(VENDOR)
              and (p.suffix in (".cs", ".resx") or "Meta-Schemas" in p.parts or p.name == "LICENSE")}
    if actual != hashes:
        raise SystemExit("Vendored source mismatch")
    notices = (ROOT / "THIRD-PARTY-NOTICES.md").read_text("utf-8")
    dependencies = set()
    for lock in (ROOT / p for p in paths if p.name == "packages.lock.json"):
        for group in json.loads(lock.read_bytes())["dependencies"].values():
            for name, entry in group.items():
                if entry["type"] == "Project":
                    continue
                if name.lower() in DISALLOWED or f"/{name}/{entry['resolved']})" not in notices:
                    raise SystemExit(f"Unapproved package: {name}")
                dependencies.add(name)
    if not dependencies:
        raise SystemExit("Missing .NET lock files")
    pins = set((ROOT / "requirements-lock.txt").read_text().splitlines()[1:])
    if not set((ROOT / "requirements.txt").read_text().splitlines()).issubset(pins):
        raise SystemExit("Stale Python lock")
    for pin in pins:
        if "/" + pin.replace("==", "/") + "/)" not in notices:
            raise SystemExit("Missing Python notice")
    for path in paths:
        if path.suffix != ".md" or path.parts[:2] == ("docs", "spec") or path.parts[0] == "archive":
            continue
        for link in re.findall(r"\]\(([^)\s]+)\)", (ROOT / path).read_text("utf-8")):
            target = link.split("#")[0]
            if target and "://" not in target and not (ROOT / path.parent / target).exists():
                raise SystemExit(f"Broken local link in {path}: {target}")
    print(f"{len(paths)} files, {len(actual)} source hashes, {len(dependencies)} NuGet and {len(pins)} Python packages checked.")


def export():
    # Archive a tree, never a commit. There is no Git author, reflog or commit ID in the export.
    tree = git("write-tree").decode().strip()
    dest = ROOT / "artifacts"
    dest.mkdir(exist_ok=True)
    target = dest / "ADEAP-source.zip"
    with tempfile.TemporaryDirectory(dir=dest) as tmp:
        filename = Path(tmp) / target.name
        git("archive", "--format=zip", "--output", str(filename), tree)
        with zipfile.ZipFile(filename) as archive:
            if archive.comment or any(".git" in Path(n).parts for n in archive.namelist()):
                raise SystemExit("History in source export")
        filename.replace(target)
    digest = hashlib.sha256(target.read_bytes()).hexdigest()
    (dest / "SHA256SUMS").write_text(f"{digest}  {target.name}\n", encoding="ascii")
    print(target.name, digest)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--history", action="store_true", help="Additionally require private GitHub noreply identities")
    parser.add_argument("--source", action="store_true", help="Export the checked index without history")
    args = parser.parse_args()
    if args.history:
        check_history()
    check_files()
    if args.source:
        export()
