"""Local host adapters. No member names or dispatch sequencing belong here."""
import os
import shutil
import subprocess
from pathlib import Path
from xml.etree import ElementTree as ET

from common import child_environment, jcs, local, parse, read, require, sha


def check_profile(repo, assets):
    fixture = repo / "examples/unity-cooldown"
    for key, expected in (("project", "project"), ("launcher", "check.ps1"), ("guard", "guard.py")):
        require(local(repo, assets[key], fixture) == fixture / expected, "unknown host resource")
    require(assets["allowedSource"] == "Assets/Scripts/InteractionCooldown.cs", "unsupported write target")


def replace(f, folder, workspace, binding, args, scopes, cfg):
    from guard import bound_code
    name = cfg["host"]["checker"]["allowedSource"]
    require(args["path"] == name and name in scopes, "write outside delegated scope")
    data = bound_code(args["content"])
    (folder/"proposed.cs").write_bytes(data)
    candidate = workspace.with_suffix(".pending")
    candidate.write_bytes(data)
    os.replace(candidate, workspace)
    require(workspace.read_bytes() == data, "write readback mismatch")
    shutil.copyfile(workspace, folder/"after.cs")
    return {"saved":True}


def test(f, folder, workspace, cfg, private=None):
    adapter=cfg["host"]["checker"]
    rule=read(f/"check.json")
    require(sha(f/"check.ps1")==rule["invocation"]["implementationDigest"],"wrong launcher")
    folder.mkdir(exist_ok=True,parents=True)
    project=folder/"project"
    shutil.copytree(f/"project",project)
    target=local(project,adapter["allowedSource"],project)
    shutil.copyfile(workspace,target)
    if private:
        require(Path(private).name == private and private.endswith(".cs"), "invalid independent test name")
        shutil.copyfile(local(f, private, f),project/"Assets/Tests/Editor"/private)
    shutil.copyfile(target,folder/"input.cs")
    xml=folder/"results.xml"
    journal=folder/"process.jsonl"
    with (folder/"launcher.log").open("xb") as log:
        subprocess.run(["pwsh","-NoProfile","-File",f/"check.ps1","-UnityEditorPath",adapter["editor"],
            "-ProjectPath",project,"-ResultsPath",xml,"-LogPath",folder/"editor.log","-TimeoutSeconds",
            str(adapter["timeout"]),"-ProcessReceiptPath",journal],stdout=log,stderr=subprocess.STDOUT,
            env=child_environment(), creationflags=subprocess.CREATE_NO_WINDOW if os.name=="nt" else 0,check=False)
    started,end=map(parse,journal.read_bytes().splitlines())
    require(started["phase"]=="started" and end["phase"]=="completed" and started["pid"]==end["pid"]
            and not end["timedOut"] and sha(target)==sha(workspace)==sha(folder/"input.cs"),"unsettled process")
    for original in (f/"project").rglob("*"):
        if original.is_file() and original.relative_to(f/"project").as_posix()!=adapter["allowedSource"]:
            require(sha(original)==sha(project/original.relative_to(f/"project")),"fixture drift")
    require(xml.exists(),"no NUnit report")
    root=ET.parse(xml).getroot()
    cases=list(root.iter("test-case"))
    names=[case.get("fullname") for case in cases]
    expected=rule["requiredTests"]+([] if not private else cfg["host"]["checker"]["independentTests"])
    require(sorted(names)==sorted(expected),"incorrect test set")
    errors=[case.get("name")+": "+case.findtext("failure/message","unknown").strip()
            for case in cases if case.get("result")!="Passed"]
    ok=(end["exitCode"]==rule["successExitCode"] and root.get("result")=="Passed"
        and not errors and all(n.get("result")=="Passed" for n in root.iter("test-suite")))
    return dict(passed=ok,diagnostic="; ".join(errors)[:1200] if errors else root.get("result"))


def invoke(f, folder, workspace, tool, args, scopes, cfg):
    binding=cfg["host"]["toolBindings"][tool["toolId"]]
    require(tool["digest"]==sha(Path(__file__)) and all(binding[k]==tool[k] for k in
        ("resourceId","version","modelName")),"unrecognized binding")
    if binding["operation"]=="replace" and tool["access"]=="write":
        return replace(f, folder, workspace, binding, args, scopes, cfg)
    if binding["operation"]=="check" and tool["access"]=="read" and not args:
        return test(f, folder, workspace, cfg)
    raise ValueError("unsupported tool operation")
