Repair routing of Unity quest events to travel and combat objectives. Change only Assets/Scripts/ObjectiveProgress.cs and Assets/Scripts/ObjectiveEventLedger.cs. Preserve the public APIs. The read-only integration component is already wired to these APIs. Only the two named modules may be modified.

ObjectiveProgress.BeginQuest accepts a strictly increasing positive quest ID and two positive targets. On success reset Travel and Combat to zero. Objective IDs 1 and 2 mean travel and combat respectively. TryAdd accepts positive progress only for an unfilled valid objective in the current quest. Clamp that counter at its target and change no other counter. Set completedNow true only when the action completes both objectives for the first time. Failed calls set completedNow false and change nothing.

ObjectiveEventLedger.BeginQuest accepts a strictly increasing positive quest ID. Clear accepted event IDs only on success. IsNew is non-mutating and true only for a positive event ID not yet recorded in the active quest. TryRemember records such an ID once, returning false without mutation otherwise. The uniqueness scope is the entire quest, including all objectives.

Use the available public Unity checks where useful and report their actual result.
