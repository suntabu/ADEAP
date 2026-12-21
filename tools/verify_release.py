"""Check a complete local ADEAP release directory. Uses the Python standard library only."""
import argparse
import hashlib
import json
from pathlib import Path
import posixpath
import re
from urllib.parse import unquote
import zipfile

EDITOR = "ADEAP-Editor-win-x64"
SOURCE = "ADEAP-source"
EVIDENCE = "ADEAP-Offline-Evidence"
TEAMS = "ADEAP-Team-Templates"
REQUIRED = {
    EDITOR: {"ADEAPEditor.exe", "START-HERE.txt", "Engine/python/python.exe",
             "Examples/catalog.json", "docs/getting-started/README.md", "requirements-lock.txt"},
    SOURCE: {"verify.py", "tools/package_release.py", "docs/spec/protocol.md",
             "runtime/python/VERSION", "docs/spec/schemas/protocol.schema.json"},
    EVIDENCE: {"examples/offline/catalog.json", "examples/offline/README.md"} | {
        f"examples/offline/evidence/{case}/lock.json" for case in ("pass", "fail", "missing", "conflict")},
    TEAMS: {"examples/teams.md", "examples/unity-studio/agent.manifest.json",
            "examples/full-stack/agent.manifest.json"},
}


def digest(file):
    with file.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def check_links(archive):
    """Validate relative file links in the documentation actually shipped to readers."""
    names = set(archive.namelist())
    folders = {p for name in names for p in _parents(name)}
    for name in sorted(names):
        if not name.endswith(".md") or name.startswith(("archive/", "docs/spec/archive/", "third_party/", "Engine/")):
            continue
        text = archive.read(name).decode("utf-8-sig")
        for link in re.findall(r"\]\(([^)\s]+)\)", text):
            path = unquote(link.partition("#")[0])
            if not path or "://" in path or path.startswith("mailto:"):
                continue
            target = posixpath.normpath(posixpath.join(posixpath.dirname(name), path))
            if target not in names and target not in folders:
                raise ValueError(f"Broken packaged link: {name} -> {link}")


def _parents(name):
    while "/" in name:
        name = name.rsplit("/", 1)[0]
        yield name


def check_package(path, kind, version):
    with zipfile.ZipFile(path) as archive:
        names = set(archive.namelist())
        missing = ({"LICENSE", "README.md", "THIRD-PARTY-NOTICES.md"} | REQUIRED[kind]) - names
        if missing or archive.testzip():
            raise ValueError(f"Corrupt or incomplete {path.name}: {sorted(missing)}")
        if version not in archive.read("README.md").decode("utf-8"):
            raise ValueError(f"Missing version in {path.name} README")
        if kind in (TEAMS, EVIDENCE):
            for name in names:
                if name != "LICENSE" and not name.endswith((".md", ".json", ".jsonl")):
                    raise ValueError(f"Unexpected file in a data-only package: {name}")
        if kind == SOURCE and archive.read("runtime/python/VERSION").decode().strip() != version:
            raise ValueError("Source version mismatch")
        check_links(archive)


def verify(folder, commit=None):
    metadata = json.loads((folder / "release.json").read_bytes())
    version = metadata["version"]
    if not re.fullmatch(r"\d+\.\d+\.\d+(?:-[\w.-]+)?", version) or metadata["tag"] != "v" + version:
        raise ValueError("Invalid release version or tag")
    if not re.fullmatch("[0-9a-f]{40,64}", metadata["commit"]) or (commit and metadata["commit"] != commit):
        raise ValueError("Unexpected source commit")
    packages = {f"{kind}-{version}.zip": kind for kind in REQUIRED}
    expected = set(packages) | {"README.md", "release.json"}
    lines = (folder / "SHA256SUMS").read_text("ascii").splitlines()
    hashes = {name: value for value, name in (line.split("  ", 1) for line in lines)}
    if len(lines) != len(expected) or set(hashes) != expected or {p.name for p in folder.glob("*.zip")} != set(packages):
        raise ValueError("Unexpected release inventory")
    for name in sorted(expected):
        if digest(folder / name) != hashes[name]:
            raise ValueError(f"Digest mismatch: {name}")
    guide = (folder / "README.md").read_text("utf8")
    for name, kind in packages.items():
        if name not in guide:
            raise ValueError(f"Release guide omits {name}")
        check_package(folder / name, kind, version)
    with zipfile.ZipFile(folder / f"{SOURCE}-{version}.zip") as source:
        revision = json.loads(source.read("docs/spec/examples/core/spec-revision." + metadata["specRevision"] + ".json"))
        if revision["revision"] != metadata["specRevision"] or revision["protocolVersion"] != metadata["protocolVersion"]:
            raise ValueError("Protocol revision mismatch")
        for kind, prefixes in ((TEAMS, ("examples/full-stack/", "examples/unity-studio/", "examples/teams.md")),
                               (EVIDENCE, ("examples/offline/",))):
            with zipfile.ZipFile(folder / f"{kind}-{version}.zip") as subset:
                paths = {n for n in source.namelist() if n.startswith(prefixes) and not n.endswith("/")}
                if paths != {n for n in subset.namelist() if n.startswith("examples/")} or any(
                        source.read(n) != subset.read(n) for n in paths):
                    raise ValueError(f"{kind} differs from the source package")
    print(f"Verified {version} at {metadata['commit']}: 4 ZIPs, package links, examples and checksums.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("folder", type=Path)
    parser.add_argument("--commit", help="Full Git commit from an independently trusted checkout")
    args = parser.parse_args()
    verify(args.folder, args.commit)
