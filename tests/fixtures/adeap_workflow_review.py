"""Recompute the local review and rework gate from a group snapshot."""


REVIEW_CHECK_ID = "workflow-review"


def _require(condition, reason):
    if not condition:
        raise ValueError(reason)


def _review_actor(event, plan, run, started_rounds):
    reviewer = event["reviewer"]
    member_id = plan.get("reviewer", plan["submitBy"])
    planned = [member for member in plan["members"] if member["memberId"] == member_id]
    _require(len(planned) == 1 and reviewer["memberId"] == member_id
             and reviewer["instanceId"] == planned[0]["instanceId"], "workflow_reviewer_not_authorized")
    actual = [member for member in run["participants"] if member["memberId"] == member_id]
    if not actual:
        return None
    _require(len(actual) == 1 and actual[0]["instanceId"] == reviewer["instanceId"],
             "workflow_reviewer_instance_mismatch")
    _require(actual[0]["snapshotDigest"] == planned[0]["snapshot"]["digest"], "workflow_reviewer_snapshot_mismatch")
    return {**reviewer, "round": started_rounds}


def _validate_rework(rework, plans_by_member, participants, seen_batches, artifact_digest, scope_within):
    members = rework["members"]
    _require(members and len(set(members)) == len(members) and set(members) <= plans_by_member.keys(),
             "workflow_rework_member_not_selected")
    _require(all(any(scope_within(path, allowed) for member in members
                    for allowed in plans_by_member[member]["writeScope"])
                 for path in rework["writeScope"]), "workflow_rework_scope_expanded")
    diagnostic = rework["diagnostic"].strip()
    _require(diagnostic, "workflow_rework_diagnostic_missing")
    batch = artifact_digest, diagnostic
    _require(batch not in seen_batches, "workflow_rework_repeated_without_change")
    seen_batches.add(batch)
    return all((member, plans_by_member[member]["instanceId"], plans_by_member[member]["snapshot"]["digest"])
               in participants for member in members)


def check_workflow_review(package, snapshot_path, policy, plan_path, plan, result, run, trusted, *,
                          check_receipt, artifact_set_digest, scope_within, missing_evidence):
    """Return pass, fail, or unknown based on the authenticated run and original observations."""
    execution = policy.get("execution")
    if execution is None:
        _require(run is None or "workflowReview" not in run, "workflow_review_not_configured")
        return "pass"
    if run is None or trusted is not None and run["_evidenceDigest"] not in trusted:
        return "unknown"
    trace = run.get("workflowReview")
    if run["notStarted"]:
        _require(trace is None or not trace["events"] and trace["reworkRounds"] == 0,
                 "workflow_activity_without_start")
        return "pass"
    if trace is None:
        return "unknown"

    events = trace["events"]
    rounds = trace["reworkRounds"]
    _require(rounds == sum("rework" in event for event in events), "workflow_rework_count_mismatch")
    _require(rounds <= execution["maxReworkRounds"], "workflow_rework_limit_exceeded")
    required = execution["review"] == "always" or bool(plan["delegations"])
    final_artifacts = artifact_set_digest(result["artifacts"])
    final_review = "unknown"
    trace_complete = True
    started_rounds = 0
    public_rules = {check["checkId"]: check for check in plan["checkRules"]}
    plans_by_member = {member["memberId"]: member for member in plan["members"]}
    participants = {(member["memberId"], member["instanceId"], member["snapshotDigest"]) for member in run["participants"]}
    receipts_seen, batches_seen = set(), set()

    for event in events:
        reference = event["receipt"]
        _require(reference["digest"] not in receipts_seen, "workflow_receipt_reused")
        receipts_seen.add(reference["digest"])
        artifacts = event["artifacts"]
        artifact_digest = artifact_set_digest(artifacts)
        is_review = event["kind"] == "review"
        actor = _review_actor(event, plan, run, started_rounds) if is_review else None
        try:
            receipt_path, receipt = package.ref(run["_path"], reference, "CheckReceipt")
        except missing_evidence:
            state = "unknown"
        else:
            if is_review:
                check = {"checkId": REVIEW_CHECK_ID, "rule": execution["reviewRule"]}
                containing = snapshot_path
            else:
                check = public_rules.get(receipt["checkId"])
                _require(check is not None, "workflow_public_check_not_declared")
                containing = plan_path
            if is_review and actor is None:
                state = "unknown"
            else:
                observation = {"taskId": result["taskId"], "artifacts": artifacts}
                state = check_receipt(package, receipt_path, receipt, check, observation, containing,
                                      independent=False, trusted=trusted, expected_review=actor)
        trace_complete = trace_complete and state in ("pass", "fail")
        if is_review:
            final_review = state if artifact_digest == final_artifacts else "unknown"
        if "rework" in event:
            _require(state != "pass", "workflow_rework_requires_failed_check")
            reworkers_observed = _validate_rework(
                event["rework"], plans_by_member, participants, batches_seen, artifact_digest, scope_within)
            trace_complete = trace_complete and reworkers_observed
            started_rounds += 1
            final_review = "unknown"

    if required and final_review == "fail":
        return "fail"
    if trace_complete and (not required or final_review == "pass"):
        return "pass"
    return "unknown"
