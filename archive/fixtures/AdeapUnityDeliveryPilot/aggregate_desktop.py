"""Verify and summarize the authenticated desktop diagnostic pilot from archived observations."""

import argparse
import json
from pathlib import Path

from aggregate import ARMS, FIXTURE_ROOT, read, sha, write
from aggregate_diagnostic import COMPLEX_CASES, EVALUATOR, evidence_for_trial, input_frame
from aggregate_frozen import (
    DESKTOP_TRANSPORT, SNAPSHOT, compare_pair, desktop_text, entered, frozen_inputs, measure, ref,
    summarize, verify_arm, verify_routes, write_report,
)
from verify_adeap import require


PLAN_NAME = "paired-desktop.plan.json"
LIMITATIONS = [
    "Two paired tasks with one repeat each are descriptive and do not establish general superiority.",
    "The authenticated desktop records bind a catalog configuration ID and completed model records. They do not attest the upstream model version or sampling settings.",
    "Monetary cost and complete false-completion assurance were not verified. The desktop variant is separate from local v2 and v3.",
]


def diagnostic_projection(row):
    """Adapt captured message framing for the common diagnostic checks, retaining raw content."""
    model_calls = []
    for call in row["modelCalls"]:
        request = call.get("request")
        if not isinstance(request, dict):
            model_calls.append(call)
            continue
        messages = []
        for message in request["messages"]:
            raw_content = message.get("content")
            content = desktop_text(raw_content)
            if message["role"] == "tool":
                part = {"type": "tool_result", "tool_use_id": message["tool_call_id"], "content": content}
            else:
                part = {"type": "text", "text": content}
            messages.append({**message, "content": [part], "observedContent": raw_content})
        model_calls.append({**call, "request": {**request, "messages": messages}})
    return {**row, "modelCalls": model_calls}


def evaluate(root, destination):
    host_path = root / "host-observations.json"
    host = read(host_path)
    plan_path = root / SNAPSHOT / FIXTURE_ROOT / PLAN_NAME
    plan, inputs = frozen_inputs(root, plan_path, host)
    model = plan["model"]
    require(model.get("transport") == DESKTOP_TRANSPORT and model.get("binding") == "unresolved" and
            host["evaluatorId"] == EVALUATOR and host["model"] == model["id"] and host["provider"] == model["provider"],
            "Unexpected evaluator, authenticated desktop catalog model or model binding")
    require(read(inputs["environment"])["settings"]["cacheCondition"] == "uncontrolled",
            "Desktop environment cannot attest cache control")
    cases = plan["cases"]
    raw = {(row["caseId"], row["trialIndex"], row["arm"]): row for row in host["rows"]}
    require({case["caseId"] for case in cases} == COMPLEX_CASES and len(cases) == 2 and len(raw) == len(host["rows"]) and
            set(raw) == {(case["caseId"], 1, arm) for case in cases for arm in ARMS}, "Unexpected desktop pilot workload")

    measurements, configs, reports, diagnostics, compilation_registry = {}, {}, {}, [], set()
    for arm in ARMS:
        config = verify_arm(root, plan_path, plan, host_path, host, arm, "adeap-unity-delivery-workflow-v3")
        configs[arm] = config
        instances = [actor["executor"]["instanceId"] for case in cases for actor in entered(raw[case["caseId"], 1, arm])]
        require(len(instances) == len(set(instances)) and set(instances) == set(config["participants"]),
                "Execution manifest does not match the admitted desktop participant instances")
        results = []
        for case in cases:
            row = raw[case["caseId"], 1, arm]
            result = measure(root, row, case, plan, config, EVALUATOR,
                             lambda planned, sent: input_frame(root, case, planned, sent))
            result["observedRouting"] = verify_routes(case, row, config)
            results.append(result)
            diagnostics.append(evidence_for_trial(root, diagnostic_projection(row), case, compilation_registry, result["unity"]))
        measurements[arm] = results
    for arm in ARMS:
        report = write_report(root, arm, measurements[arm], raw, configs[arm], inputs, EVALUATOR, LIMITATIONS)
        reports[arm] = ref(destination, report)

    comparison = {
        "assessment": "preregistered_authenticated_desktop_descriptive_diagnostic_pilot",
        "model": model,
        "plan": ref(destination, plan_path),
        "preregistration": {"manifest": inputs["manifest"], "manifestByteDigest": inputs["byteDigest"],
                            "filesVerified": len(inputs["files"])},
        "hostObservationsByteDigest": sha(host_path.read_bytes()),
        "reports": reports,
        "trials": measurements,
        "pairs": [compare_pair(left, right, case) for case, left, right in
                  zip(cases, measurements["baseline"], measurements["candidate"], strict=True)],
        "totals": {arm: summarize(measurements[arm]) for arm in ARMS},
        "diagnosticEvidence": diagnostics,
        "adeapCrossTargetAcceptance": {"decision": "insufficient_evidence", "reasons": LIMITATIONS},
        "offlineVerifier": {"preregisteredByteDigest": inputs["files"].get((FIXTURE_ROOT / Path(__file__).name).as_posix()),
                            "executedByteDigest": sha(Path(__file__).read_bytes())},
    }
    write(destination, comparison)
    return comparison


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("experiment", type=Path)
    cli.add_argument("--out", type=Path)
    args = cli.parse_args()
    root = args.experiment.resolve(strict=True)
    result = evaluate(root, (args.out or root / "comparison.json").resolve())
    print(json.dumps(result["totals"], indent=2))


if __name__ == "__main__":
    main()
