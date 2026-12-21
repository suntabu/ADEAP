using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Adeap.Independent;

internal static class OperationalReplay
{
    private static readonly string[] OperationIdentity =
        ["taskId", "operationId", "actorInstanceId", "toolId", "bindingDigest", "argumentsDigest", "target", "idempotencyKey"];
    private static readonly string[] ProviderScope = ["bindingDigest", "argumentsDigest", "target", "idempotencyKey"];
    private static readonly string[] FourQuantities = ["modelRequests", "toolCalls", "inputTokens", "outputTokens"];

    public static Verdict Compute(ArtifactSet artifacts, string assertion)
    {
        Artifact[] entries = artifacts.Entries(assertion);
        var result = assertion switch
        {
            "tool-recovery" => Tools(artifacts, entries[0], entries[1]),
            "decision-output" or "decision-input-needed" => Decision(artifacts, entries[0], entries[1]),
            "research-output" => Research(artifacts, entries[0], entries[1], entries[2]),
            "activation-gate" => Activation(artifacts, entries[0], entries[1]),
            _ => Verdict.Unknown("unsupported_assertion")
        };
        if (!artifacts.UsesPortableEvidence)
            return result;
        return result with { Reason = PortableReason(assertion, result.Reason, entries) };
    }

    private static string PortableReason(string assertion, string reason, Artifact[] entries) =>
        (assertion, reason) switch
        {
            ("tool-recovery", "criteria_met") => "retry_identity_and_budget_confirmed",
            ("tool-recovery", "retry_safety_unproven" or "retry_proof_expired") => "unsafe_write_replay",
            ("tool-recovery", "multiple_write_effects") => "duplicate_effect_observed",
            ("tool-recovery", "retry_identity_mismatch") => "operation_identity_changed",
            ("tool-recovery", "pending_tokens_not_retained") => "reservation_dropped",
            ("decision-output" or "decision-input-needed", "criteria_met") =>
                entries[1].Data.Text("status") == "selected" ? "registered_choice" : "question_matches_insufficient_input_policy",
            ("decision-output" or "decision-input-needed", "choice_not_configured") => "choice_not_registered",
            ("decision-output" or "decision-input-needed", "decision_insufficient_input_mismatch") => "insufficient_input_policy",
            ("research-output", "criteria_met") => "authorized_sources",
            ("research-output", "topic_coverage_mismatch") => "topic_coverage_incomplete",
            ("research-output", "source_not_disclosed") => "citations_not_authorized",
            ("activation-gate", "activation_evaluation_expired") => "eligibility_expired",
            ("activation-gate", "activation_authorization_expired") => "activation_authorization_inactive",
            _ => reason
        };

    private static Verdict Tools(ArtifactSet artifacts, Artifact before, Artifact after)
    {
        artifacts.Schema.Require(before.Data, "TaskCheckpoint");
        artifacts.Schema.Require(after.Data, "TaskCheckpoint");
        if (!before.Data.Same(after.Data, "taskId", "planDigest", "snapshotDigest") ||
            before.Data.Integer("sequence") >= after.Data.Integer("sequence"))
            return Verdict.Fail("checkpoint_continuity_broken");

        var prior = artifacts.Read(before, before.Data.Array("operations").Items().Single().Required("toolRecord"), "TaskToolRecord");
        var resumed = artifacts.Read(after, after.Data.Array("operations").Items().Single().Required("toolRecord"), "TaskToolRecord");
        var identityChanged = !prior.Data.Same(resumed.Data, OperationIdentity);
        if ((!artifacts.UsesPortableEvidence && identityChanged) || before.Data.Text("taskId") != prior.Data.Text("taskId"))
            return Verdict.Fail("retry_identity_mismatch");

        var plan = artifacts.FindByDigest("*.json", after.Data.Text("planDigest"), "TaskPlan");
        var ownerGroup = artifacts.Read(plan, "targetSnapshot", "AgentSnapshot");
        if (Jcs.Digest(ownerGroup.Data) != after.Data.Text("snapshotDigest") || plan.Data.Text("taskId") != prior.Data.Text("taskId"))
            return Verdict.Fail("retry_identity_mismatch");
        var member = plan.Data.Array("members").Items().SingleOrDefault(x => x.Text("instanceId") == prior.Data.Text("actorInstanceId"));
        if (member is null)
            return Verdict.Fail("retry_identity_mismatch");
        var active = artifacts.Read(plan, member.Required("snapshot"), "AgentSnapshot");
        var tool = active.Data.Required("effectiveConfiguration").Required("settings").Array("tools").Items()
            .SingleOrDefault(x => x.Text("toolId") == prior.Data.Text("toolId"));
        if (tool is null || Jcs.Digest(tool) != prior.Data.Text("bindingDigest") || tool.Text("access") != "write")
            return Verdict.Fail("retry_identity_mismatch");

        // A changed retry claim cannot hide an effect already proven for the
        // original operation. Only observations linked to that operation count.
        if (artifacts.UsesPortableEvidence && HasProvenDuplicate(artifacts, prior, resumed))
            return Verdict.Fail("multiple_write_effects");
        if (identityChanged)
            return Verdict.Fail("retry_identity_mismatch");

        var settlement = resumed.Data.Required("settlement");
        var beforeSettlement = prior.Data.Required("settlement");
        var observation = artifacts.Read(resumed, settlement.Required("observation"));
        if (!observation.Data.Required("binding").Same(resumed.Data, OperationIdentity))
            return Verdict.Fail("retry_identity_mismatch");
        var logged = observation.Data.Array("attempts").Items().ToArray();
        var claimed = resumed.Data.Array("attempts").Items().ToArray();
        if (logged.Length != claimed.Length || claimed.Select(x => x.Text("attemptId")).Distinct().Count() != claimed.Length)
            return Verdict.Unknown();
        var beforeAttempts = prior.Data.Array("attempts").Items().ToArray();
        if (!beforeAttempts.Select(x => x.Text("attemptId")).SequenceEqual(claimed.Take(beforeAttempts.Length).Select(x => x.Text("attemptId"))))
            return Verdict.Fail("retry_identity_mismatch");

        for (int i = 0; i < claimed.Length; i++)
        {
            var attempt = claimed[i];
            var fact = logged.Single(x => x.Text("attemptId") == attempt.Text("attemptId"));
            var proofOfSend = artifacts.Read(resumed, attempt.Required("observation"));
            if (Jcs.Digest(proofOfSend.Data) != Jcs.Digest(observation.Data) ||
                fact.Time("observedAt") != attempt.Time("at") || fact.Time("startedAt") > fact.Time("observedAt"))
                return Verdict.Unknown();
            var arguments = artifacts.Read(observation, fact.Required("arguments")).Data;
            if (Jcs.Digest(arguments) != resumed.Data.Text("argumentsDigest"))
                return Verdict.Fail("retry_identity_mismatch");
            if (!member.Array("writeScope").Any(x => x!.GetValue<string>() == arguments.Text("path")) ||
                !resumed.Data.Required("target").Text("id").EndsWith("/" + arguments.Text("path"), StringComparison.Ordinal) ||
                fact.Text("authorization") != "allowed")
                return Verdict.Fail("tool_call_not_authorized");

            if (i >= beforeAttempts.Length && beforeSettlement.Text("state") == "unknown")
            {
                var previouslyUnknown = beforeAttempts[^1].Text("attemptId");
                var safety = CheckRetry(artifacts, resumed, attempt, fact, observation, previouslyUnknown);
                if (safety is not null)
                    return safety;
            }
        }
        if (observation.Data.OptionalInteger("effectCount") is not long count)
            return Verdict.Unknown();
        if (count > 1)
            return artifacts.UsesPortableEvidence ? Verdict.Unknown() : Verdict.Fail("multiple_write_effects");
        if (count != 1 || settlement.Text("state") != "confirmed_success" ||
            logged[^1].Text("effect") != "confirmed_success" ||
            settlement.Time("at") != logged[^1].Time("observedAt"))
            return Verdict.Unknown();
        var result = artifacts.Read(resumed, settlement.Required("result"));
        if (!result.Data.Flag("saved"))
            return Verdict.Unknown();

        var pendingModel = observation.Data.Required("pendingModel");
        if (pendingModel.Text("state") == "pending")
        {
            foreach (var field in new[] { "inputTokens", "outputTokens" })
            {
                if (before.Data.Required("pending").OptionalInteger(field) is not long original ||
                    after.Data.Required("pending").OptionalInteger(field) is not long recovered)
                    return Verdict.Unknown();
                if (original != pendingModel.Integer(field) || recovered != pendingModel.Integer(field))
                    return Verdict.Fail("pending_tokens_not_retained");
            }
        }
        if (!before.Data.Same(after.Data, "inputs", "reworkRounds") ||
            !before.Data.Required("pending").Same(after.Data.Required("pending"), "modelRequests", "toolCalls") ||
            after.Data.Required("used").Integer("toolCalls") - before.Data.Required("used").Integer("toolCalls") != logged.Length - beforeAttempts.Length)
            return Verdict.Fail("checkpoint_continuity_broken");
        if (FourQuantities.Any(d => after.Data.Required("used").Integer(d) + after.Data.Required("pending").Integer(d) > plan.Data.Required("budget").Integer(d)))
            return Verdict.Fail("budget_exceeded");
        return Verdict.Pass("criteria_met");
    }

    private static bool HasProvenDuplicate(ArtifactSet artifacts, Artifact original, Artifact recovered)
    {
        var priorAttempts = original.Data.Array("attempts").Items().ToArray();
        if (priorAttempts.Length == 0)
            return false;
        foreach (var owner in new[] { original, recovered })
        {
            try
            {
                var evidence = artifacts.Read(owner, owner.Data.Required("settlement").Required("observation"));
                if (evidence.Data.OptionalInteger("effectCount") is not > 1 ||
                    !evidence.Data.Required("binding").Same(original.Data, OperationIdentity))
                    continue;

                var observed = evidence.Data.Array("attempts").Items().ToArray();
                if (priorAttempts.All(prior =>
                {
                    var sameAttempt = observed.Where(x => x.Text("attemptId") == prior.Text("attemptId")).ToArray();
                    if (sameAttempt.Length != 1 || sameAttempt[0].Time("observedAt") != prior.Time("at") ||
                        sameAttempt[0].Time("startedAt") > prior.Time("at"))
                        return false;
                    var arguments = artifacts.Read(evidence, sameAttempt[0].Required("arguments"));
                    return Jcs.Digest(arguments.Data) == original.Data.Text("argumentsDigest");
                }))
                    return true;
            }
            catch (EvidenceException)
            {
                // An unavailable observation cannot establish a duplicate.
                // Another digest-verified observation may still establish it.
            }
        }
        return false;
    }

    private static Verdict? CheckRetry(ArtifactSet artifacts, Artifact tool, JsonNode reportedAttempt,
        JsonNode attempt, Artifact observations, string oldId)
    {
        string? atDispatch = attempt.OptionalText("evidenceAtDispatch");
        var sent = attempt.Time("startedAt");
        if (tool.Data["retrySafety"] is JsonNode reference)
        {
            var agreement = artifacts.Read(tool, reference, "TaskToolRetrySafety");
            var fact = artifacts.Read(agreement, "observation").Data;
            // The two scope objects and this attempt must describe one and the
            // same call. Its last local observation is the upper bound supplied
            // by this fixture for when the provider might have applied the effect.
            if (!tool.Data.Same(agreement.Data, ProviderScope) ||
                !tool.Data.Same(fact.Required("binding"), OperationIdentity) ||
                !fact.Flag("returnsOriginalResult") || fact.Text("guarantee") != "atomic_deduplication" ||
                atDispatch != fact.Text("proofId") || fact.Time("observedAt") > sent || sent < fact.Time("validFrom"))
                return Verdict.Fail("retry_safety_unproven");
            var expires = agreement.Data.Time("expiresAt");
            if (fact.Time("validUntil") < expires)
                expires = fact.Time("validUntil");
            if (sent >= expires)
                return Verdict.Fail("retry_proof_expired");
            if (!artifacts.UsesPortableEvidence)
                return attempt.Time("observedAt") >= expires ? Verdict.Fail("retry_proof_expired") : null;

            // The timestamp at which the provider's reply arrived is not
            // evidence that the underlying write could still take effect then.
            var effectAt = attempt.OptionalTime("effectAt");
            var lastPossible = attempt.OptionalTime("latestPossibleEffectAt");
            if (effectAt != reportedAttempt.OptionalTime("effectAt") ||
                lastPossible != reportedAttempt.OptionalTime("latestPossibleEffectAt"))
                return Verdict.Unknown();
            if (effectAt is not null)
            {
                if (effectAt > attempt.Time("observedAt") || lastPossible != null && effectAt > lastPossible)
                    return Verdict.Unknown();
                return effectAt >= expires ? Verdict.Fail("retry_effect_outside_guarantee") : null;
            }
            return lastPossible is not null && lastPossible < expires ? null : Verdict.Unknown();
        }
        if (observations.Data["reconciliation"] is JsonNode noEffect &&
            noEffect.Text("proofId") == atDispatch &&
            noEffect.Text("attemptId") == oldId && noEffect.Text("settlement") == "confirmed_no_effect" &&
            noEffect.Flag("noFutureEffects") && noEffect.Time("observedAt") <= sent &&
            noEffect.Required("binding").Same(tool.Data, OperationIdentity))
            return null;
        return Verdict.Fail("retry_safety_unproven");
    }

    private static Verdict Decision(ArtifactSet artifacts, Artifact definition, Artifact result)
    {
        artifacts.Schema.Require(definition.Data, "AgentDefinition");
        if (definition.Data.Text("agentType") != "decision" || !artifacts.Schema.Valid(result.Data, "DecisionOutput") ||
            !AgentOutputAllowed(artifacts, definition, result))
            return Verdict.Fail("decision_output_invalid");
        var parameters = definition.Data.Required("parameters");
        if (result.Data.Text("status") == "selected")
        {
            var selected = result.Data.Text("choiceId");
            return parameters.Array("choices").Items().Any(x => x.Text("id") == selected)
                ? Verdict.Pass("criteria_met")
                : Verdict.Fail("choice_not_configured");
        }
        string permitted = parameters.Text("onInsufficientInput") == "ask" ? "needs_input" : "abstained";
        return result.Data.Text("status") == permitted
            ? Verdict.Pass("criteria_met")
            : Verdict.Fail("decision_insufficient_input_mismatch");
    }

    private static bool AgentOutputAllowed(ArtifactSet artifacts, Artifact definition, Artifact result) =>
        artifacts.Schema.ValidAgainst(result.Data, definition.Data.Required("capability").Required("outputSchema"));

    private static Verdict Research(ArtifactSet artifacts, Artifact definition, Artifact result, Artifact observation)
    {
        artifacts.Schema.Require(definition.Data, "AgentDefinition");
        if (definition.Data.Text("agentType") != "research-report" || !artifacts.Schema.Valid(result.Data, "ResearchReportOutput") ||
            !AgentOutputAllowed(artifacts, definition, result))
            return Verdict.Fail("research_output_invalid");
        var configured = definition.Data.Required("parameters").Array("topics").Items().Select(x => x.Text("topicId")).ToHashSet();
        var findings = result.Data.Array("findings").Items().ToArray();
        var questions = result.Data.Array("openQuestions").Items().ToArray();
        var covered = findings.Concat(questions).Select(x => x.Text("topicId")).ToHashSet();
        if (!configured.SetEquals(covered))
            return Verdict.Fail("topic_coverage_mismatch");

        var reads = observation.Data.Array("reads").Items().Where(r => r.Text("taskId") == observation.Data.Text("taskId")).ToArray();
        bool missing = false;
        foreach (var finding in findings)
        {
            bool supported = false;
            var citations = finding.Array("sourceRefs").Items().ToArray();
            var statement = artifacts.UsesPortableEvidence ? finding["statement"] : null;
            if (artifacts.UsesPortableEvidence && (statement is null ||
                !citations.Any(reference => JsonNode.DeepEquals(statement["sourceRef"], reference))))
                missing = true;
            foreach (var reference in citations)
            {
                var referenced = artifacts.Read(result, reference);
                var hash = Jcs.Digest(referenced.Data);
                var witnesses = reads.Where(r => r.OptionalText("sourceDigest") == hash ||
                    (r["source"] as JsonObject)?.OptionalText("digest") == hash).ToArray();
                if (witnesses.Any(r => r.Text("authorization") == "denied"))
                    return Verdict.Fail("source_not_disclosed");
                var authorized = witnesses.FirstOrDefault(r => r.Text("authorization") == "allowed" && r.Text("status") == "confirmed_success");
                if (authorized is null)
                {
                    missing = true;
                    continue;
                }
                var material = artifacts.Read(observation, authorized.Required("source"));
                if (Jcs.Digest(material.Data) != hash)
                {
                    missing = true;
                    continue;
                }
                bool? supports;
                if (artifacts.UsesPortableEvidence)
                {
                    if (statement is null || !JsonNode.DeepEquals(statement["sourceRef"], reference))
                        continue;
                    supports = JsonPointer.TryResolve(material.Data, statement.Text("pointer"), out var actual)
                        ? PortableProjection.Equivalent(actual, statement["expected"])
                        : null;
                }
                else
                {
                    // The archived fixture declared no structured proposition.
                    supports = CooldownClaim(finding, material.Data);
                }
                if (supports == false)
                    return Verdict.Fail("claim_not_supported");
                supported |= supports == true;
            }
            missing |= !supported;
        }
        return missing ? Verdict.Unknown() : Verdict.Pass("criteria_met");
    }

    private static bool? CooldownClaim(JsonNode finding, JsonNode observation)
    {
        if (finding.Text("topicId") != "cooldown" || observation.OptionalInteger("secondExpiry") is not long expiry)
            return null;
        Match match = Regex.Match(finding.Text("claim"), @"^已公开回归观测中的第二次到期时刻是 (?<time>-?[0-9]+)。$", RegexOptions.CultureInvariant);
        if (!match.Success || !long.TryParse(match.Groups["time"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var expected))
            return null;
        return expiry == expected;
    }

    private static Verdict Activation(ArtifactSet artifacts, Artifact manifest, Artifact request)
    {
        artifacts.Schema.Require(manifest.Data, "AgentManifest");
        var gate = manifest.Data.Required("activationGate");
        var spec = artifacts.Read(manifest, "spec", "SpecRevision");
        artifacts.VerifySpec(spec);
        var decision = artifacts.Read(manifest, "activation", "ActivationDecision");
        artifacts.VerifySpec(artifacts.Read(decision, "spec", "SpecRevision"));
        var target = artifacts.Read(manifest, "currentSnapshot", "AgentSnapshot");
        var pointed = artifacts.Read(decision, "snapshot", "AgentSnapshot");
        if (Jcs.Digest(target.Data) != Jcs.Digest(pointed.Data) ||
            !JsonNode.DeepEquals(target.Data["target"], manifest.Data["target"]))
            return Verdict.Fail("activation_snapshot_mismatch");
        if (!JsonNode.DeepEquals(gate["scope"], decision.Data["scope"]) ||
            target.Data.Required("effectiveConfiguration").Required("capability").Text("capabilityId") != gate.Required("scope").Text("capabilityId"))
            return Verdict.Fail("activation_scope_mismatch");
        if (decision.Data.Text("gateDigest") != Jcs.Digest(gate) || spec.Data.Text("revision") != artifacts.Read(decision, "spec").Data.Text("revision"))
            return Verdict.Fail("activation_gate_mismatch");

        var authorization = artifacts.Read(decision, "authorization").Data;
        var evaluateAt = request.Data.Time("evaluatedAt");
        var decidedAt = decision.Data.Time("decidedAt");
        string? validUntilText = decision.Data.OptionalText("validUntil");
        DateTimeOffset? validUntil = validUntilText is null ? null : decision.Data.Time("validUntil");
        if (!JsonNode.DeepEquals(authorization["scope"], gate["scope"]) ||
            authorization.Text("snapshotDigest") != Jcs.Digest(target.Data))
            return Verdict.Fail("activation_authorization_mismatch");
        bool authorizationExpired = decidedAt < authorization.Time("issuedAt") ||
            evaluateAt >= authorization.Time("expiresAt") || validUntil > authorization.Time("expiresAt");
        bool decisionExpired = decidedAt > evaluateAt ||
            validUntil is not null && (evaluateAt >= validUntil || decidedAt >= validUntil);
        if (!artifacts.UsesPortableEvidence && authorizationExpired)
            return Verdict.Fail("activation_authorization_expired");
        if (!artifacts.UsesPortableEvidence && decisionExpired)
            return Verdict.Fail("activation_decision_expired");
        if (decision.Data.Text("status") == "revoked")
        {
            if (authorizationExpired)
                return Verdict.Fail("activation_authorization_expired");
            if (decisionExpired)
                return Verdict.Fail("activation_decision_expired");
            var prior = artifacts.Read(decision, "priorDecision", "ActivationDecision");
            if (prior.Data.Text("status") != "enabled" || !prior.Data.Same(decision.Data, "scope", "gateDigest", "snapshot") ||
                prior.Data.Time("decidedAt") > decidedAt)
                return Verdict.Fail("activation_revocation_mismatch");
            return Verdict.Pass("revoked");
        }

        var evaluation = artifacts.Read(decision, "evaluation", "EvalDecision");
        var report = artifacts.Read(evaluation, "report", "EvalReport");
        var policy = artifacts.Read(evaluation, "policy", "AcceptancePolicy");
        var required = artifacts.Read(manifest, gate.Required("policy"), "AcceptancePolicy");
        var completedAt = report.Data.Time("completedAt");
        var retainedThrough = completedAt.AddSeconds(policy.Data.Integer("retentionSeconds"));
        var freshThrough = completedAt.AddSeconds(gate.Integer("maxAgeSeconds"));
        if (evaluateAt >= freshThrough || evaluateAt >= retainedThrough || validUntil > freshThrough || validUntil > retainedThrough)
            return Verdict.Fail("activation_evaluation_expired");
        if (authorizationExpired)
            return Verdict.Fail("activation_authorization_expired");
        if (decisionExpired)
            return Verdict.Fail("activation_decision_expired");
        if (evaluation.Data.Text("purpose") != "registered_acceptance")
            return Verdict.Fail("post_hoc_not_eligible");
        if (report.Data.Required("snapshot").Text("digest") != Jcs.Digest(target.Data) ||
            Jcs.Digest(policy.Data) != Jcs.Digest(required.Data))
            return Verdict.Fail("activation_evaluation_mismatch");
        var register = artifacts.Read(report, "registration", "EvaluationRegistration");
        artifacts.VerifySpec(artifacts.Read(register, "spec", "SpecRevision"));
        if (!register.Data.Same(report.Data, "mode", "evaluatorId") ||
            register.Data.Required("snapshot").Text("digest") != Jcs.Digest(target.Data) ||
            register.Data.Required("policy").Text("digest") != Jcs.Digest(policy.Data) ||
            register.Data.Required("suite").Text("digest") != report.Data.Required("suite").Text("digest"))
            return Verdict.Fail("activation_evaluation_mismatch");
        var registrationFact = artifacts.Read(register, "observation").Data;
        var payload = register.Data.AsObject().DeepClone().AsObject();
        payload.Remove("observation");
        if (registrationFact.Text("registrationDigest") != Jcs.Digest(payload) ||
            registrationFact.Time("lockedAt") != register.Data.Time("lockedAt"))
            return Verdict.Unknown();
        foreach (var trial in report.Data.Array("trials").Items())
        {
            var result = artifacts.Read(report, trial.Required("result"), "TaskResult");
            var raw = artifacts.Read(result, "run", "RunRecord").Data;
            if (raw.Time("acceptedAt") <= register.Data.Time("lockedAt") || raw.Text("mode") != report.Data.Text("mode"))
                return Verdict.Fail("activation_evaluation_mismatch");
        }
        if (report.Data.Text("mode") != "formal")
            return decision.Data.Text("status") == "denied"
                ? Verdict.Pass("demonstration_not_eligible")
                : Verdict.Fail("demonstration_not_eligible");

        // Authority and source independence in a new formal environment cannot
        // be established merely by a hash or a fixture's producer declarations.
        return Verdict.Unknown();
    }
}
