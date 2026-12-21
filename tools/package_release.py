"""Build a local release from one clean Git commit. Does not publish or create a tag."""
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import zipfile
import xml.etree.ElementTree as ET

from release_check import git
from verify_release import EDITOR, EVIDENCE, SOURCE, TEAMS, digest, verify

ROOT = Path(__file__).resolve().parents[1]
OUT = ROOT / "artifacts"


def clean_commit():
    if git("status", "--porcelain", "--untracked-files=normal"):
        raise ValueError("Build releases from a clean checkout. Commit reviewed files first.")
    return git("rev-parse", "HEAD").decode().strip()


def subset(source, folder, kind, version, prefixes, help_text):
    with zipfile.ZipFile(folder / f"{kind}-{version}.zip", "w", zipfile.ZIP_DEFLATED) as out:
        out.writestr("LICENSE", source.read("LICENSE"))
        out.writestr("THIRD-PARTY-NOTICES.md", (
            "# Data package · 数据包\n\n"
            "These ADEAP examples are distributed under [Apache-2.0](LICENSE). "
            "No runtime, model, plugins or third-party libraries are shipped here. "
            "See the separate editor or source distribution for its dependency notices.\n\n"
            "　　本包仅含 ADEAP 示例及说明。运行环境和依赖许可随对应的编辑器或源码包提供。\n"))
        out.writestr("README.md", f"# {kind} · {version}\n\n" + help_text)
        for file in sorted(source.namelist()):
            if not file.endswith("/") and file.startswith(prefixes):
                out.writestr(file, source.read(file))


def assemble(staging, source, version, commit):
    with zipfile.ZipFile(source) as archive:
        checkout = staging / "source"
        archive.extractall(checkout)
        subset(archive, staging, TEAMS, version, ("examples/full-stack/", "examples/unity-studio/", "examples/teams.md"),
               f"""　　**团队模板，仅含数据。** 直接阅读[全栈与 Unity 团队说明](examples/teams.md)。用同版本独立编辑器的「打开 Agent」选择团队目录下的 `agent.manifest.json` 来查看定义和快照。保留整个目录及相对路径。实际评测请从编辑器首页打开内置开发项目，配置可信的本地模型。模板本身不授予工具权限。

**Templates only.** Open [the team guide](examples/teams.md) or inspect a manifest in ADEAP Editor {version}. Use a built-in development project and a trusted local model to evaluate. Output consists of proposals and snippets. These checks do not compile an application.
""")
        subset(archive, staging, EVIDENCE, version, ("examples/offline/",),
               f"""　　**离线证据，仅含数据。** 从[四组模拟订单](examples/offline/README.md)或[目录清单](examples/offline/catalog.json)开始。要直接体验，请另下 `{EDITOR}-{version}.zip`，首页已内置相同案例。要核验本包中的实际文件，请在同版本源码目录执行说明中的命令，把 `$root` 指向本包的 `examples/offline`，并使用另行保管的可信清单。

**Evidence only.** See [records and expected verdicts](examples/offline/README.md). The separate Windows editor includes the same examples. To replay these files, use the matching source checkout and a separately trusted catalog. No executable or model is included.
""")

    cache = ROOT / "runs/portable-cache"
    if cache.is_dir():
        shutil.copytree(cache, checkout / "runs/portable-cache")
    subprocess.run([sys.executable, "-B", "tools/package_editor.py"], cwd=checkout, check=True)
    shutil.copyfile(checkout / "artifacts" / f"{EDITOR}.zip", staging / f"{EDITOR}-{version}.zip")
    shutil.copyfile(source, staging / f"{SOURCE}-{version}.zip")

    core = checkout / "docs/spec/examples/core"
    support = json.loads((core / "support.json").read_bytes())
    spec = json.loads((core / support["spec"]["uri"]).read_bytes())
    metadata = dict(version=version, tag="v" + version, commit=commit,
                    protocolVersion=spec["protocolVersion"], specRevision=spec["revision"])
    (staging / "release.json").write_bytes((json.dumps(metadata, indent=2) + "\n").encode())
    guide = (checkout / "docs/distribution.md").read_text("utf8")
    (staging / "README.md").write_bytes((guide + f"\nGit commit · `{commit}`\n").encode())
    files = sorted(staging.glob("*.zip")) + [staging / "release.json", staging / "README.md"]
    sums = "".join(f"{digest(f)}  {f.name}\n" for f in files)
    (staging / "SHA256SUMS").write_bytes(sums.encode("ascii"))
    verify(staging, commit)
    if clean_commit() != commit:
        raise ValueError("Source commit changed while building")
    return files + [staging / "SHA256SUMS"]


def main():
    commit = clean_commit()
    version = (ROOT / "runtime/python/VERSION").read_text().strip()
    for component in ["ADEAPEditor.Desktop", "ADEAPEditor.Core"]:
        project = ROOT / "editor/src" / component / (component + ".csproj")
        if ET.parse(project).findtext(".//Version") != version:
            raise ValueError("Component version mismatch")
    if version not in (ROOT / "editor/START-HERE.txt").read_text(encoding="utf8").splitlines()[0]:
        raise ValueError("Editor version mismatch")
    subprocess.run([sys.executable, "-B", "tools/release_check.py", "--source"], cwd=ROOT, check=True)
    target = OUT / version
    with tempfile.TemporaryDirectory(dir=OUT) as stage:
        staging = Path(stage)
        files = assemble(staging, OUT / "ADEAP-source.zip", version, commit)
        target.mkdir(exist_ok=True)
        if {p.name for p in target.iterdir()} - {f.name for f in files}:
            raise ValueError("Unexpected files in release directory. Use a new checkout.")
        for file in files:
            file.replace(target / file.name)
    print("Local candidate:", target)
    print((target / "SHA256SUMS").read_text("ascii"))


if __name__ == "__main__":
    main()
