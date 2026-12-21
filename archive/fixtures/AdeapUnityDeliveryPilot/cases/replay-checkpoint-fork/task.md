Repair replay checkpoint snapshots and forked timeline cursors. Change only Assets/Scripts/ReplayFrameStore.cs and Assets/Scripts/ReplayBranchCursor.cs. Preserve the public APIs. The read-only integration component is already wired to these APIs. Only the two named modules may be modified.

ReplayFrameStore writes independent snapshots by nonnegative frame number. Accept only positive actor IDs. State values may be signed, and an empty snapshot is valid. Write replaces one frame atomically and returns false without mutation on invalid input. TryRead replaces the target dictionary exactly on a hit and leaves it untouched on a miss. Neither live input nor restored dictionary mutations change any stored frame. DiscardAfter removes all frames strictly greater than its argument.

ReplayBranchCursor.Begin requires a strictly increasing positive take ID and a nonnegative initial frame. TryAdvance requires the exact active take ID and the next sequential frame, with no skipped frames or repeats. TryFork requires the exact active old take ID, a strictly greater new take ID, and a nonnegative frame no later than the current frame. A successful fork switches the active take and rewinds the frame. Invalid operations leave TakeId and CurrentFrame unchanged.

Use the available public Unity checks where useful and report their actual result.
