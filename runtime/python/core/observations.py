"""Data-only public checks. No model calls, plugin imports or executable paths from a run."""

from datetime import datetime
from functools import cache
from pathlib import Path
from xml.etree import ElementTree as ET

from common import jcs, parse, read, require, sha


def _process(folder):
    start, end = map(parse, (folder / "process.jsonl").read_bytes().splitlines())
    require(
        start["phase"] == "started"
        and end["phase"] == "completed"
        and end["timedOut"] is False
        and type(start["pid"]) is int
        and type(end["pid"]) is int
        and start["pid"] == end["pid"] > 0
        and start["startedAt"] == end["startedAt"]
        and type(end["exitCode"]) is int
        and end["exitCode"] in (0, 2),
        "invalid test process",
    )
    times = [start["startedAt"], end["completedAt"]]
    require(
        all(t.endswith("Z") for t in times)
        and datetime.fromisoformat(times[0]) <= datetime.fromisoformat(times[1]),
        "invalid process times",
    )
    return end


def _nunit(folder, profile, lock, artifacts, seen):
    require(lock["plugins"][profile["fixture"]] == profile["fixtureDigest"], "unrecognized fixture")
    source = artifacts.get(profile["source"])
    if source is None and profile["source"] not in artifacts:
        require(
            not any((folder / f).exists() for f in ("input.cs", "process.jsonl", "results.xml")),
            "unexpected test",
        )
        return dict(passed=False, diagnostic="No candidate"), dict(tests={})
    require(
        isinstance(source, str) and source.encode() == (folder / "input.cs").read_bytes(), "wrong tested source"
    )
    end = _process(folder)
    invocation = end["pid"], end["startedAt"]
    require(invocation not in seen, "reused process")
    seen.add(invocation)
    raw = (folder / "results.xml").read_bytes()
    require(len(raw) <= 8 * 1024 * 1024, "oversized test report")
    text = raw.decode("utf-8-sig")
    require("<!DOCTYPE" not in text and "\x00" not in text, "invalid XML")
    try:
        root = ET.fromstring(text)
    except ET.ParseError as error:
        raise ValueError("invalid NUnit report") from error
    require(root.tag == "test-run" and len(list(root.iter("test-run"))) == 1, "wrong NUnit root")
    suites = list(root.iter("test-suite"))
    assemblies = [s for s in suites if s.get("type") == "Assembly"]
    require(len(assemblies) == 1, "unexpected assemblies")
    (pid,) = assemblies[0].findall("properties/property[@name='_PID']")
    require(
        pid.get("value") == str(end["pid"])
        and root.find(".//properties/property[@name='platform'][@value='EditMode']") is not None,
        "unrelated NUnit process",
    )
    first, last = (
        datetime.strptime(root.attrib[key], "%Y-%m-%d %H:%M:%SZ") for key in ("start-time", "end-time")
    )
    require(
        datetime.fromisoformat(end["startedAt"]).replace(tzinfo=None, microsecond=0)
        <= first
        <= last
        <= datetime.fromisoformat(end["completedAt"]).replace(tzinfo=None),
        "test outside process",
    )
    cases = list(root.iter("test-case"))
    require(
        cases == list(assemblies[0].iter("test-case"))
        and sorted(c.attrib["fullname"] for c in cases) == sorted(profile["tests"]),
        "wrong test set",
    )
    errors = []
    for case in cases:
        name, status = case.attrib["fullname"], case.attrib["result"]
        require(
            status in ("Passed", "Failed")
            and name.rsplit(".", 1)[-1] == case.attrib["name"]
            and (status != "Passed" or case.find("failure") is None and not case.get("label")),
            "invalid case",
        )
        if status == "Failed":
            errors.append(case.attrib["name"] + ": " + case.findtext("failure/message", "unknown").strip())
    for node in [root, *suites]:
        leaves = list(node.iter("test-case"))
        failed = sum(c.get("result") == "Failed" for c in leaves)
        counts = dict(
            testcasecount=len(leaves),
            total=len(leaves),
            passed=len(leaves) - failed,
            failed=failed,
            inconclusive=0,
            skipped=0,
        )
        status = node.attrib["result"]
        require(
            leaves
            and all(node.get(k) == str(v) for k, v in counts.items())
            and status in ("Passed", "Failed", "Failed(Child)")
            and (status != "Passed" or not failed and node.find("failure") is None and not node.get("label")),
            "inconsistent NUnit counts or status",
        )
    passed = all(n.get("result") == "Passed" for n in [root, *suites, *cases])
    require(passed == (end["exitCode"] == 0), "contradictory process and tests")
    diagnostic = "; ".join(errors)[:1200] if errors else root.attrib["result"]
    return dict(passed=passed, diagnostic=diagnostic), dict(
        pid=end["pid"],
        exitCode=end["exitCode"],
        sourceDigest=sha(folder / "input.cs"),
        xmlDigest=sha(folder / "results.xml"),
        tests={c.attrib["fullname"]: c.attrib["result"] for c in cases},
    )


@cache
def _profiles():
    return read(Path(__file__).resolve().parents[2] / "observers.json")


def derive(spec, folder, lock, artifacts, seen):
    # Shared constants are installed with the verifiers. The frozen suite can only select a known profile.
    profile = _profiles()[spec["observer"]]
    kind = profile["type"]
    if kind == "nunit-editmode":
        observation, facts = _nunit(folder, profile, lock, artifacts, seen)
    elif kind == "linked-strings":
        values = [artifacts.get(p, {}).get(profile["key"]) for p in profile["documents"]]
        require(all(v is None or isinstance(v, str) for v in values), "invalid record key")
        observation = dict(linked=bool(values[0]) and len(set(values)) == 1)
        facts = dict(keys=values)
    elif kind == "all-equal":
        require(spec.get("value") is not None, "expected a non-null value")
        observation = dict(ok=all(jcs(v) == jcs(spec["value"]) for v in artifacts.values()))
        facts = {}
    else:
        raise ValueError("unsupported observer")
    return observation, dict(observer=spec["observer"], profileDigest=jcs(profile), **facts)
