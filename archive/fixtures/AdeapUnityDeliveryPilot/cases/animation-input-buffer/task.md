Repair Unity animation cue gating and buffered combat input. Change only Assets/Scripts/AnimationCueWindow.cs and Assets/Scripts/InputCommandBuffer.cs. Preserve the public APIs. The read-only integration component is already wired to these APIs. Only the two named modules may be modified.

AnimationCueWindow.Start requires a strictly increasing positive token and a nonempty window with finite times opensAt and closesAt, opensAt at least zero. CanTake is non-mutating and true only for the active token in the half-open window [opensAt, closesAt), if that cue has not been consumed. TryTake consumes such a cue once. Duplicate or invalid starts and rejected takes do not change the active cue or its consumption state.

InputCommandBuffer.Offer accepts only a strictly increasing positive command ID with a positive lifetime. A new accepted command replaces the prior pending one. Retain the highest accepted ID after consumption or expiration. TryPeek gives the pending ID only in the half-open interval [nowOfOffer, nowOfOffer + lifetime), without consuming it. Consume requires the exact pending ID at a valid time and removes it once. Failed peeks give ID 0. Invalid offers and failed consumes leave state unchanged. All time arguments are finite and nonnegative.

Use the available public Unity checks where useful and report their actual result.
