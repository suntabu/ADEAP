"""Build and verify the Windows x64 standalone editor without modifying checkout locks."""

import hashlib
import json
import os
import re
from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
import zipfile

ROOT = Path(__file__).resolve().parents[1]
PROJECT = Path("editor/src/ADEAPEditor.Desktop")
ARTIFACTS = ROOT / "artifacts"
NAME = "ADEAP-Editor-win-x64"
EXE = "ADEAPEditor.exe"


def stage_help(output):
    """Use one guide for source, standalone README and illustrated in-package help."""
    guide = (ROOT / "docs/getting-started/README.md").read_text(encoding="utf8")
    guide = guide.split('<a id="source">')[0] + "## English" + guide.split("## English", 1)[1]
    guide = re.sub(r"本地打包后文件位于 .*?环境准备\]\(#source\)。", "", guide)
    guide = re.sub(r" · \[支持范围\].*", "", guide)
    guide = guide.replace(" [See support](../reference/support.md).", "")
    overview = ("ADEAP Editor · Windows x64 · " + (ROOT / "runtime/python/VERSION").read_text().strip()
                + "\n\n解压后打开 docs/getting-started/README.md 查看图文教程。"
                  " The illustrated guide is inside the ZIP.\n\n")
    plain = overview + re.sub(r"!\[.*?\]\(.*?\)\n", "", guide)
    for target, text in (("README.md", plain), ("README.zh-CN.md", plain),
                         ("docs/getting-started/README.md", guide)):
        dest = output / target
        dest.parent.mkdir(parents=True, exist_ok=True)
        dest.write_bytes(text.encode("utf8"))
        for link in re.findall(r"\]\(([^)]+)\)", text):
            if link.startswith("#"):
                continue
            item = (dest.parent / link).resolve()
            if not item.is_relative_to(output.resolve() / "docs/media") or item.suffix != ".png":
                raise ValueError("Unavailable offline guide link: " + link)
            item.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(ROOT / item.relative_to(output.resolve()), item)


def stage_engine(src, output):
    """Assemble a closed set of host inputs. Only the packager downloads dependencies."""
    import urllib.request

    engine = output / "Engine"
    python = engine / "python"
    cache = ROOT / "runs/portable-cache"
    cache.mkdir(exist_ok=True, parents=True)
    pins = json.loads((ROOT / "tools/portable-runtime.lock.json").read_bytes())
    wheels = {name.split("-")[0].replace("_", "-") + "==" + name.split("-")[1]
              for name in pins if name.endswith(".whl")}
    if wheels != {x for x in (ROOT / "requirements-lock.txt").read_text().splitlines() if x and not x.startswith("#")}:
        raise ValueError("Python dependency drift")
    for filename, pin in pins.items():
        path = cache / filename
        if not path.exists():
            with urllib.request.urlopen(pin["url"], timeout=90) as response:
                data = response.read()
            if hashlib.sha256(data).hexdigest() != pin["sha256"]:
                raise ValueError("Download mismatch: " + filename)
            path.write_bytes(data)
        if hashlib.sha256(path.read_bytes()).hexdigest() != pin["sha256"]:
            raise ValueError("Cached runtime mismatch: " + filename)
        with zipfile.ZipFile(path) as archive:
            archive.extractall(python / "Lib" if filename.endswith(".whl") else python)
    (python / "python314._pth").write_bytes(b"python314.zip\n.\nLib\n")
    if not (python / "LICENSE.txt").is_file():
        raise ValueError("Missing Python license")

    files = [
        "docs/spec/protocol.md", "docs/spec/schemas/protocol.schema.json", "runtime/observers.json",
        "examples/delivery.py", "examples/delivery.json", "examples/fulfillment/tools.py",
        "examples/unity-cooldown/team-suite.json", "examples/unity-cooldown/guard.py",
        "examples/unity-cooldown/check.ps1",
    ]
    for name in ("common.py", "starter.py", "runner.py", "candidates.py", "development.py", "development_runner.py",
                 "development-profiles.json", "publication.py", "task_compare.py", "compare.py", "independent.json",
                 "adapters/unity/tools.py", "adapters/unity/resources.py"):
        files.append("runtime/python/" + name)
    for folder, pattern in [
        ("runtime/python/core", "*.py"), ("docs/spec/examples/core", "**/*.json"),
        ("examples/fulfillment", "**/*.json"), ("examples/full-stack", "**/*.json"),
        ("examples/unity-studio", "**/*.json"),
    ]:
        files.extend(path.relative_to(ROOT) for path in (ROOT / folder).glob(pattern)
                     if not any(part.startswith(".") for part in path.relative_to(ROOT).parts))
    for section in ("Assets", "Packages", "ProjectSettings"):
        folder = ROOT / "examples/unity-cooldown/project" / section
        files.extend(f.relative_to(ROOT) for f in folder.rglob("*") if f.is_file())
    for file in files:
        target = engine / file
        target.parent.mkdir(exist_ok=True, parents=True)
        shutil.copyfile(ROOT / file, target)
    inventory = {f.relative_to(engine).as_posix(): hashlib.sha256(f.read_bytes()).hexdigest()
                 for f in sorted(engine.rglob("*")) if f.is_file()}
    (src / PROJECT / "engine-hashes.json").write_bytes(json.dumps(inventory, sort_keys=True).encode())


def build(src, output):
    # Publish needs RID-specific restore and lock data. Keep it separate from the source build.
    for item in (
        "editor/src",
        "runtime/csharp",
        "docs/spec/examples/core",
        "examples/offline",
        "examples/fulfillment",
        "examples/full-stack",
        "examples/unity-studio",
        "docs/spec/schemas",
        "third_party/json-everything",
        "evaluation/independent/CSharp",
    ):
        shutil.copytree(
            ROOT / item, src / item, ignore=shutil.ignore_patterns("obj", "bin", "__pycache__", ".idea")
        )
    for item in (
        "runtime/python/development-profiles.json",
        "runtime/observers.json",
        "Directory.Build.props",
        "global.json",
        "NuGet.Config",
    ):
        (src / item).parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(ROOT / item, src / item)
    stage_engine(src, output)
    subprocess.run(
        [
            "dotnet",
            "publish",
            PROJECT,
            "--disable-build-servers",
            "-nodeReuse:false",
            "-c",
            "Release",
            "-r",
            "win-x64",
            "--self-contained",
            "true",
            "-p:AdeapPortable=true",
            "-p:PublishSingleFile=true",
            "-p:IncludeNativeLibrariesForSelfExtract=true",
            "-p:PublishTrimmed=false",
            "-p:EnableCompressionInSingleFile=true",
            "-p:DebugType=None",
            "-p:DebugSymbols=false",
            "-p:PathMap=" + str(src) + "=/_/",
            "-o",
            output,
        ],
        cwd=src,
        check=True,
    )
    (output / "ADEAPEditor.Desktop.exe").rename(output / EXE)
    # Third-party native assets sometimes include symbol files even with DebugSymbols disabled.
    for symbol in output.glob("*.pdb"):
        symbol.unlink()
    for path in output.rglob("*"):
        if path.is_file() and path != output / EXE and path.relative_to(output).parts[0] not in ("Examples", "Engine"):
            raise ValueError(f"Unexpected published file {path.name}")
    for name in ("LICENSE", "THIRD-PARTY-NOTICES.md", "requirements-lock.txt"):
        shutil.copyfile(ROOT / name, output / name)
    stage_help(output)
    shutil.copyfile(ROOT / "editor/START-HERE.txt", output / "START-HERE.txt")
    (output / "tools").mkdir()
    shutil.copyfile(ROOT / "tools/portable-runtime.lock.json", output / "tools/portable-runtime.lock.json")
    shutil.copytree(ROOT / "third_party/notices", output / "third_party/notices")
    vendor = output / "third_party/json-everything"
    vendor.mkdir()
    for f in ("LICENSE", "README.md", "sources.json"):
        shutil.copyfile(ROOT / "third_party/json-everything" / f, vendor / f)
    assets = json.loads((src / PROJECT / "obj/project.assets.json").read_bytes())
    packages = [Path(p) for p in assets["packageFolders"]]
    dependencies = assets["targets"]["net10.0/win-x64"]
    locked = json.loads((ROOT / PROJECT / "packages.lock.json").read_bytes())["dependencies"]["net10.0"]
    for name, data in dependencies.items():
        if data["type"] != "package":
            continue
        key, version = name.rsplit("/", 1)
        if key == "Microsoft.NET.ILLink.Tasks":
            continue
        if (
            locked[key]["resolved"] != version
            or locked[key]["contentHash"] != assets["libraries"][name]["sha512"]
        ):
            raise ValueError("Dependency drift: " + name)
    packs = assets["project"]["frameworks"]["net10.0"]["downloadDependencies"]
    folder = next(item for item in packs if item["name"].lower() == "microsoft.netcore.app.runtime.win-x64")
    version = folder["version"].strip("[]").split(",")[0]
    runtime = next(
        p / "microsoft.netcore.app.runtime.win-x64" / version
        for p in packages
        if (p / "microsoft.netcore.app.runtime.win-x64" / version).is_dir()
    )
    target = output / "third_party" / ("Microsoft.NETCore.App-" + version)
    target.mkdir()
    for f in ("LICENSE.TXT", "THIRD-PARTY-NOTICES.TXT"):
        shutil.copyfile(runtime / f, target / f)
    return version


def smoke(directory):
    for file in ["README.md", "README.zh-CN.md", "docs/getting-started/README.md"]:
        text = (directory / file).read_text(encoding="utf8")
        if "清空重建" not in text or "Start over" not in text or "#source" in text:
            raise ValueError("Incomplete offline guide: " + file)
    env = {
        k: os.environ[k]
        for k in ("SYSTEMROOT", "WINDIR", "TEMP", "TMP", "USERPROFILE", "LOCALAPPDATA", "APPDATA")
        if k in os.environ
    }
    (directory.parent / "local-data").mkdir(exist_ok=True)
    env.update(
        LOCALAPPDATA=str(directory.parent / "local-data"),
        PATH=str(Path(os.environ["SYSTEMROOT"]) / "System32"),
        DOTNET_MULTILEVEL_LOOKUP="0",
        DOTNET_ROOT=str(directory / "no-system-dotnet"),
        DOTNET_BUNDLE_EXTRACT_BASE_DIR=str(directory.parent / "bundle"),
    )
    subprocess.run([directory / EXE, "--check-offline"], env=env, cwd=directory.parent, timeout=90, check=True)
    check = subprocess.run([directory / EXE, "--check-engine"], env=env, cwd=directory.parent, timeout=240,
                           capture_output=True)
    if check.returncode:
        raise ValueError(f"Standalone engine {check.returncode}: {check.stderr.decode('utf-8', 'replace')}")
    # An unexpected import alongside installed modules must prevent Python from starting.
    unknown = directory / "Engine/runtime/python/unexpected.py"
    unknown.write_bytes(b"# unregistered")
    result = subprocess.run([directory / EXE, "--check-engine"], env=env, cwd=directory.parent,
                            capture_output=True, timeout=90)
    if result.returncode != 8 or b"engine_integrity" not in result.stderr:
        raise ValueError("Unexpected engine file accepted")
    # Removing a required file from the extracted test copy must break the self-test.
    path = directory / "Examples/evidence/pass/work/case-0/step-0/m01/tool.json"
    path.unlink()
    result = subprocess.run([directory / EXE, "--check-offline"], env=env, cwd=directory.parent, timeout=90)
    if result.returncode != 3:
        raise ValueError("Incomplete evidence was not detected")


def main():
    if os.name != "nt":
        raise SystemExit("Package and test on Windows x64.")
    ARTIFACTS.mkdir(exist_ok=True)
    scratch = ROOT / "runs"
    scratch.mkdir(exist_ok=True)
    # Some Windows build workers briefly keep their working directory open after publishing.
    with TemporaryDirectory(dir=scratch, prefix="editor-stage-", ignore_cleanup_errors=True) as tmp:
        work = Path(tmp)
        package = work / NAME
        runtime = build(work / "src", package)
        zip_path = work / (NAME + ".zip")
        with zipfile.ZipFile(zip_path, "w", zipfile.ZIP_DEFLATED, compresslevel=5) as archive:
            for file in sorted(package.rglob("*")):
                if file.is_file():
                    archive.write(file, file.relative_to(package))
        with zipfile.ZipFile(zip_path) as archive:
            installed = work / "解压 测试"
            archive.extractall(installed)
        smoke(installed)
        digest = hashlib.sha256(zip_path.read_bytes()).hexdigest()
        target = ARTIFACTS / zip_path.name
        zip_path.replace(target)
        target.with_suffix(".zip.sha256").write_text(f"{digest}  {target.name}\n", encoding="ascii")
        print(f"Verified .NET {runtime} standalone package: {target.name} {digest}")
    if work.exists():
        print(f"Warning: a build worker still holds temporary files under {work}")


if __name__ == "__main__":
    main()
