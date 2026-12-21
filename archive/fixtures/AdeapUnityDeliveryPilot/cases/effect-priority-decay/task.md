Repair active-effect selection for a Unity status display. Change only Assets/Scripts/DisplayEffectLifetime.cs and Assets/Scripts/DisplayEffectPriority.cs. Preserve their public API. The read-only integration component is already wired to these APIs and must remain unchanged.

In DisplayEffectLifetime, TryApply accepts a positive effect ID, a nonnegative start time and a strictly positive duration. For the same ID an accepted application replaces the previous window, even when the replacement ends earlier. Reject applications whose start is earlier than the last accepted start for that ID, with no state change. Different IDs have independent windows. IsActive is true exactly at and after the latest accepted start and strictly before its start plus duration. Queries for unknown IDs return false. All time inputs and valid end times are finite.

In DisplayEffectPriority, TrySelect compares two candidates. A candidate is valid only if its ID is positive and its priority is nonnegative. Select the valid candidate with the higher priority. On equal priorities select the smaller ID. If exactly one candidate is valid select that one, and if neither is valid return false with selectedId set to 0. Selection has no persistent state.

The host runs the public Unity checks on the integrated result. Report changes and checks accurately.
