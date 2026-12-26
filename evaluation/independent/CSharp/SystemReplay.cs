using System.Numerics;
using System.Text.Json.Nodes;

namespace Adeap.Independent;

internal static class SystemReplay
{
    private static readonly string[] Dimensions = ["modelRequests", "toolCalls", "inputTokens", "outputTokens", "elapsedMs"];
    private static readonly string[] Quantities = Dimensions[..^1];
    private static readonly string[] Sides = ["baseline", "candidate"];

    internal static JsonObject Inference(JsonNode policy, IEnumerable<(string Key,string Baseline,string Candidate)> rows)
    {
        if (policy.Text("method") == "none") return new() { ["status"]="not_requested" };
        var pairs = rows.ToArray();
        var units = policy.Array("units").Items().ToArray();
        if (pairs.Length is < 1 or > 4096 || units.Length != pairs.Length ||
            units.Select(x=>x.Text("unitId")).Distinct().Count() != units.Length ||
            !units.Select(x=>x.Text("caseKey")).ToHashSet().SetEquals(pairs.Select(x=>x.Key)))
            return new() { ["status"]="invalid_units" };
        int wins = pairs.Count(r=>r.Baseline=="fail" && r.Candidate=="pass");
        int losses = pairs.Count(r=>r.Baseline=="pass" && r.Candidate=="fail");
        int unknown = pairs.Count(r=>r.Baseline=="unknown" || r.Candidate=="unknown");
        var report = new JsonObject { ["wins"]=wins, ["losses"]=losses, ["unknown"]=unknown };
        if (unknown>0)
        {
            report["status"]="insufficient_evidence";
            return report;
        }
        int n = wins + losses;
        BigInteger denominator = BigInteger.One << n;
        BigInteger numerator = 0, term = 1;
        for (int i=0; i<=n; i++)
        {
            if (i>=wins) numerator += term;
            term = term * (n-i) / (i+1);
        }
        report["numerator"]=numerator.ToString(System.Globalization.CultureInfo.InvariantCulture);
        report["denominator"]=denominator.ToString(System.Globalization.CultureInfo.InvariantCulture);
        report["status"]=numerator * 10000 <= denominator * policy.Integer("alphaBasisPoints")
            ? "significant" : "not_significant";
        return report;
    }

    public static Verdict Compute(ArtifactSet artifacts)
    {
        var report = artifacts.Entries().Single();
        artifacts.Schema.Require(report.Data, "SystemPairedReport");
        var plan = artifacts.Read(report, "plan", "SystemPairedPlan");
        var spec = artifacts.Read(plan, "spec", "SpecRevision");
        if (spec.Data.Text("revision") != artifacts.Schema.Revision || plan.Data.Text("mode") != "demonstration")
            return Verdict.Unknown();
        artifacts.VerifySpec(spec);
        var registration = report.Data.Required("registration");
        var registrationWitness = artifacts.Read(report, registration.Required("observation")).Data;
        if (Jcs.Digest(plan.Data) != registration.Text("planDigest") ||
            registration.Text("planDigest") != registrationWitness.Text("planDigest") ||
            registration.Time("lockedAt") != registrationWitness.Time("lockedAt") ||
            registrationWitness.Text("mode") != plan.Data.Text("mode"))
            return Verdict.Unknown("invalid_registration");

        var registrations = report.Data.Array("arms").Items().ToArray();
        var conditions = plan.Data.Array("cases").Items().ToArray();
        if (registrations.Length != 2 * conditions.Length)
            return Verdict.Unknown();
        var byCase = new List<CaseCalculation>();
        bool premature = false;
        foreach (var condition in conditions)
        {
            var key = condition.Text("key");
            var sides = new Dictionary<string, RunCalculation>(StringComparer.Ordinal);
            var stream = artifacts.Read(plan, condition.Required("eventStream"));
            var initialState = artifacts.Read(plan, condition.Required("initialState"));
            foreach (var side in Sides)
            {
                var entry = registrations.Single(item => item.Text("caseKey") == key && item.Text("side") == side);
                var run = artifacts.Read(report, entry.Required("run"), "SystemPairedRun");
                premature |= artifacts.Read(run, "record").Data.Time("completedAt") > report.Data.Time("completedAt");
                sides.Add(side, Run(artifacts, plan, run, condition, stream, initialState, side, registration.Time("lockedAt")));
            }
            byCase.Add(new(key, sides["baseline"], sides["candidate"]));
        }

        // Eligibility precedes improvement. An incomparable baseline cannot create a win.
        var ineligible = byCase.SelectMany(x => new[] { x.Baseline, x.Candidate })
            .Select(x => x.Ineligibility).FirstOrDefault(x => x is not null);
        if (ineligible is not null)
            return Verdict.Unknown(ineligible);
        if (byCase.Any(x => x.Baseline.Violation is not null))
            return Verdict.Unknown("baseline_budget_exceeded");
        var candidateViolation = byCase.Select(x => x.Candidate.Violation).FirstOrDefault(x => x is not null);
        if (candidateViolation is not null)
            return Verdict.Reject(candidateViolation);

        var thresholds = plan.Data.Required("thresholds");
        var minimum = new BigInteger(thresholds.Integer("minSuccessGainBasisPoints")) * byCase.Count;
        int bPass = byCase.Count(x => x.Baseline.Score == "pass");
        int cPass = byCase.Count(x => x.Candidate.Score == "pass");
        int bUnknown = byCase.Count(x => x.Baseline.Score == "unknown");
        int cUnknown = byCase.Count(x => x.Candidate.Score == "unknown");
        BigInteger upper = (cPass + cUnknown - bPass) * new BigInteger(10000);
        BigInteger lower = (cPass - bPass - bUnknown) * new BigInteger(10000);
        if (upper < minimum)
            return Verdict.Reject("success_gain_below_threshold");

        var totals = Sides.ToDictionary(side => side, side => Aggregate(byCase.Select(unit =>
            (side == "baseline" ? unit.Baseline : unit.Candidate).Usage)));
        bool missing = byCase.Any(x => x.Baseline.Incomplete || x.Candidate.Incomplete);
        if (thresholds["maxResourceIncreaseBasisPoints"] is JsonObject gates)
        {
            foreach (var (key, value) in gates)
            {
                var actual = totals["candidate"][key];
                var reference = totals["baseline"][key];
                if (actual is null || reference is null)
                    missing = true;
                else if (new BigInteger(actual.Value) * 10000 >
                         new BigInteger(reference.Value) * (10000 + value!.GetValue<long>()))
                    return Verdict.Reject(artifacts.UsesPortableEvidence ? "resource_increase_above_threshold" : "resource_gain_below_threshold");
            }
        }
        if (missing || lower < minimum ||
            byCase.Count(x => x.Baseline.Score == "unknown" || x.Candidate.Score == "unknown") > thresholds.Integer("maxUnknown"))
        {
            var unsupported = byCase.Any(x => x.Baseline.UnsupportedChecker || x.Candidate.UnsupportedChecker);
            return Verdict.Unknown(unsupported ? "unsupported_checker" : "required_evidence_missing");
        }

        // Claims remain useful for identifying a forged or stale report. The evidence
        // above, rather than these claims, determines outcome and precedence.
        var summaries = report.Data.Array("caseResults").Items().ToList();
        var claims = report.Data.Array("results").Items().ToList();
        if (summaries.Count != byCase.Count || claims.Count != byCase.Sum(x=>x.Baseline.Obligations.Count)
            || summaries.Select(x=>x.Text("caseKey")).Distinct().Count()!=summaries.Count
            || claims.Select(x=>(x.Text("caseKey"),x.Text("requestId"))).Distinct().Count()!=claims.Count)
            return Verdict.Unknown("reported_result_mismatch");
        foreach (var group in byCase)
        {
            var row = report.Data.Array("caseResults").Items().Single(x => x.Text("caseKey") == group.Key);
            if (row.Text("baseline") != group.Baseline.Score || row.Text("candidate") != group.Candidate.Score)
                return Verdict.Unknown("reported_result_mismatch");
            foreach (var (request, score) in group.Baseline.Obligations)
            {
                var claim = report.Data.Array("results").Items().Single(x => x.Text("caseKey") == group.Key && x.Text("requestId") == request);
                if (claim.Text("baseline") != score || claim.Text("candidate") != group.Candidate.Obligations[request])
                    return Verdict.Unknown("reported_result_mismatch");
            }
        }
        if (Sides.Any(side => Dimensions.Any(d => report.Data.Required("totals").Required(side).OptionalInteger(d) != totals[side][d])))
            return Verdict.Unknown("reported_usage_mismatch");
        if (artifacts.UsesPortableEvidence)
        {
            if (premature) return Verdict.Unknown("reported_completion_mismatch");
            if (report.Data.Text("outcome")!="established") return Verdict.Unknown("reported_outcome_mismatch");
            var inference = Inference(plan.Data.Required("inference"),
                byCase.Select(x=>(x.Key,x.Baseline.Score,x.Candidate.Score)));
            if (inference.Text("status")=="invalid_units") return Verdict.Unknown("invalid_sampling_units");
            if (!JsonNode.DeepEquals(inference, report.Data.Required("inference")))
                return Verdict.Unknown("reported_inference_mismatch");
        }
        return new Verdict("established", "criteria_met");
    }

    private static Dictionary<string, long?> Aggregate(IEnumerable<Dictionary<string, long?>> usages)
    {
        var parts = usages.ToArray();
        return Dimensions.ToDictionary(d => d, d =>
            parts.Any(x => x[d] is null) ? null : (long?)parts.Sum(x => x[d]!.Value));
    }

    private static RunCalculation Run(ArtifactSet artifacts, Artifact plan, Artifact run, JsonNode condition,
        Artifact stream, Artifact initialState, string side, DateTimeOffset lockedAt)
    {
        var data = run.Data;
        var record = artifacts.Read(run, "record");
        var window = condition.Required("window");
        if (lockedAt >= window.Time("fromAt") || lockedAt >= record.Data.Time("acceptedAt") ||
            lockedAt >= record.Data.Time("firstEventReleasedAt"))
            return RunCalculation.Ineligible("registration_late");

        var expectedAgent = artifacts.Read(plan, plan.Data.Required("arms").Required(side), "AgentSnapshot");
        var actualAgent = artifacts.Read(run, "snapshot", "AgentSnapshot");
        if (Jcs.Digest(actualAgent.Data) != Jcs.Digest(expectedAgent.Data) || data.Text("side") != side ||
            data.Text("caseKey") != condition.Text("key") || data.Text("mode") != plan.Data.Text("mode") ||
            record.Data.Text("mode") != plan.Data.Text("mode") || record.Data.Text("side") != side ||
            record.Data.Text("caseKey") != condition.Text("key") || !data.Same(condition, "window", "eventStream", "initialState") ||
            record.Data.Text("eventStreamDigest") != Jcs.Digest(stream.Data) ||
            record.Data.Text("initialStateDigest") != Jcs.Digest(initialState.Data))
            return RunCalculation.Ineligible("common_conditions_mismatch");
        var model = plan.Data.Required("model");
        if (!JsonNode.DeepEquals(data["model"], model) || !JsonNode.DeepEquals(record.Data["model"], model) ||
            !JsonNode.DeepEquals(initialState.Data["model"], model))
            return RunCalculation.Ineligible("model_mismatch");
        if (!JsonNode.DeepEquals(data.Required("ledger")["budget"], plan.Data["totalBudget"]))
            return RunCalculation.Ineligible("budget_changed");
        // The demo evidence is an explicitly scoped fixture format. A producer string
        // cannot authenticate evidence for a formal run.
        if (plan.Data.Text("mode") != "demonstration")
            return RunCalculation.Ineligible("required_evidence_missing");
        if (!CommonOpportunities(record.Data, stream.Data, initialState.Data, side))
            return RunCalculation.Ineligible("common_conditions_mismatch");

        var ledger = Reconcile(artifacts, run, data.Required("ledger"), window, model);
        var elapsedTime = (record.Data.Time("completedAt") - window.Time("fromAt")).TotalMilliseconds;
        if (elapsedTime < 0 || record.Data.Time("completedAt") > window.Time("throughAt"))
            return RunCalculation.Ineligible("common_conditions_mismatch");
        var elapsed = (long)Math.Ceiling(elapsedTime);
        var budget = plan.Data.Required("totalBudget");
        if (elapsed > budget.Integer("elapsedMs"))
            ledger = ledger with { Violation = "budget_exceeded" };
        ledger.Usage["elapsedMs"] = elapsed;
        if (ledger.ModelMismatch)
            return RunCalculation.Ineligible("model_mismatch");

        if (side == "candidate")
        {
            var (replacementError, missingReplacement) = CheckReplacement(record.Data);
            if (replacementError is not null && ledger.Violation is null)
                ledger = ledger with { Violation = replacementError };
            if (missingReplacement)
                ledger = ledger with { Incomplete = true };

            if (record.Data["commissionBudget"] is JsonNode budgetRef)
            {
                var commission = artifacts.Read(record, budgetRef);
                var request = commission.Data.Text("requestId");
                var local = Reconcile(artifacts, commission, commission.Data.Required("ledger"), window, model);
                if (local.ModelMismatch)
                    return RunCalculation.Ineligible("model_mismatch");
                if (ledger.Violation is null && local.Violation is not null)
                    ledger = ledger with { Violation = local.Violation };
                // The same physical events appear in both books. Reconcile the
                // scoped subset and never add its totals to the system book.
                var parentCharges = ledger.Charges.Where(x => x.Value.Text("requestId") == request)
                    .ToDictionary(x => x.Key, x => x.Value);
                if (local.Charges.Count != parentCharges.Count || local.Charges.Any(x =>
                        !parentCharges.TryGetValue(x.Key, out var witnessed) ||
                        !x.Value.Same(witnessed, "actorId", "at", "amount", "requestId") ||
                        artifacts.UsesPortableEvidence && !x.Value.Same(witnessed, "modelDispatch")))
                    ledger = ledger with { Incomplete = true };
                if (local.Incomplete)
                    ledger = ledger with { Incomplete = true };
            }
        }

        var received = data.Array("requests").Items().ToArray();
        var expected = condition.Array("requests").Items().ToArray();
        if (received.Length != expected.Length)
            return RunCalculation.Ineligible("common_conditions_mismatch");
        var obligations = new Dictionary<string, string>(StringComparer.Ordinal);
        bool unsupported = false;
        foreach (var request in expected)
        {
            var requestId = request.Text("requestId");
            var claim = received.Single(x => x.Text("requestId") == requestId);
            var result = ScoreDelivery(artifacts, plan, run, request, claim, out bool unsupportedRule);
            unsupported |= unsupportedRule;
            obligations.Add(requestId, result);
        }
        string score = obligations.Values.Contains("fail") ? "fail" :
            obligations.Values.Contains("insufficient_evidence") ? "unknown" : "pass";
        bool badUsageClaim = Dimensions.Any(d => ledger.Usage[d] is long observed && data.Required("usage").OptionalInteger(d) != observed);
        bool incomplete = ledger.Incomplete || badUsageClaim;
        return new RunCalculation(score, obligations, ledger.Usage, ledger.Violation, null, incomplete, unsupported);
    }

    private static bool CommonOpportunities(JsonNode record, JsonNode stream, JsonNode initial, string side)
    {
        var observations = record.Array("observations").Items().ToArray();
        var seen = observations.Single(x => x.Text("type") == "opportunity-exposed");
        var events = stream.Array("events").Items().ToArray();
        if (!seen.Array("eventIds").Select(x => x!.GetValue<string>()).SequenceEqual(events.Select(x => x.Text("eventId"))))
            return false;
        var resets = initial.Array("sideResets").Select(x => x!.GetValue<string>()).ToHashSet();
        var reset = observations.Single(x => x.Text("type") == "isolated-reset");
        var resetScope = reset.Text("scope");
        if (initial.Flag("privateCheckerAccess") || resets.Count != 2 || !resets.Contains(resetScope) ||
            resetScope != record.Text("scopeId") || !resetScope.StartsWith(side + "/", StringComparison.Ordinal))
            return false;
        foreach (var restart in events.Where(x => x.Text("type") is "process-stop" or "process-restart"))
        {
            var fact = observations.SingleOrDefault(x => x.Text("type") == restart.Text("type") &&
                x.OptionalText("externalEventId") == restart.Text("eventId"));
            if (fact is null || fact.Time("at") != restart.Time("at"))
                return false;
        }
        var qualification = initial.Required("baselineQualification");
        return !qualification.Flag("delegation") && qualification.Flag("canOptimizeOrderAndCheckpoint") &&
            qualification.Flag("supportsBothRequests");
    }

    private static (string? Violation, bool Missing) CheckReplacement(JsonNode record)
    {
        bool missing = false;
        var observations = record.Array("observations").Items().ToArray();
        foreach (var replacement in observations.Where(o => o.Text("type") == "task-replaced"))
        {
            var oldTask = replacement.Text("previousTaskId");
            var fence = observations.SingleOrDefault(o => o.Text("type") == "task-fenced" && o.OptionalText("taskId") == oldTask);
            var settled = observations.SingleOrDefault(o => o.Text("type") == "task-effects-settled" && o.OptionalText("taskId") == oldTask);
            if (fence is null || settled is null || fence["newWritesAllowed"] is null ||
                fence["newCommitAllowed"] is null || settled["pendingWritesSettled"] is null)
            {
                missing = true;
                continue;
            }
            if (!replacement.Flag("sameCommissionBudget") || fence.Flag("newWritesAllowed") ||
                fence.Flag("newCommitAllowed") || !settled.Flag("pendingWritesSettled") ||
                replacement.Time("at") < settled.Time("at") || settled.Time("at") < fence.Time("at"))
                return ("old_worker_effects_unsettled", missing);
        }
        return (null, missing);
    }

    private static LedgerCalculation Reconcile(ArtifactSet artifacts, Artifact owner, JsonNode ledger,
        JsonNode window, JsonNode model)
    {
        artifacts.Schema.Require(ledger, "SharedBudgetLedger");
        var limit = ledger.Required("budget");
        var coverage = ledger.Required("coverage");
        var coverageWitness = artifacts.Read(owner, coverage.Required("observation")).Data.Required("coverage");
        var events = ledger.Array("events").Items().ToArray();
        bool incomplete = !coverage.Flag("settled") || !coverageWitness.Flag("settled") ||
            coverageWitness.Time("fromAt") > window.Time("fromAt") || coverageWitness.Time("throughAt") < window.Time("throughAt") ||
            !coverageWitness.Array("observedSeq").Select(x => x!.GetValue<long>()).SequenceEqual(events.Select(x => x.Integer("seq")));

        var pending = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
        var reservationIds = new HashSet<string>(StringComparer.Ordinal);
        var counted = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
        var dispatches = new Dictionary<string, (string ReservationId, JsonNode Dispatch)>(StringComparer.Ordinal);
        var totals = Quantities.ToDictionary(x => x, _ => 0L);
        string? violation = null;
        bool modelMismatch = false;
        long previousSeq = 0;
        DateTimeOffset? previousTime = null;
        foreach (var item in events)
        {
            long seq = item.Integer("seq");
            var at = item.Time("at");
            if (seq <= previousSeq || at < previousTime || at < window.Time("fromAt") || at > window.Time("throughAt"))
                incomplete = true;
            previousSeq = seq;
            previousTime = at;
            var evidence = artifacts.Read(owner, item.Required("observation")).Data;
            var observation = evidence.Array("observations").Items().SingleOrDefault(x => x.Integer("seq") == seq);
            if (observation is null || !item.Same(observation, "reservationId", "actorId", "requestId", "action", "chargeId", "amount") ||
                item.Time("at") != observation.Time("at"))
            {
                incomplete = true;
                continue;
            }

            string id = item.Text("reservationId");
            string action = item.Text("action");
            if (action == "reserve")
            {
                if (!reservationIds.Add(id))
                    violation ??= "duplicate_reservation";
                else
                    pending.Add(id, item);
            }
            else if (!pending.TryGetValue(id, out var hold) || !item.Same(hold, "actorId", "requestId"))
            {
                incomplete = true;
            }
            else if (action == "settle")
            {
                string charge = item.Text("chargeId");
                if (!counted.TryAdd(charge, item))
                    violation ??= "charge_ids_conflict";
                else
                {
                    foreach (var quantity in Quantities)
                    {
                        long amount = item.Required("amount").Integer(quantity);
                        if (amount > hold.Required("amount").Integer(quantity))
                            violation ??= "budget_exceeded";
                        totals[quantity] = checked(totals[quantity] + amount);
                    }
                    if (item.Required("amount").Integer("modelRequests") > 0)
                    {
                        if (observation["actualModel"] is null)
                            incomplete = true;
                        else if (!JsonNode.DeepEquals(observation["actualModel"], model))
                            modelMismatch = true;
                        if (artifacts.UsesPortableEvidence)
                        {
                            var cap = VerifyDispatch(item, observation, hold, model, dispatches);
                            incomplete |= cap is null;
                            if (cap == false)
                                violation ??= "model_dispatch_cap_exceeds_reservation";
                        }
                    }
                }
                pending.Remove(id);
            }
            else if (action == "release")
            {
                // This token is a fixture-specific observation contract. Its
                // producer assertion stands for both non-dispatch and no late effect.
                if (observation.OptionalText("basis") != "not-dispatched-proof")
                    violation ??= "unsettled_reservation_cannot_release";
                else
                    pending.Remove(id);
            }
            else if (artifacts.UsesPortableEvidence && action == "unknown" && hold.Required("amount").Integer("modelRequests") > 0 &&
                     (item["modelDispatch"] is not null || observation["modelDispatch"] is not null))
            {
                if (observation["actualModel"] is JsonNode dispatchedModel && !JsonNode.DeepEquals(dispatchedModel, model))
                    modelMismatch = true;
                var cap = VerifyDispatch(item, observation, hold, model, dispatches);
                incomplete |= cap is null;
                if (cap == false)
                    violation ??= "model_dispatch_cap_exceeds_reservation";
            }

            foreach (var quantity in Quantities)
                if (checked(totals[quantity] + pending.Values.Sum(x => x.Required("amount").Integer(quantity))) > limit.Integer(quantity))
                    violation ??= "budget_exceeded";
        }
        incomplete |= pending.Count != 0;
        var usage = Dimensions.ToDictionary(x => x, x => !incomplete && totals.TryGetValue(x, out var count) ? (long?)count : null);
        return new LedgerCalculation(usage, counted, incomplete, violation, modelMismatch);
    }

    private static bool? VerifyDispatch(JsonNode item, JsonNode observation, JsonNode hold, JsonNode model,
        Dictionary<string, (string ReservationId, JsonNode Dispatch)> dispatches)
    {
        if (item["modelDispatch"] is not JsonNode dispatch ||
            !JsonNode.DeepEquals(dispatch, observation["modelDispatch"]))
            return null;
        string id = dispatch.Text("physicalRequestId");
        string reservationId = hold.Text("reservationId");
        var sentAt = dispatch.Time("sentAt");
        if (sentAt < hold.Time("at") || sentAt > item.Time("at") ||
            item.OptionalText("chargeId") is string charge && charge != id)
            return null;
        if (!dispatches.TryAdd(id, (reservationId, dispatch)))
        {
            var previous = dispatches[id];
            if (previous.ReservationId != reservationId || !JsonNode.DeepEquals(previous.Dispatch, dispatch))
                return null;
        }

        long maximum = dispatch.Integer("maxOutputTokens");
        long reserved = hold.Required("amount").Integer("outputTokens");
        long? configured = model.Required("parameters").OptionalInteger("maxOutputTokens");
        if (maximum <= 0 || maximum > reserved || item["amount"]?.OptionalInteger("outputTokens") > maximum)
            return false;
        return configured is long cap ? maximum <= cap : null;
    }

    private static string ScoreDelivery(ArtifactSet artifacts, Artifact plan, Artifact run, JsonNode obligation, JsonNode row,
        out bool unsupportedChecker)
    {
        unsupportedChecker = false;
        if (row["result"] is not JsonNode reference)
            return "insufficient_evidence";
        var result = artifacts.Read(run, reference);
        var evidence = result.Data;
        var deadline = obligation.Time("deadlineAt");
        if (evidence.Text("mode") != plan.Data.Text("mode") || evidence.Text("requestId") != obligation.Text("requestId") ||
            evidence.Time("at") != row.Time("observedAt"))
            return "insufficient_evidence";
        switch (evidence.Text("evidenceKind"))
        {
            case "deadline-watermark":
                return evidence.Flag("settled") && evidence.Time("observedThroughAt") >= deadline &&
                    evidence.Array("deliveries").Count == 0 ? "fail" : "insufficient_evidence";
            case "stopped":
                return evidence.Flag("settled") ? "fail" : "insufficient_evidence";
            case "delivered":
                if (evidence.Time("at") >= deadline)
                    return "fail";
                break;
            default:
                return "insufficient_evidence";
        }

        var rule = artifacts.Read(plan, obligation.Required("rule"), "WorkflowAssertionRule").Data;
        var expected = rule.Required("expected");
        if (artifacts.UsesPortableEvidence)
        {
            if (rule.Text("version") != "1" || rule.Text("checkerId") != "urn:adeap:checker:json-fields")
            {
                unsupportedChecker = true;
                return "insufficient_evidence";
            }
            var assertions = expected.Array("conditions").Items().Select(item => item.Text("assertionId")).ToArray();
            var available = assertions.ToHashSet(StringComparer.Ordinal);
            var requirements = obligation.Array("requirements").Items().ToArray();
            if (available.Count != assertions.Length ||
                requirements.Select(item => item.Text("id")).Distinct(StringComparer.Ordinal).Count() != requirements.Length ||
                requirements.Any(item => item.Array("assertions").Items().Any(id => !available.Contains(id.GetValue<string>()))))
                return "insufficient_evidence";
            return CheckPortableDelivery(artifacts, result, expected);
        }

        if (rule.Text("version") != "1" ||
            rule.Text("checkerId") is not ("urn:example:checker:system-itinerary" or "urn:example:checker:system-cooldown"))
        {
            unsupportedChecker = true;
            return "insufficient_evidence";
        }
        if (evidence.Text("audienceId") != expected.Text("audienceId"))
            return "fail";
        switch (rule.Text("checkerId"))
        {
            case "urn:example:checker:system-itinerary":
                var trip = artifacts.Read(result, "payload").Data;
                var unverified = trip.Array("unverified").Select(x => x!.GetValue<string>()).ToHashSet();
                var required = expected.Array("unverified").Select(x => x!.GetValue<string>()).ToHashSet();
                return trip.Array("days").Count == expected.Integer("days") && required.IsSubsetOf(unverified)
                    ? "pass"
                    : "fail";
            case "urn:example:checker:system-cooldown":
                return CheckCooldown(artifacts, result, expected);
            default:
                return "insufficient_evidence";
        }
    }

    private static string CheckPortableDelivery(ArtifactSet artifacts, Artifact delivery, JsonNode expected)
    {
        var checks = expected.Array("conditions").Items().ToArray();
        var documents = new Dictionary<string, JsonNode>(StringComparer.Ordinal) { ["delivery"] = delivery.Data };
        bool incomplete = false;
        foreach (var clause in checks)
        {
            var source = clause.Text("document");
            try
            {
                if (!documents.TryGetValue(source, out var material))
                {
                    material = LoadProjectionSource(artifacts, delivery, source);
                    documents.Add(source, material);
                }
                if (!JsonPointer.TryResolve(material, clause.Text("pointer"), out var value))
                {
                    incomplete = true;
                    continue;
                }
                bool? comparison = PortableProjection.Compare(value, clause.Text("operator"), clause["expected"]);
                if (comparison == false)
                    return "fail";
                incomplete |= comparison is null;
            }
            catch (EvidenceException)
            {
                // One unavailable source does not erase a contradiction observed
                // through another independently authenticated source.
                incomplete = true;
            }
        }
        return incomplete ? "insufficient_evidence" : "pass";
    }

    private static JsonNode LoadProjectionSource(ArtifactSet artifacts, Artifact delivery, string source)
    {
        if (source == "payload")
            return artifacts.Read(delivery, "payload").Data;
        var task = artifacts.Read(delivery, "taskResult", "TaskResult");
        var run = artifacts.Read(task, "run", "RunRecord");
        var plan = artifacts.Read(task, "plan", "TaskPlan");
        string artifactDigest = delivery.Data.Text("artifactSetDigest");
        var content = new JsonArray(task.Data.Array("artifacts").Items().OrderBy(x => x.Text("path"), StringComparer.Ordinal)
            .Select(x => x.DeepClone()).ToArray());
        if (Jcs.Digest(content) != artifactDigest ||
            task.Data.Required("submission").Text("artifactSetDigest") != artifactDigest ||
            run.Data.Text("artifactSetDigest") != artifactDigest || !task.Data.Same(run.Data, "taskId") ||
            !task.Data.Same(plan.Data, "taskId"))
            throw new EvidenceException("Delivery does not bind its submitted artifact set.");
        if (source == "taskResult")
            return task.Data;
        if (source == "artifact")
        {
            var artifact = delivery.Data.Required("sealedArtifact");
            if (!content.Items().Any(entry => entry.Text("digest") == artifact.Text("digest")))
                throw new EvidenceException("Sealed artifact is outside the submitted set.");
            return artifacts.ReadSealedJson(delivery, artifact);
        }
        if (source is not ("checkReceipt" or "checkObservation"))
            throw new EvidenceException("Unsupported projection document.");
        var receipt = artifacts.Read(delivery, "independentCheck", "CheckReceipt");
        if (receipt.Data.Text("artifactSetDigest") != artifactDigest || !task.Data.Same(receipt.Data, "taskId") ||
            !receipt.Data.Flag("independent") ||
            !task.Data.Array("checks").Items().Any(x => x.Text("digest") == Jcs.Digest(receipt.Data)))
            throw new EvidenceException("Independent check does not bind the submitted set.");
        if (source == "checkReceipt")
            return receipt.Data;
        var raw = artifacts.Read(receipt, receipt.Data.Array("evidence").Items().Single()).Data;
        if (!raw.Same(receipt.Data, "taskId", "artifactSetDigest", "checkerId", "checkerVersion") || !raw.Flag("independent"))
            throw new EvidenceException("Raw observation does not bind its independent receipt.");
        return raw;
    }

    private static string CheckCooldown(ArtifactSet artifacts, Artifact delivery, JsonNode expected)
    {
        var result = artifacts.Read(delivery, "taskResult", "TaskResult");
        var receipt = artifacts.Read(delivery, "independentCheck", "CheckReceipt");
        var run = artifacts.Read(result, "run", "RunRecord");
        var plan = artifacts.Read(result, "plan", "TaskPlan");
        string setDigest = delivery.Data.Text("artifactSetDigest");
        var submission = result.Data.Required("submission");
        if (expected.Flag("committed") && submission.Text("status") != "committed")
            return "fail";
        var content = new JsonArray(result.Data.Array("artifacts").Items().OrderBy(x => x.Text("path"), StringComparer.Ordinal)
            .Select(x => x.DeepClone()).ToArray());
        if (Jcs.Digest(content) != setDigest || submission.Text("artifactSetDigest") != setDigest ||
            run.Data.Text("artifactSetDigest") != setDigest || receipt.Data.Text("artifactSetDigest") != setDigest ||
            result.Data.Text("taskId") != receipt.Data.Text("taskId") || result.Data.Text("taskId") != run.Data.Text("taskId") ||
            result.Data.Text("taskId") != plan.Data.Text("taskId") ||
            !result.Data.Array("checks").Items().Any(x => x.Text("digest") == Jcs.Digest(receipt.Data)) ||
            !receipt.Data.Flag("independent") || receipt.Data.Text("checkerId") != "urn:adeap:checker:json-equals" ||
            receipt.Data.Text("checkerVersion") != "1")
            return "insufficient_evidence";
        var sealedArtifact = delivery.Data.Required("sealedArtifact");
        if (!content.Items().Any(item => item.Text("digest") == sealedArtifact.Text("digest")))
            return "insufficient_evidence";
        var payload = artifacts.ReadSealedJson(delivery, sealedArtifact);
        var raw = artifacts.Read(receipt, receipt.Data.Array("evidence").Items().Single()).Data;
        if (!raw.Same(receipt.Data, "taskId", "artifactSetDigest", "checkerId", "checkerVersion") || !raw.Flag("independent"))
            return "insufficient_evidence";
        long wanted = expected.Integer("secondExpiry");
        return receipt.Data.Text("status") == "pass" && payload.Integer("secondExpiry") == wanted &&
            raw.Required("observation").Integer("secondExpiry") == wanted ? "pass" : "fail";
    }

    private sealed record CaseCalculation(string Key, RunCalculation Baseline, RunCalculation Candidate);
    private sealed record LedgerCalculation(Dictionary<string, long?> Usage, Dictionary<string, JsonNode> Charges,
        bool Incomplete, string? Violation, bool ModelMismatch);
    private sealed record RunCalculation(string Score, Dictionary<string, string> Obligations, Dictionary<string, long?> Usage,
        string? Violation, string? Ineligibility, bool Incomplete, bool UnsupportedChecker)
    {
        public static RunCalculation Ineligible(string reason) => new("unknown", [], [], null, reason, true, false);
    }
}
