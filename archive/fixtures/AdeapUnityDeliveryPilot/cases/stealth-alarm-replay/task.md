Repair replay-safe stealth detection and alarm timing across encounter transitions. Change only Assets/Scripts/DetectionMeter.cs and Assets/Scripts/AlarmCooldown.cs. Preserve their public API. The read-only integration component is already wired to these APIs and must remain unchanged.

In DetectionMeter, BeginEncounter accepts only a strictly increasing positive encounterId and resets Score, accepted sample IDs and threshold state. TrySample accepts a positive sampleId and strength only in the current active encounter. Accumulate strength once per ID and set crossedThreshold only for the call that first raises the Score from below 10 to 10 or more. Duplicate, invalid and stale samples leave state unchanged and return crossedThreshold false.

In AlarmCooldown, BeginEncounter accepts only a strictly increasing positive encounterId, resets RaisedCount, clears accepted signal IDs and allows an immediate alarm. TryRaise accepts only a positive signalId in the current active encounter and at or after the previous accepted alarm time plus 2 seconds. Each accepted signalId can raise only once in the encounter. A rejected request must not increment RaisedCount, consume the ID or delay the next allowed alarm. All times are finite and nonnegative.

Run the available public Unity checks where useful and report their actual results.
