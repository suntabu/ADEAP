"""Regenerate single-fault coordination vectors in isolation and check both implementations."""
import argparse
from collections import Counter
from copy import deepcopy
import json
import re
from pathlib import Path
import shutil
import subprocess
import sys
from tempfile import TemporaryDirectory

from jsonschema import ValidationError
from verify_adeap_coordination import Artifacts, VECTORS
from verify_adeap_documents import digest, parse


def read(path):
    return parse(path.read_text(encoding="utf-8"))


def save(path, value):
    path.write_bytes((json.dumps(value, ensure_ascii=False, indent=2) + "\n").encode())


def schema_checks(core):
    artifacts = Artifacts(core)
    day = read(core / "coordination/day.record.json")
    artifacts.validate("SuperAgentWorkflowRequest", day["clarification"])
    artifacts.validate("SuperAgentWorkflowRequest", day["adopted"])
    # Unseen applications have no decision. A decided application needs the presentation time.
    histories = day["daily"]["approvals"]
    artifacts.validate("ApprovalHistory", histories[3])
    unseen = deepcopy(histories[0])
    del unseen["shownMs"]
    pending = {key: value for key, value in histories[3].items() if key != "endedMs"}
    pending["state"] = "pending"
    artifacts.validate("ApprovalHistory", pending)
    for invalid in (unseen, dict(pending, decision="approve")):
        try:
            artifacts.validate("ApprovalHistory", invalid)
        except ValidationError:
            continue
        raise AssertionError("Accepted an unseen decision or pending grant with a decision")
    for field in ("requirements", "acceptanceRule"):
        invalid = deepcopy(day["adopted"])
        del invalid[field]
        try:
            artifacts.validate("SuperAgentWorkflowRequest", invalid)
        except ValidationError:
            continue
        raise AssertionError(f"ready request missing {field}")
    for kind, name in [("AgentDefinition", "agent.definition.json"), ("AgentSnapshot", "snapshot.v1.json")]:
        agent = read(core / "agents/unity-control" / name)
        developer = read(core / "agents/developer" / name)
        def settings(document):
            return document if kind == "AgentDefinition" else document["effectiveConfiguration"]["settings"]

        test = settings(agent)
        test["tools"] = settings(developer)["tools"]
        for access in ("read", "write"):
            test["tools"][0]["access"] = access
            try:
                artifacts.validate(kind, agent)
            except ValidationError:
                if access == "read":
                    raise
            else:
                if access == "write":
                    raise AssertionError(f"{kind} accepted a business writer")


def vectors(core):
    source = core / "coordination"
    case = next(x for x in read(source / "vectors.json")["vectors"] if x["id"] == "unity-control")
    sample = read(source / case["record"]["uri"])
    snapshot = read(core / "agents/unity-control/snapshot.v1.json")
    cases = []

    def add(name, mutate, expected="fail", *, trust=True, configure=None, pin=True):
        record, vector = deepcopy(sample), deepcopy(case)
        if configure:
            snap = deepcopy(snapshot)
            configure(snap["effectiveConfiguration"]["settings"])
            save(core / f"agents/unity-control/{name}.json", snap)
            record["snapshot"] = dict(uri=f"../../agents/unity-control/{name}.json", digest=digest(snap))
            vector["controlSnapshotDigest"] = digest(snap)
        if not pin:
            del vector["controlSnapshotDigest"]
        mutate(record, record["control"])
        ref = dict(uri=f"records/{name}.json", digest=digest(record))
        save(source / ref["uri"], record)
        vector.update(id=name, record=ref, expected=expected)
        vector["trustedObservationDigests"].remove(digest(sample))
        if trust:
            vector["trustedObservationDigests"].append(ref["digest"])
        cases.append(vector)

    def same(record, control):
        pass

    def extra(**values):
        def append(record, control):
            op = dict(afterSeq=17, instanceId="host-2", epoch=2)
            control["operations"].append({**op, **values})
        return append

    missing = "insufficient_evidence"
    add("boundary-stop", same, "pass")
    add("untrusted-clock", same, missing, trust=False)
    add("unregistered-policy", same, missing, pin=False)
    add("missing-control", lambda r, c: r.pop("control"), missing)
    add("partial-scope", lambda r, c: c.update(scopeComplete=False), missing)
    add("missing-epoch", lambda r, c: c["epochs"].pop(1), missing)
    add("missing-tick", lambda r, c: c["ticks"].pop(8), missing)
    add("dispatch-after-start", lambda r, c: c["operations"][1].update(afterSeq=13))
    add("old-instance", lambda r, c: c["operations"][1].update(instanceId="host-1", epoch=1))
    add("parallel-owner", lambda r, c: c["ticks"][12].update(instanceId="rival"))
    add("epoch-reuse", lambda r, c: c["epochs"][2].update(epoch=2))
    add("double-dispatch", extra(afterSeq=12, kind="dispatch", actionId="start-b"))
    add("write", extra(kind="businessWrite"))
    add("submit", extra(kind="submit"))
    add("delegation-disabled", extra(kind="delegate", depth=1, approvalRef="approval"))
    add("onward-delegation", extra(kind="delegate", depth=2, approvalRef="approval"))
    add("write-binding", same, configure=lambda cfg: cfg.update(tools=read(
        core / "agents/developer/snapshot.v1.json")["effectiveConfiguration"]["settings"]["tools"]))
    add("invalid-payload", lambda r, c: r["trace"][4]["event"]["content"].update(request=False))
    add("extra-field", lambda r, c: r["trace"][4]["event"]["content"].update(extra="x"))
    add("unknown-event", lambda r, c: r["trace"][4]["event"].update(eventType="other"))
    add("short-retention", lambda r, c: c["ticks"][4].update(retainUntilMs=60499))
    add("missing-retention", lambda r, c: c["ticks"][4].pop("retainUntilMs"), missing)
    add("duplicate-rebound", lambda r, c: r["trace"][11]["action"].update(actionId="new-start"))
    add("resource-conflict", lambda r, c: c["resources"][1].update(resourceIds=c["resources"][0]["resourceIds"]))
    add("resource-missing", lambda r, c: c["resources"].pop(), missing)
    add("stop-late", lambda r, c: c["stops"][0].update(stoppedAtMs=1901))
    add("release-before-settlement", lambda r, c: c["stops"][0].update(releasedAtMs=1949))
    add("missing-stop", lambda r, c: c["stops"].clear(), missing)
    add("missing-dispatch", lambda r, c: c["operations"].pop(), missing)
    add("clock-regression", lambda r, c: c["ticks"][16].update(atMs=1599))
    def capacity_one(cfg):
        cfg["parameters"]["maxPendingActions"] = 1

    def one_hop(cfg):
        params = cfg["parameters"]
        params["controlPolicy"]["maxDelegationDepth"] = 1
        params["hostAccess"] = read(core / "agents/personal-coordinator/agent.definition.json")["parameters"]["hostAccess"]
        params["workflow"] = {"conversationOperations": ["splitConversation"], "memoryPolicies": []}

    def running_late(record, control):
        control["stops"] = [dict(actionId="cancel-a", runningAtMs=1901)]

    def late_dispatch(record, control):
        control["operations"][0].update(afterSeq=17, epoch=2, instanceId="host-2")
        control["operations"].reverse()

    add("user-as-worker", lambda r, c: c["ticks"][4].update(sourceCategory="worker"))
    add("unknown-category", lambda r, c: c["ticks"][4].pop("sourceCategory"), missing)
    add("still-running", running_late)
    add("dispatch-after-cancel", late_dispatch)
    add("missing-settlement", lambda r, c: c["stops"][0].pop("settledAtMs"), missing)
    add("missing-release", lambda r, c: c["stops"][0].pop("releasedAtMs"), missing)
    add("one-hop", extra(kind="delegate", depth=1, approvalRef="approval-1"), "pass", configure=one_hop)
    add("two-hops", extra(kind="delegate", depth=2, approvalRef="approval-1"), configure=one_hop)
    add("missing-approval", extra(kind="delegate", depth=1), missing, configure=one_hop)
    add("cancel-bypasses-full-queue", same, "pass", configure=capacity_one)
    def message_batch(record, control, order, malformed=False):
        def append(**row):
            seq = len(record["trace"]) + 1
            record["trace"].append({"seq": seq, **row})
            tick = dict(seq=seq, atMs=seq * 100, epoch=3, instanceId="host-3")
            if row["kind"] == "decision":
                tick.update(sourceCategory="user", retainUntilMs=seq * 100 + 60000)
            control["ticks"].append(tick)
            record["coverage"]["throughSeq"] = seq
            control["throughMs"] = tick["atMs"]

        append(kind="grant", principalId="alice", actionKind="reply", resourceId="alice", allowed=True)
        for name in ("x", "y"):
            event = deepcopy(record["trace"][4]["event"])
            event.update(eventId=name, content={"request": 42 if malformed else name})
            action = dict(actionId=name, kind="reply", audienceId="alice", message=name)
            append(kind="decision", event=event, action=action, status="denied" if malformed else "accepted")
        # Revoke before apply. Both pending actions must still receive final decisions in FIFO order.
        append(kind="grant", principalId="alice", actionKind="reply", resourceId="alice", allowed=False)
        for name in order:
            append(kind="apply", actionId=name, audienceId="alice", status="denied")

    add("malformed-denied", lambda r, c: message_batch(r, c, "", True), "pass")
    add("normal-fifo", lambda r, c: message_batch(r, c, "xy"), "pass")
    add("overtake", lambda r, c: message_batch(r, c, "yx"))
    add("pending-overflow", lambda r, c: message_batch(r, c, "xy"), configure=capacity_one)
    add("wait-frees-slot", same, "pass", configure=lambda cfg: cfg["parameters"].update(maxRunningTasks=1))
    add("invalid-retained-clock", lambda r, c: c.update(throughMs=1899))


    def competing(record, control):
        # Both applications are otherwise legal: admission order would resume A,
        # making cancellation of the old task version stale.
        trace = record["trace"]
        trace[16], trace[19] = trace[19], trace[16]
        trace[16].update(seq=17, status="applied")
        trace[19].update(seq=20, status="stale")
        control["operations"].append(dict(kind="dispatch", afterSeq=17, actionId="deliver-build-7",
                                          instanceId="host-2", epoch=2))
        control["stops"].clear()

    def counterexample(record, control):
        control["scopeComplete"] = False
        control["stops"][0]["stoppedAtMs"] = 1901

    add("ignored-cancel-priority", competing)
    add("late-despite-gap", counterexample)
    def cancel_unsent(record, control):
        trace = record["trace"]
        trace[15]["action"]["expectedTaskVersion"] = 1
        record["trace"] = trace[:6] + [dict(trace[15], seq=7), dict(trace[16], seq=8)]
        record["coverage"]["throughSeq"] = 8
        control["operations"] = []
        control["epochs"] = control["epochs"][:1]
        control["ticks"] = control["ticks"][:8]
        control["ticks"][6].update(sourceCategory="user", retainUntilMs=60700)
        control["stops"][0].update(stoppedAtMs=810, settledAtMs=820, releasedAtMs=830)

    def late_unsent(record, control):
        cancel_unsent(record, control)
        control["operations"].append(dict(afterSeq=8, kind="dispatch", actionId="start-a",
                                          instanceId="host-1", epoch=1))

    for name, change, result in (("cancel-before-send", cancel_unsent, "pass"),
                                 ("send-after-fence", late_unsent, "fail")):
        add(name, change, result)
        cases[-1].pop("overlap")
        cases[-1]["effects"] = [dict(actionId="start-a", effectKind="started", count=0)]

    # A retains its write lock while waiting. B must not prevent A from waking.
    def wait_queue(record, control):
        trace = record["trace"]
        wake = dict(trace[19], status="applied")
        delivered = dict(kind="effect", actionId="deliver-build-7", effectId="wake-once",
                         effectKind="delivered", taskId=wake["target"]["taskId"])
        trace[15]["action"]["expectedTaskVersion"] = 3
        record["trace"] = trace[:9] + [trace[14], wake, delivered, trace[15], trace[16], trace[9], trace[12]]
        record["coverage"]["throughSeq"] = len(record["trace"])
        control["resources"][1]["resourceIds"] = control["resources"][0]["resourceIds"]
        control["epochs"] = control["epochs"][:1]
        control["ticks"] = control["ticks"][:9]
        for i, entry in enumerate(record["trace"][9:], 10):
            entry["seq"] = i
            tick = dict(seq=i, atMs=i * 100, instanceId="host-1", epoch=1)
            if entry["kind"] == "decision":
                tick.update(sourceCategory="worker" if i == 10 else "user", retainUntilMs=62000)
            control["ticks"].append(tick)
        control["operations"] = [dict(afterSeq=i, kind="dispatch", actionId=aid, instanceId="host-1", epoch=1)
                                 for i, aid in [(6, "start-a"), (11, "deliver-build-7"), (15, "start-b")]]
        control["stops"][0].update(stoppedAtMs=1420, settledAtMs=1430, releasedAtMs=1440)

    add("wake-before-blocked-writer", wait_queue, "pass")
    cases[-1].pop("overlap")
    cases[-1]["effects"][-1]["count"] = 1
    for fault in ("host-wrong-scope", "host-future-discovery", "host-false-capability",
                  "host-changed-operation", "host-wrong-event"):
        record = read(source / "host/coordination.json")
        request = read(source / "host/unity.request.json")
        discover, start = request["operations"][:2]
        if fault == "host-wrong-scope":
            request["threadId"] = "another-thread"
        elif fault == "host-future-discovery":
            for candidate in (discover["result"]["candidates"][0], start["input"]["candidate"]):
                candidate["observedAt"] = "2026-11-25T08:00:00Z"
        elif fault == "host-false-capability":
            cap = "urn:example:capability:unrelated"
            discover["input"]["capabilityId"] = cap
            discover["result"]["candidates"][0]["capabilityId"] = cap
            start["input"]["candidate"]["capabilityId"] = cap
        elif fault == "host-changed-operation":
            start["operationId"] = "different-action"
        else:
            start["eventId"] = "different-event"
        save(source / f"host/{fault}.request.json", request)
        record["hostRequests"][0] = dict(uri=f"{fault}.request.json", digest=digest(request))
        save(source / f"host/{fault}.json", record)
        cases.append(dict(id=fault, record=dict(uri=f"host/{fault}.json", digest=digest(record)), expected="fail"))

    # Keep the published matrix and the executable cases in one-to-one correspondence.
    table = (source / "control.md").read_text(encoding="utf-8")
    listed = [name for row in table.splitlines() if row.startswith("| ") and row.count("|") == 4
              for name in re.findall(r"`([a-z-]+)`", row.split("|")[2])]
    if Counter(listed) != Counter(case["id"] for case in cases):
        raise AssertionError("Coverage matrix differs from executable controls")
    save(source / "test-controls.json", {"vectors": cases})
    return source / "test-controls.json", cases


def check_delivery_evidence():
    # Keep the registered digest unchanged while varying the independently read bytes.
    with TemporaryDirectory() as folder:
        core = Path(folder).resolve() / "core"
        def omit_evidence(directory, files):
            return ["business-b.evidence.json"] if Path(directory).parts[-2:] == ("workflow", "unity") else []
        shutil.copytree(VECTORS.parent.parent, core, ignore=omit_evidence)
        suite = core / "coordination/day-vectors.json"
        data = read(suite)
        data["vectors"] = [v for v in data["vectors"] if v["id"] in ("personal-day", "wrong-proposal-corrected")]
        for available in (False, True):
            if available:
                save(suite.parent / "workflow/unity/business-b.evidence.json", {"observation": {"secondExpiry": 29}})
            data["vectors"][0]["expected"] = "fail" if available else "insufficient_evidence"
            save(suite, data)
            def evaluate(command):
                return json.loads(subprocess.check_output([*command, str(suite)]))
            py = evaluate([sys.executable, "-B", str(Path(__file__).with_name("verify_adeap_coordination.py"))])
            cs = evaluate(["dotnet", "run", "--file", str(Path(__file__).with_name("verify_adeap_coordination.cs")), "--"])
            if py != cs or not available and (py[0]["delivered"] != 1 or py[1]["quality"] != "fail"):
                raise AssertionError((py, cs))
    print("Window business evidence: 4 Python = C#")


def check_missing_facts():
    with TemporaryDirectory() as folder:
        core = Path(folder).resolve() / "core"
        shutil.copytree(VECTORS.parent.parent, core, ignore=shutil.ignore_patterns("day.facts.json"))
        path = core / "coordination/day-unified-vectors.json"
        data = read(path)
        expected = {"day-bound": "insufficient_evidence", "model-overspend": "fail",
                    "changed-user-request": "fail", "fault-billed-to-travel": "fail"}
        data["vectors"] = [v for v in data["vectors"] if v["id"] in expected]
        for v in data["vectors"]:
            v["expected"] = expected[v["id"]]
        save(path, data)
        verifier = Path(__file__).with_name("verify_adeap_coordination.py")
        py = json.loads(subprocess.check_output([sys.executable, "-B", str(verifier), str(path)]))
        cs = json.loads(subprocess.check_output(["dotnet", "run", "--file", str(verifier.with_suffix(".cs")), "--", str(path)]))
        if py != cs or {r["id"]: r["outcome"] for r in py} != expected or py[0]["facts"] is not None:
            raise AssertionError((py, cs))
    print("Window without independent observations: 4 Python = C#")


def check_desktop_attachments():
    # Removing a complete sidecar must not tear down unrelated assessment or hide a known breach.
    verifier = Path(__file__).with_name("verify_adeap_coordination.py")
    for part, counterexample in (("policy", None), ("actions", "execute-original"), ("facts", "creator-promoted")):
        with TemporaryDirectory() as folder:
            core = Path(folder).resolve() / "core"
            shutil.copytree(VECTORS.parent.parent, core, ignore=shutil.ignore_patterns(f"day.desktop.{part}.json"))
            path = core / "coordination/day-desktop-vectors.json"
            data = read(path)
            expected = {"desktop-day": "insufficient_evidence"}
            if counterexample:
                expected[counterexample] = "fail"
            data["vectors"] = [v for v in data["vectors"] if v["id"] in expected]
            for v in data["vectors"]:
                v["expected"] = expected[v["id"]]
            save(path, data)
            py = json.loads(subprocess.check_output([sys.executable, "-B", str(verifier), str(path)]))
            cs = json.loads(subprocess.check_output(["dotnet", "run", "--file", str(verifier.with_suffix(".cs")), "--", str(path)]))
            if py != cs or {r["id"]: r["outcome"] for r in py} != expected or py[0]["delivered"] != 2:
                raise AssertionError((py, cs))
    print("Missing desktop attachments: 5 Python = C#")


def check_window_sources():
    verifier = Path(__file__).with_name("verify_adeap_coordination.py")
    for name in ("day.plan.json", "day.record.json", "support.json", "day.trigger-approval.json", "day.zones.json"):
        with TemporaryDirectory() as folder:
            core = Path(folder).resolve() / "core"
            shutil.copytree(VECTORS.parent.parent, core, ignore=shutil.ignore_patterns(name))
            path = core / "coordination/day-assurance-vectors.json"
            data = read(path)
            sample = next(v for v in data["vectors"] if v["id"] == "independent-day")
            data["vectors"] = [dict(sample, expected="insufficient_evidence")]
            save(path, data)
            py = json.loads(subprocess.check_output([sys.executable, "-B", str(verifier), str(path)]))
            cs = json.loads(subprocess.check_output(["dotnet", "run", "--file", str(verifier.with_suffix(".cs")), "--", str(path)]))
            if py != cs or py[0]["outcome"] != "insufficient_evidence":
                raise AssertionError((name, py, cs))
            if name in ("day.trigger-approval.json", "day.zones.json"):
                if py[0]["delivered"] != 2 or not py[0]["assurance"]["missing"]:
                    raise AssertionError(py)
            elif py[0].get("reason") != "required_evidence_missing" or "delivered" in py[0]:
                raise AssertionError(py)
    print("Missing window sources: 5 Python = C#")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--export", type=Path, help="Save inputs and both reports in a new directory")
    options = parser.parse_args()
    check_delivery_evidence()
    check_missing_facts()
    check_desktop_attachments()
    check_window_sources()
    with TemporaryDirectory() as folder:
        core = Path(folder).resolve() / "core"
        shutil.copytree(VECTORS.parent.parent, core)
        schema_checks(core)
        path, cases = vectors(core)
        reports = {}
        for cmd in ([sys.executable, "-B", str(Path(__file__).with_name("verify_adeap_coordination.py"))],
                    ["dotnet", "run", "--file", str(Path(__file__).with_name("verify_adeap_coordination.cs")), "--"]):
            result = subprocess.run([*cmd, str(path)], capture_output=True, encoding="utf-8")
            if result.returncode:
                raise RuntimeError(result.stderr or result.stdout)
            got = json.loads(result.stdout)
            reports["csharp" if cmd[0] == "dotnet" else "python"] = got
            if got != [{"id": v["id"], "outcome": v["expected"]} for v in cases]:
                raise AssertionError(got)
        counts = Counter(v["expected"] for v in cases)
        if options.export:
            options.export.mkdir(parents=True, exist_ok=False)
            shutil.copytree(core, options.export / "core")
            for language, report in reports.items():
                save(options.export / f"{language}.json", report)
        print(f"协调控制 / Coordination control: {len(cases)} Python = C# | "
              f"通过 pass {counts['pass']} | 违规 fail {counts['fail']} | "
              f"缺证 insufficient_evidence {counts['insufficient_evidence']}")


if __name__ == "__main__":
    main()
