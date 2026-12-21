"""Replay negative controls in temporary copies. No model requests and no Unity process."""
import json
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

from compare import compare, commands
from common import child_environment


def main(root, lock):
    frozen=root/"frozen"
    compare(root,lock)
    verifiers=commands(root,lock)
    arms=json.loads((root/"lock.json").read_bytes())["plans"]
    with tempfile.TemporaryDirectory(prefix="adeap-negative-") as folder:
        path=Path(folder)
        shutil.copy2(root/"lock.json",path)
        shutil.copytree(frozen,path/"frozen")
        for arm in arms:
            shutil.copytree(root/arm,path/arm,ignore=shutil.ignore_patterns("project","editor.log"))
        controls=[]
        for arm in arms:
            for target in sorted((path/arm).glob("m*/tool.json")):
                value=json.loads(target.read_bytes())
                if value["before"]!=value["after"] or "saved" in value["output"]:
                    controls.append(("wrong write receipt id",target,"callId","replaced"))
                if "passed" in value["output"] and not any(name=="inverted check" for name,*_ in controls):
                    controls.append(("inverted check",target,"output",{**value["output"],"passed":not value["output"]["passed"]}))
            for workflow in (path/arm).glob("*/workflowReview.json"):
                value=json.loads(workflow.read_bytes())
                if value["reworkRounds"]:
                    controls.append(("hidden rework",workflow,"reworkRounds",0))
        controls.append(("changed role",next(path.glob("*/m01/identity.json")),"snapshotDigest","sha256:"+"0"*64))
        for name,target,key,replacement in controls:
            original=target.read_bytes()
            data=json.loads(original)
            data[key]=replacement
            target.write_text(json.dumps(data),encoding="utf8")
            try:
                for language,command in verifiers.items():
                    proc=subprocess.run([*command,path,lock],capture_output=True,timeout=60,env=child_environment(),cwd=Path(__file__).resolve().parent)
                    if proc.returncode==0:
                        raise AssertionError(f"{language} accepted {name}")
                    if not any(marker in proc.stderr for marker in (b"InvalidDataException", b"inconsistent evidence")):
                        raise RuntimeError(proc.stderr.decode(errors="replace")[-600:])
                print(name,"both rejected inconsistent evidence")
            finally:
                target.write_bytes(original)


if __name__=="__main__":
    main(Path(sys.argv[1]).resolve(),sys.argv[2])
