"""Unity cooldown bindings for the generic runner. No task scheduling or scoring policy."""

import os
import shutil
import sys
import time
from contextlib import contextmanager
from pathlib import Path
from tempfile import TemporaryDirectory

from common import read, require, save, sha

from adapters.unity import resources


@contextmanager
def scratch():
    directory = TemporaryDirectory()
    try:
        yield directory.name
    finally:
        # On Windows an editor helper can keep the log open after the test process exits.
        # Cleanup cannot invalidate evidence already copied into the case directory.
        for delay in (0, 0.1, 0.4, 1.0):
            time.sleep(delay)
            try:
                directory.cleanup()
                break
            except PermissionError as error:
                print(f"Temporary test directory cleanup: {error}", file=sys.stderr)


def register(host):
    here = Path(__file__).resolve().parent
    runtime = here.parents[1]
    repo = runtime.parents[1]
    fixture = repo / "examples/unity-cooldown"
    config = read(runtime / "independent.json")
    checker = config["host"]["checker"]
    resources.check_profile(repo, checker)
    source = checker["allowedSource"]
    editor = Path(os.environ["ADEAP_UNITY_EDITOR"]).resolve(strict=True)
    checker["editor"] = str(editor)
    inputs = [runtime / "independent.json", here / "resources.py", fixture / "guard.py", fixture / "check.ps1"]
    for section in ("Assets", "ProjectSettings", "Packages"):
        inputs.extend(p for p in (fixture / "project" / section).rglob("*") if p.is_file())
    for item in inputs:
        host.dependency(item.relative_to(repo).as_posix(), item)
    host.dependency("editor", editor)
    namespace = {}
    exec(compile((fixture / "guard.py").read_bytes(), "guard.py", "exec"), namespace)
    guard = namespace["bound_code"]

    def edit(args, files, evidence):
        require(args["path"] == source, "unexpected source")
        candidate = guard(args["content"])
        (evidence / "proposed.cs").write_bytes(candidate)
        return {"saved": True}, {source: candidate.decode("utf-8")}

    def observe(artifacts, evidence):
        if source not in artifacts:
            return dict(passed=False, diagnostic="No candidate")
        with scratch() as tmp:
            root = Path(tmp)
            for section in ("Assets", "ProjectSettings", "Packages"):
                shutil.copytree(fixture / "project" / section, root / "project" / section)
            shutil.copyfile(fixture / "check.ps1", root / "check.ps1")
            save(
                root / "check.json",
                dict(
                    invocation=dict(implementationDigest=sha(root / "check.ps1")),
                    successExitCode=0,
                    requiredTests=checker["tests"],
                ),
            )
            candidate = root / "candidate.cs"
            candidate.write_bytes(guard(artifacts[source]))
            output = root / "output"
            try:
                return resources.test(root, output, candidate, config)
            finally:
                for path in output.glob("*"):
                    if path.is_file():
                        shutil.copyfile(path, evidence / path.name)

    host.tool("urn:example:tool:edit-project", "edit_project", "write", edit)
    host.checker("editmode", observe)
