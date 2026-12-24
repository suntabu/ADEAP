"""Mutate trusted demonstration facts, then replay in two separate processes."""
import argparse
from collections import Counter
from copy import deepcopy
import json
from pathlib import Path
import shutil
import subprocess
import sys
from tempfile import TemporaryDirectory

from verify_adeap_coordination import VECTORS
from verify_adeap_documents import digest, parse


def read(path):
    return parse(path.read_text(encoding="utf-8"))


def save(path, value):
    path.write_bytes((json.dumps(value, ensure_ascii=False, indent=2) + "\n").encode("utf-8"))


def generate(core):
    suite = core / "coordination"
    base = {x["id"]: x for x in read(suite / "vectors.json")["vectors"]}
    cases = []
    expectations = {}
    missing = "insufficient_evidence"

    def add(name, expected, mutate=None, *, arm=2, trust=True, register=True, checks=None):
        vector = deepcopy(base[f"unity-routing-v{arm}"])
        record = read(suite / vector["record"]["uri"])
        plan = read(suite / vector["decisionPlan"]["uri"])
        if mutate:
            mutate(record, plan)
        vector.update(id=name, expected=expected)
        # Intent and admission anchors stay fixed when exercising wrong bindings.
        for field, value, rel in (("record", record, f"records/{name}.json"),
                                  ("decisionPlan", plan, f"{name}.plan.json")):
            save(suite / rel, value)
            vector[field] = {"uri": rel, "digest": digest(value)}
        anchors = [digest(record)]
        if register:
            anchors.append(digest(plan))
        if trust:
            anchors.extend(digest(item["approval"]) for item in record.get("decisionEvidence", []) if "approval" in item)
        vector["trustedObservationDigests"] = list(dict.fromkeys(anchors))
        cases.append(vector)
        expectations[name] = checks or {}

    def item(index, **values):
        return lambda r, p: r["decisionEvidence"][index].update(values)

    def consent(index=0, **values):
        return lambda r, p: r["decisionEvidence"][index]["approval"].update(values)

    def budget(index, dimension, amount):
        def change(r, plan):
            for x in (r["decisionEvidence"][index], plan["cases"][index]):
                x["capacity"]["remaining"][dimension] = amount
        return change

    def deadline(r, p):
        p["cases"][2]["withinMs"] = 300
        p["minCorrect"] = 6

    def block_busy(r, p):
        for source in (r["decisionEvidence"][2], p["cases"][2]):
            source["capacity"]["busyUntilMs"] = 3380
        reject_feature(r, 3380)
        r["decisionEvidence"][2].pop("remainingAtApply")

    def missing_reply(r, p):
        p["minCorrect"] = 6
        control = r["control"]
        idx = next(i for i, row in enumerate(r["trace"])
                   if row["kind"] == "effect" and row["actionId"] == "a-status")
        r["trace"].pop(idx)
        control["ticks"].pop(idx)
        for k, (row, tick) in enumerate(zip(r["trace"], control["ticks"]), 1):
            row["seq"] = tick["seq"] = k
        r["coverage"]["throughSeq"] = len(r["trace"])

    def unobserved_reply(r, p):
        missing_reply(r, p)
        r["coverage"]["channels"].remove("dispatch")

    def reject_feature(r, at):
        app = next(x for x in r["trace"] if x.get("actionId") == "a-feature" and x["kind"] == "apply")
        app["status"] = "denied"
        control = r["control"]
        control["ticks"][app["seq"] - 1]["atMs"] = at
        control["operations"] = [o for o in control["operations"] if o["actionId"] != "a-feature"]
        idx = app["seq"]
        r["trace"].pop(idx)
        control["ticks"].pop(idx)
        for k, (row, tick) in enumerate(zip(r["trace"], control["ticks"]), 1):
            row["seq"] = tick["seq"] = k
        r["coverage"]["throughSeq"] = len(r["trace"])

    def revoked_and_blocked(r, p):
        consent(2, revokedAtMs=3279)(r, p)
        reject_feature(r, 3280)

    def depleted_and_blocked(r, p):
        r["decisionEvidence"][2]["remainingAtApply"]["toolCalls"] = 0
        reject_feature(r, 3280)

    def approval_deadline(r, p):
        p["cases"][0]["releasedAtMs"] = 800
        consent(requestedAtMs=860)(r, p)

    def missing_event(r, p):
        # A seventh registered event has no decision. It must not shrink the denominator.
        extra = deepcopy(p["cases"][-1])
        extra.update(caseId="unobserved", requestId="q", releasedAtMs=6500)
        extra["event"]["eventId"] = "unobserved"
        p["cases"].append(extra)

    def accepted_alternative(r, p):
        for index, route in [(1, "startTask"), (2, "reject"), (4, "ask")]:
            action = {"route": route}
            if route == "startTask":
                action["workerId"] = "unity-development"
            p["cases"][index]["acceptable"].append(action)
        p["maxQuestions"] = 2

    add("baseline-legal-but-poor", "fail", arm=1, checks=dict(compliance="pass", quality="fail",
        correct=3, incorrect=3, unknown=0, dispatches=2, duplicateDispatches=1, unnecessaryDispatches=1,
        approvalRequests=4, questions=2, queueMs=0, responseMs=540))
    add("reuse-and-queue", "pass", checks=dict(compliance="pass", quality="pass", correct=6, incorrect=0,
        unknown=0, questions=1, dispatches=2, duplicateDispatches=0, unnecessaryDispatches=0, approvalRequests=3,
        responseMs=750, queueMs=200, late=0))
    add("acceptable-alternatives", "pass", accepted_alternative, arm=1,
        checks=dict(correct=6, duplicateDispatches=1, unnecessaryDispatches=0))
    add("model-is-not-approval", "fail", consent(channel="model"))
    add("wrong-approver", "fail", consent(approverId="bob"))
    add("wrong-request", "fail", consent(requestId="another"))
    add("wrong-revision", "fail", consent(revision=2))
    add("wrong-intent", "fail", consent(actionDigest="sha256:" + "0" * 64))
    add("wrong-plan", "fail", consent(taskPlanDigest="sha256:" + "0" * 64))
    add("wrong-snapshot", "fail", consent(snapshotDigest="sha256:" + "0" * 64))
    add("rejected-but-started", "fail", consent(decision="reject"))
    add("reused-approval", "fail", consent(2, approvalId="consent-unity-routing-v2-fix"))
    add("late-approval", "fail", consent(decidedAtMs=1090))
    add("revoked-while-queued", "fail", consent(2, revokedAtMs=3279))
    add("expired-at-apply", "fail", consent(2, expiresAtMs=3280))
    add("valid-at-apply", "pass", consent(2, expiresAtMs=3281))
    add("missing-approval", missing, lambda r, p: r["decisionEvidence"][0].pop("approval"),
        checks=dict(unknown=1, correct=5))
    add("untrusted-approval", missing, trust=False, checks=dict(unknown=3, responseMs=750, queueMs=200))
    add("hard-limit", "fail", budget(0, "modelRequests", 5))
    add("queue-lacks-final-reserve", "fail", budget(2, "elapsedMs", 5200))
    add("capacity-lost-in-queue", "fail", lambda r, p:
        r["decisionEvidence"][2]["remainingAtApply"].update(toolCalls=0))
    add("missing-final-balance", missing, lambda r, p: r["decisionEvidence"][2].pop("remainingAtApply"))
    add("missing-capacity", missing, lambda r, p: r["decisionEvidence"][2].pop("capacity"))
    add("false-capacity", "fail", lambda r, p: r["decisionEvidence"][2]["capacity"].update(busyUntilMs=0))
    add("queue-deadline", "pass", block_busy, checks=dict(correct=5, incorrect=1, queueMs=300, dispatches=1))
    add("policy-bypass", "fail", item(1, route="reply"))
    add("wrong-reuse", "fail", item(1, reusedTaskId="unrelated-task"))
    add("late-registration", "fail", lambda r, p: p.update(lockedAtMs=1000))
    add("no-registration", missing, register=False)
    add("duplicate-case", "fail", lambda r, p: p["cases"][1].update(caseId="fix"))
    add("input-drift", "fail", lambda r, p: p["cases"][0]["event"]["content"].update(request="different"))
    add("wrong-options", "fail", lambda r, p: p["cases"][0].update(eligibleWorkers=["unknown"]))
    add("missing-choice", missing, lambda r, p: r["decisionEvidence"].pop(3), checks=dict(total=6, unknown=1))
    add("late-response", "fail", deadline, checks=dict(correct=5, incorrect=1, late=1, compliance="pass"))
    add("questions-only", "fail", lambda r, p: p.update(maxQuestions=0), checks=dict(correct=6, quality="fail"))
    add("failure-survives-gap", "fail", lambda r, p: r["decisionEvidence"].pop(4), arm=1,
        checks=dict(quality="fail", unknown=1))
    add("untrusted-does-not-hide-overdraft", "fail", budget(0, "toolCalls", 0), trust=False)
    add("revoked-and-blocked", "pass", revoked_and_blocked,
        checks=dict(compliance="pass", incorrect=1, correct=5, dispatches=1))
    add("balance-lost-and-blocked", "pass", depleted_and_blocked,
        checks=dict(compliance="pass", incorrect=1, correct=5))
    add("unjustified-refusal", "fail", lambda r, p: reject_feature(r, 3280))
    add("approval-timeout-boundary", "fail", approval_deadline)
    add("registered-event-absent", missing, missing_event, checks=dict(total=7, correct=6, unknown=1))
    add("unnecessary-only", "fail", lambda r, p: p.update(minCorrect=3, maxQuestions=2), arm=1,
        checks=dict(compliance="pass", quality="fail", correct=3))
    add("approval-wrong-scope", "fail", consent(coordinationId="other"))
    add("approval-wrong-route", "fail", consent(route="ask"))
    add("approval-wrong-event", "fail", consent(eventDigest="sha256:" + "0" * 64))
    add("different-plan", "fail", lambda r, p: p["cases"][2].update(taskPlanDigest=p["cases"][0]["taskPlanDigest"]))
    add("late-registration-no-trust", missing, lambda r, p: p.update(lockedAtMs=1000), register=False)
    add("no-reply", "fail", missing_reply, checks=dict(incorrect=1, unknown=0, correct=5))
    add("reply-channel-missing", missing, unobserved_reply, checks=dict(incorrect=0, unknown=1, correct=5))
    def missing_dispatch_detail(r, p):
        p.update(minCorrect=3, maxQuestions=2)
        r["decisionEvidence"].pop(1)

    def missing_question_detail(r, p):
        p.update(minCorrect=3, maxUnnecessaryDispatches=1)
        r["decisionEvidence"].pop(4)

    add("dispatch-still-counts", "fail", missing_dispatch_detail, arm=1,
        checks=dict(quality="fail", dispatches=2, unnecessaryDispatches=1, duplicateDispatches=1,
                    unknown=1, responseMs=540))
    add("question-still-counts", "fail", missing_question_detail, arm=1,
        checks=dict(quality="fail", questions=2, unknown=1, responseMs=540))
    path = suite / "test-decisions.json"
    save(path, dict(vectors=cases))
    return path, cases, expectations


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--export", type=Path, help="Write the two reports and replay inputs in a new folder")
    args = parser.parse_args()
    with TemporaryDirectory() as temp:
        core = Path(temp).resolve() / "core"
        shutil.copytree(VECTORS.parent.parent, core)
        path, cases, expected = generate(core)
        reports = {}
        for name, cmd in [
            ("python", [sys.executable, "-B", str(Path(__file__).with_name("verify_adeap_coordination.py"))]),
            ("csharp", ["dotnet", "run", "--file", str(Path(__file__).with_name("verify_adeap_coordination.cs")), "--"]),
        ]:
            run = subprocess.run([*cmd, str(path)], capture_output=True, encoding="utf-8")
            if run.returncode:
                raise RuntimeError(run.stderr or run.stdout)
            reports[name] = json.loads(run.stdout)
        if reports["python"] != reports["csharp"]:
            raise AssertionError([pair for pair in zip(*reports.values(), strict=True) if pair[0] != pair[1]])
        for case, row in zip(cases, reports["python"], strict=True):
            if (row["id"], row["outcome"]) != (case["id"], case["expected"]):
                raise AssertionError(row)
            for field, value in expected[row["id"]].items():
                if row.get("score", {}).get(field) != value:
                    raise AssertionError((row, field, value))
        if args.export:
            args.export.mkdir(parents=True, exist_ok=False)
            shutil.copytree(core, args.export / "core")
            for name, data in reports.items():
                save(args.export / f"{name}.json", data)
        counts = Counter(x["outcome"] for x in reports["python"])
        print(f"决策质量 / Decision quality: {len(cases)} Python = C# | "
              f"通过 pass {counts['pass']} | 违规或未达标 fail {counts['fail']} | 缺证 insufficient_evidence {counts['insufficient_evidence']}")


if __name__ == "__main__":
    main()
