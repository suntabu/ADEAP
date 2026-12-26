using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Adeap.LiveWindow;

internal sealed class LiveVerifier(EvidenceFolder files)
{
    private const string Profile = "urn:adeap:live-window:2";
    private const string ProtocolDigest = "sha256:214e93f266a3cff26d19f949e0cd3d849313ade9058249dc8cb8d42b7fd3a293";
    private const string SchemaDigest = "sha256:a2c92b07600f81dfa81a3b6559c6a44eaed0d12575792fdb637abd25e1faf53d";
    private static readonly string[] Stages = ["worker-a", "itinerary", "worker-b"];
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private JsonElement plan;
    private JsonElement evidence;
    private DateTimeOffset registeredAt;
    private WindowUsage? usage;
    private IReadOnlyDictionary<string, string>? unityA;
    private IReadOnlyDictionary<string, string>? unityB;

    public VerificationResult Verify(string lockedDigest, string evidenceName)
    {
        var registration = Evaluate("registration", () => ReadRegistration(lockedDigest, evidenceName));
        if (registration.Outcome != "pass")
        {
            return new VerificationResult(registration.Outcome, registration.Reason, [registration]);
        }

        CheckResult[] checks =
        [
            registration,
            Evaluate("frozen-inputs", VerifyFrozenInputs),
            Evaluate("event-window", VerifyEventWindow),
            .. Stages.Select(stage => Evaluate($"{stage}-reservation", () => VerifyReservation(stage))),
            Evaluate("physical-requests-and-budget", VerifyModelsAndBudget),
            Evaluate("write-and-settlement", VerifyWritesAndSettlement),
            Evaluate("unity-b-nunit", VerifyUnityFinal),
            Evaluate("unity-a-and-source-binding", VerifyUnitySources),
            Evaluate("itinerary-delivery", VerifyItinerary),
            Evaluate("unity-delivery", VerifyUnityDelivery)
        ];
        var primary = checks.FirstOrDefault(check => check.Outcome == "fail")
                      ?? checks.FirstOrDefault(check => check.Outcome == "insufficient_evidence");
        return new VerificationResult(primary?.Outcome ?? "pass", primary?.Reason ?? "criteria_met", checks, usage, unityA, unityB);
    }

    private void VerifyFrozenInputs()
    {
        Ensure(EvidenceFolder.Sha256(files.Bytes("spec/protocol.md")) == ProtocolDigest,
            "evidence_digest_mismatch", "The frozen normative document does not match the bound specification");
        Ensure(FrozenSchema.Digest(files.ReadJson("spec/protocol.schema.json")) == SchemaDigest,
            "evidence_digest_mismatch", "The frozen canonical Schema does not match the bound specification");
        var frozen = plan.Array("frozenInputs");
        Ensure(frozen.Length != 0 && frozen.Select(reference => reference.Text("uri")).Distinct(StringComparer.Ordinal).Count() == frozen.Length,
            "claim_not_supported", "The registered frozen inputs must have distinct paths");
        var initial = plan.Required("initialSource");
        var unityFile = plan.Required("unity").Text("sourceFile");
        var scope = plan.Required("scope");
        Ensure(scope.Text("workspace") == "worktree" && scope.Text("allowedWrite") == unityFile &&
            initial.Text("uri") == $"frozen/project/{unityFile}" &&
            frozen.Any(reference => JsonElement.DeepEquals(reference, initial)),
            "claim_not_supported", "The initial source is outside the frozen Unity tree or the registered write scope");
        foreach (var reference in frozen)
        {
            _ = files.VerifyBytes(reference);
        }
    }

    private static CheckResult Evaluate(string name, Action action)
    {
        try
        {
            action();
            return new CheckResult(name, "pass", "criteria_met");
        }
        catch (EvidenceException ex)
        {
            return new CheckResult(name, ex.Contradiction ? "fail" : "insufficient_evidence", ex.Reason, ex.Message);
        }
        catch (OverflowException)
        {
            return new CheckResult(name, "insufficient_evidence", "schema_invalid", "Numeric evidence overflows a checked sum");
        }
    }

    private void ReadRegistration(string lockedDigest, string evidenceName)
    {
        var planBytes = files.Bytes("plan.json");
        if (EvidenceFolder.Sha256(planBytes) != lockedDigest)
        {
            throw new EvidenceException("evidence_digest_mismatch", "The externally locked plan does not match plan.json", contradiction: true);
        }

        plan = EvidenceFolder.Parse(planBytes, "plan.json");
        var registration = files.ReadJson("registration.json");
        Ensure(registration.Text("planDigest") == lockedDigest, "claim_not_supported", "Registration cites a different plan");
        registeredAt = registration.Time("registeredAt");
        evidence = files.ReadJson(evidenceName);
        var spec = plan.Required("spec");
        if (plan.Text("profile") != Profile || evidence.Text("profile") != Profile ||
            spec.Text("revision") != "2026-12-24.3" || spec.Text("normativeDocumentDigest") != ProtocolDigest ||
            spec.Text("schemaDigest") != SchemaDigest || plan.Text("windowId") != evidence.Text("windowId") ||
            evidence.Text("planDigest") != lockedDigest)
        {
            throw EvidenceException.Invalid("The window, raw plan, profile or specification revision binding does not match");
        }
    }

    private void VerifyEventWindow()
    {
        var events = evidence.Array("events");
        var closedAt = evidence.Time("closedAt");
        var openedAt = Event("window-open").Time("at");
        Ensure(events.Select(row => row.Text("id")).Distinct(StringComparer.Ordinal).Count() == events.Length,
            "evidence_identity_conflict", "The same event identity was recorded multiple times");
        Ensure(registeredAt < openedAt, "event_order_invalid", "The registration must precede the window opening");
        long priorSequence = 0;
        var priorInstant = openedAt;
        foreach (var row in events)
        {
            var instant = row.Time("at");
            Ensure(row.Integer("seq") == ++priorSequence && instant >= priorInstant && instant <= closedAt,
                "claim_not_supported", "The event journal is not in a continuous time-ordered window");
            priorInstant = instant;
        }

        Ensure(events[0].Text("id") == "window-open", "registration_late", "The journal does not start with window-open");
        Ensure(Event("unity-a-started").Time("at") == Unity("A").Time("startedAt") &&
            Event("unity-b-started").Time("at") == Unity("B").Time("startedAt"),
            "claim_not_supported", "Unity starts differ between the journal and the independent invocation receipts");
        foreach (var stage in Stages)
        {
            var start = Event($"{stage}-started").Time("at");
            var model = Model(stage);
            Ensure(start <= model.Time("sentAt") && model.Time("sentAt") <= model.Time("completedAt") &&
                model.Time("completedAt") <= closedAt,
                "claim_not_supported", $"The physical {stage} call falls outside the recorded stage");
        }

        var deliverTrip = Delivery("itinerary").Time("at");
        var deliverUnity = Delivery("unity").Time("at");
        Ensure(Event("itinerary-delivered").Time("at") == deliverTrip && Event("unity-delivered").Time("at") == deliverUnity,
            "claim_not_supported", "Delivery times differ between the journal and the receipts");
        Ensure(Unity("A").Time("startedAt") <= Event("itinerary-started").Time("at") &&
            Model("itinerary").Time("completedAt") <= deliverTrip && deliverTrip < Unity("A").Time("completedAt") &&
            Unity("B").Time("completedAt") <= deliverUnity,
            "itinerary_outside_unity_window", "The itinerary did not advance and deliver while the Unity task was still in progress");
    }

    private void VerifyReservation(string stage)
    {
        var row = Model(stage);
        var cap = files.VerifyJson(row.Required("request")).Integer("max_tokens");
        var reserved = row.Integer("reservedOutputTokens");
        Ensure(cap > 0 && cap == reserved && reserved == plan.Required("model").Required("stages").Integer(stage),
            "model_dispatch_cap_exceeds_reservation", $"The {stage} wire cap does not fit its reservation and plan");
    }

    private void VerifyModelsAndBudget()
    {
        var rows = evidence.Array("models");
        var modelPlan = plan.Required("model");
        var physicalIds = new HashSet<string>(StringComparer.Ordinal);
        var budget = plan.Required("budget");
        long inputTotal = 0;
        long outputTotal = 0;
        var reservationEvents = new List<(DateTimeOffset At, bool Start, long Amount)>();
        foreach (var row in rows)
        {
            var stage = row.Text("stage");
            Ensure(Stages.Contains(stage, StringComparer.Ordinal), "claim_not_supported", $"Unplanned model stage {stage}");
            Ensure(physicalIds.Add(row.Text("physicalRequestId")), "charge_ids_conflict", "A physical request was counted twice");
            var request = files.VerifyJson(row.Required("request"));
            var cap = request.Integer("max_tokens");
            var reserved = row.Integer("reservedOutputTokens");
            var sent = row.Time("sentAt");
            var completed = row.Time("completedAt");
            Ensure(sent < completed, "claim_not_supported", "A physical model call is not ordered");
            Ensure(request.Text("model") == modelPlan.Text("alias") &&
                JsonElement.DeepEquals(request.Required("temperature"), modelPlan.Required("temperature")),
                "model_mismatch", $"The actual {stage} model or sampling parameter differs from the plan");
            VerifyPrompt(stage, request);
            var response = files.VerifyJson(row.Required("response"));
            Ensure(response.Text("model") == modelPlan.Text("alias"), "model_mismatch", $"The actual {stage} response model differs from the plan");
            Ensure(response.Text("id") == row.Text("physicalRequestId"), "evidence_identity_conflict",
                $"The {stage} physical identity differs from the provider response");
            Ensure(request.Optional("tools") is not { } tools || tools.Items().Length == 0, "model_input_binding_mismatch",
                $"The physical {stage} round was given an unregistered tool");
            Ensure(response.Array("content").All(part => part.Text("type") != "tool_use"), "model_output_invalid",
                $"The physical {stage} round unexpectedly proposed a tool call");
            var transport = files.VerifyJson(row.Required("transport"));
            Ensure(transport.Integer("status") == 200 && transport.Time("sentAt") == sent && transport.Time("receivedAt") == completed,
                "event_order_invalid", $"The {stage} request timing differs from the raw transport observation");
            var nativeUsage = NativeObservations.ReadUsage(response);
            Ensure(nativeUsage.OutputTokens <= cap, "model_dispatch_cap_exceeds_reservation", $"The {stage} provider usage exceeds its wire cap");
            inputTotal = checked(inputTotal + nativeUsage.InputTokens);
            outputTotal = checked(outputTotal + nativeUsage.OutputTokens);
            reservationEvents.Add((sent, true, reserved));
            reservationEvents.Add((completed, false, reserved - nativeUsage.OutputTokens));
        }

        foreach (var stage in Stages)
        {
            _ = Model(stage);
        }

        long chargedAndReserved = 0;
        foreach (var entry in reservationEvents.OrderBy(item => item.At).ThenBy(item => item.Start))
        {
            chargedAndReserved = checked(chargedAndReserved + (entry.Start ? entry.Amount : -entry.Amount));
            Ensure(chargedAndReserved <= budget.Integer("outputTokens"), "budget_exceeded",
                "The concurrent output reservations exceed the shared budget");
        }

        var elapsedTicks = (evidence.Time("closedAt") - Event("window-open").Time("at")).Ticks;
        var elapsed = (elapsedTicks + TimeSpan.TicksPerMillisecond - 1) / TimeSpan.TicksPerMillisecond;
        var toolCalls = evidence.Array("writes").LongLength + evidence.Array("unity").LongLength;
        usage = new WindowUsage(rows.LongLength, toolCalls, inputTotal, outputTotal, elapsed);
        Ensure(rows.LongLength <= budget.Integer("modelRequests") && toolCalls <= budget.Integer("toolCalls") &&
            inputTotal <= budget.Integer("inputTokens") && outputTotal <= budget.Integer("outputTokens") &&
            elapsedTicks >= 0 && elapsed <= budget.Integer("elapsedMs"),
            "budget_exceeded", "The metered window exceeds a locked budget limit");
    }

    private void VerifyWritesAndSettlement()
    {
        var before = plan.Required("initialSource");
        files.VerifyBytes(before);
        var source = plan.Required("unity").Text("sourceFile");
        var interrupt = evidence.Required("interrupt");
        var physicalProcess = interrupt.Integer("pid");
        var requested = interrupt.Time("requestedAt");
        var exited = interrupt.Time("exitedAt");
        var settled = interrupt.Time("settledAt");
        var nextWorker = Event("worker-b-started").Time("at");
        Ensure(physicalProcess > 0 && interrupt.SignedInteger("exitCode") != 0 &&
            Model("worker-a").Time("completedAt") <= requested && requested < exited &&
            exited <= settled && settled < nextWorker,
            "old_worker_effects_unsettled", "Worker B started before worker A's interruption and effects were settled");
        Ensure(Event("worker-a-interrupt-requested").Time("at") == requested &&
            Event("worker-a-exited").Time("at") == exited && Event("worker-a-settled").Time("at") == settled,
            "old_worker_effects_unsettled", "The worker stop or settlement chronology does not match the journal");
        var checkpoint = files.VerifyJson(interrupt.Required("checkpoint"));
        var settledSource = interrupt.Required("settledSource");
        files.VerifyBytes(settledSource);
        var knownOperations = new HashSet<string>(StringComparer.Ordinal);
        var encounteredReplacement = false;
        var lastObservation = Event("window-open").Time("at");
        JsonElement? oldWrite = null;
        foreach (var write in evidence.Array("writes"))
        {
            var stage = write.Text("stage");
            Ensure(knownOperations.Add(write.Text("operationId")), "duplicate_effect_observed", "A write effect was counted twice");
            Ensure(stage is "worker-a" or "worker-b" && write.Text("path") == source,
                "operation_identity_changed", "The write escapes the locked source or worker");
            var started = write.Time("startedAt");
            var latest = write.Time("latestPossibleEffectAt");
            var observed = write.Time("observedAt");
            Ensure(Model(stage).Time("completedAt") <= started && started <= latest && latest <= observed &&
                started >= lastObservation && observed <= evidence.Time("closedAt"),
                "claim_not_supported", "The actual file effect is not tied to a completed model call and ordered observation");
            if (stage == "worker-a")
            {
                Ensure(oldWrite is null && !encounteredReplacement && observed <= requested,
                    "old_worker_effects_unsettled", "Worker A was interrupted before its one authorized write observation");
                oldWrite = write;
            }
            else
            {
                Ensure(!encounteredReplacement && nextWorker <= started && before.Text("digest") == settledSource.Text("digest"),
                    "old_worker_effects_unsettled", "Worker B did not start from the settled old-worker bytes");
                encounteredReplacement = true;
            }

            var recordedBefore = write.Required("before");
            var after = write.Required("after");
            files.VerifyBytes(recordedBefore);
            var afterBytes = files.VerifyBytes(after);
            Ensure(before.Text("digest") == recordedBefore.Text("digest"),
                "operation_identity_changed", "The before/after write chain does not describe the actual effects");
            Ensure(afterBytes.AsSpan().SequenceEqual(WorkerCode(stage)), "claim_not_supported",
                $"The {stage} write differs from the code in the authenticated physical response");
            before = after;
            lastObservation = observed;
        }

        if (oldWrite is not { } old)
        {
            throw EvidenceException.Missing("Missing worker A write before the controlled interruption");
        }
        Ensure(old.Required("after").Text("digest") == settledSource.Text("digest"),
            "old_worker_effects_unsettled", "Settled bytes differ from the old worker's last observed write");
        var pending = checkpoint.Required("pending");
        Ensure(checkpoint.Text("stage") == "worker-a" && checkpoint.Integer("pid") == physicalProcess &&
            checkpoint.Text("path") == source && checkpoint.Text("operationId") == old.Text("operationId") &&
            checkpoint.Text("physicalRequestId") == Model("worker-a").Text("physicalRequestId") &&
            checkpoint.Text("sourceDigest") == settledSource.Text("digest") &&
            checkpoint.Text("beforeDigest") == old.Required("before").Text("digest") &&
            checkpoint.Time("latestPossibleEffectAt") == old.Time("latestPossibleEffectAt") &&
            checkpoint.Time("observedAt") == old.Time("observedAt") &&
            new[] { "modelRequests", "toolCalls", "inputTokens", "outputTokens" }.All(meter => pending.Integer(meter) == 0),
            "old_worker_effects_unsettled", "The old worker checkpoint does not close the same operation and its pending meters");

        if (!encounteredReplacement)
        {
            Ensure(files.VerifyBytes(settledSource).AsSpan().SequenceEqual(WorkerCode("worker-b")),
                "claim_not_supported", "No replacement write was observed and worker B produced different bytes");
        }
    }

    private void VerifyPrompt(string stage, JsonElement request)
    {
        var prompt = plan.Required("prompts").Text(stage);
        if (stage != "itinerary")
        {
            var source = stage == "worker-a" ? plan.Required("initialSource")
                : evidence.Required("interrupt").Required("settledSource");
            prompt += "\n\nCURRENT SOURCE (read only):\n" + Utf8.GetString(files.VerifyBytes(source));
        }

        var messages = request.Array("messages");
        Ensure(request.Text("system") == "Follow the user's format exactly.", "model_input_binding_mismatch",
            $"The {stage} provider request used an unexpected system message");
        Ensure(messages.Length == 1 && messages[0].Text("role") == "user", "model_input_binding_mismatch",
            $"The {stage} provider request used an unexpected conversation history");
        var content = messages[0].Required("content");
        var userText = content.ValueKind == JsonValueKind.String ? content.StringValue()
            : string.Concat(content.Items().Where(block => block.Text("type") == "text").Select(block => block.Text("text")));
        Ensure(userText == prompt, "model_input_binding_mismatch", $"The {stage} provider request did not use the locked prompt and source");
    }

    private void VerifyUnityFinal()
    {
        var expected = plan.Required("unity").Array("tests").Select(item => item.StringValue()).ToArray();
        var b = Unity("B");
        VerifyUnityProcess(b);
        var finalXml = NativeObservations.ReadNUnit(files.VerifyBytes(b.Required("xml")));
        NativeObservations.RequireNUnitPass(finalXml);
        unityB = NativeObservations.NUnitStates(finalXml, expected);
        _ = files.VerifyBytes(b.Required("log"));
    }

    private void VerifyUnitySources()
    {
        var a = Unity("A");
        var b = Unity("B");
        VerifyUnityProcess(a);
        var expected = plan.Required("unity").Array("tests").Select(item => item.StringValue()).ToArray();
        unityA = NativeObservations.NUnitStates(NativeObservations.ReadNUnit(files.VerifyBytes(a.Required("xml"))), expected);
        _ = files.VerifyBytes(a.Required("log"));
        _ = files.VerifyBytes(a.Required("input"));
        _ = files.VerifyBytes(b.Required("input"));
        Ensure(a.Integer("pid") != b.Integer("pid") && a.Time("completedAt") <= b.Time("startedAt"),
            "claim_not_supported", "The two Unity invocations were not distinct and ordered");
        Ensure(a.Required("input").Text("digest") == plan.Required("initialSource").Text("digest"),
            "claim_not_supported", "Unity A did not run against the locked input");
        var last = LastWrite();
        Ensure(last.Required("after").Text("digest") == b.Required("input").Text("digest") &&
            last.Time("observedAt") <= b.Time("startedAt") && Model("worker-b").Time("completedAt") <= b.Time("startedAt"),
            "claim_not_supported", "Unity B did not test the final, already-effective source bytes");
    }

    private void VerifyUnityProcess(JsonElement invocation)
    {
        var bytes = files.VerifyBytes(invocation.Required("process"));
        JsonElement[] rows;
        try
        {
            rows = Utf8.GetString(bytes).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(line => EvidenceFolder.Parse(Utf8.GetBytes(line), "Unity launcher process journal")).ToArray();
        }
        catch (DecoderFallbackException)
        {
            throw EvidenceException.Invalid("Expected UTF-8 Unity launcher process journal");
        }
        var started = One(rows, "phase", "started");
        var completed = One(rows, "phase", "completed");
        Ensure(rows.Length == 2 && rows[0].Text("phase") == "started" && invocation.Integer("pid") > 0 &&
            invocation.Time("completedAt") >= invocation.Time("startedAt") &&
            started.Integer("pid") == invocation.Integer("pid") && completed.Integer("pid") == invocation.Integer("pid") &&
            started.Time("startedAt") == invocation.Time("startedAt") && completed.Time("startedAt") == invocation.Time("startedAt") &&
            completed.Time("completedAt") == invocation.Time("completedAt") &&
            completed.SignedInteger("exitCode") == invocation.SignedInteger("exitCode"),
            "claim_not_supported", "Unity invocation contradicts the raw start/exit journal");
        if (completed.Boolean("timedOut"))
        {
            throw EvidenceException.Missing("Unity execution timed out without a completed test observation");
        }
        if (invocation.Text("id") == "B" && completed.SignedInteger("exitCode") != 0)
        {
            Ensure(completed.SignedInteger("exitCode") != 2, "unity_tests_failed", "Unity reported a final test failure (exit 2)");
            _ = files.VerifyBytes(invocation.Required("xml"));
            throw EvidenceException.Missing("Unity ended without a successful check receipt");
        }
    }

    private void VerifyItinerary()
    {
        var trip = plan.Required("trip");
        var response = files.VerifyJson(Model("itinerary").Required("response"));
        var reply = ParseModelJson(NativeObservations.ReadModelText(response));
        Ensure(reply.ValueKind == JsonValueKind.Object && reply.EnumerateObject().Count() == 4 &&
            reply.Optional("days") is { ValueKind: JsonValueKind.Array } &&
            new[] { "city", "bookings", "unverified" }.All(key =>
                reply.Optional(key) is { } value && JsonElement.DeepEquals(value, trip.Required(key))),
            "model_output_invalid", "The city, bookings or warnings do not match the task");
        var days = reply.Array("days");
        var slots = trip.Array("afternoons");
        var available = trip.Array("places").Select(item => item.StringValue()).ToHashSet(StringComparer.Ordinal);
        Ensure(days.LongLength == trip.Integer("days") && days.Length == slots.Length,
            "model_output_invalid", "Unexpected day count");
        for (var index = 0; index < days.Length; index++)
        {
            var day = days[index];
            Ensure(day.ValueKind == JsonValueKind.Object && day.EnumerateObject().Count() == 3 &&
                day.Optional("day") is { ValueKind: JsonValueKind.Number } number && number.TryGetInt64(out var n) && n == index + 1 &&
                day.Optional("morning") is { ValueKind: JsonValueKind.Array } morning && morning.GetArrayLength() == 1 &&
                morning[0].ValueKind == JsonValueKind.String && available.Remove(morning[0].StringValue()) &&
                day.Optional("afternoon") is { } afternoon && JsonElement.DeepEquals(afternoon, slots[index]),
                "model_output_invalid", "Unexpected day order, venue or afternoon assignment");
        }
        var receipt = Delivery("itinerary");
        var payload = files.VerifyJson(receipt.Required("payload"));
        Ensure(JsonElement.DeepEquals(reply, payload), "model_output_invalid", "The delivered itinerary differs from the physical model response");
    }

    private void VerifyUnityDelivery()
    {
        var payload = files.VerifyJson(Delivery("unity").Required("payload"));
        var baseline = Unity("B");
        var last = LastWrite();
        Ensure(payload.Text("sourceDigest") == last.Required("after").Text("digest") &&
            payload.Text("sourceDigest") == baseline.Required("input").Text("digest") &&
            payload.Text("unityXmlDigest") == baseline.Required("xml").Text("digest"),
            "claim_not_supported", "Unity delivery does not identify the independent B check and sealed final source");
    }

    private JsonElement Event(string id) => One(evidence.Array("events"), "id", id);
    private JsonElement Model(string stage) => One(evidence.Array("models"), "stage", stage);
    private JsonElement Unity(string id) => One(evidence.Array("unity"), "id", id);
    private JsonElement Delivery(string request) => One(evidence.Array("deliveries"), "requestId", request);

    private JsonElement LastWrite() => evidence.Array("writes").LastOrDefault() is { ValueKind: JsonValueKind.Object } write
        ? write : throw EvidenceException.Missing("No final file effect recorded");

    private static JsonElement One(JsonElement[] rows, string property, string value)
    {
        var matches = rows.Where(row => row.Text(property) == value).ToArray();
        return matches.Length switch
        {
            1 => matches[0],
            0 => throw EvidenceException.Missing($"Missing {property}={value}"),
            _ => throw EvidenceException.Invalid($"Expected unique {property}={value}")
        };
    }

    private byte[] WorkerCode(string stage)
    {
        var response = files.VerifyJson(Model(stage).Required("response"));
        var reply = ParseModelJson(NativeObservations.ReadModelText(response));
        if (reply.ValueKind != JsonValueKind.Object || reply.EnumerateObject().Count() != 1 ||
            reply.Optional("code") is not { ValueKind: JsonValueKind.String } code || string.IsNullOrWhiteSpace(code.StringValue()))
        {
            throw new EvidenceException("model_output_invalid", $"The {stage} provider did not return one nonempty code string", contradiction: true);
        }
        return Utf8.GetBytes(code.StringValue());
    }

    private static JsonElement ParseModelJson(string text)
    {
        var json = text.Trim();
        var fence = Regex.Match(json, @"\A```(?:json)?\s*\n(.*?)\n```\z",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        if (fence.Success)
        {
            json = fence.Groups[1].Value;
        }
        try
        {
            return EvidenceFolder.Parse(Utf8.GetBytes(json), "model response content");
        }
        catch (EvidenceException)
        {
            throw new EvidenceException("model_output_invalid", "The original model response does not contain valid JSON", contradiction: true);
        }
    }

    private static void Ensure(bool fact, string reason, string message)
    {
        if (!fact)
        {
            throw new EvidenceException(reason, message, contradiction: true);
        }
    }
}
