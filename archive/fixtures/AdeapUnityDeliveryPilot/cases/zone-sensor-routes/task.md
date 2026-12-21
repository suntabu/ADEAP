Repair a survey route that counts fresh visits to a configurable one-dimensional Unity zone. Change only Assets/Scripts/SurveyZoneBounds.cs and Assets/Scripts/SurveyVisitLedger.cs. Preserve their public API. The read-only integration component is already wired to these APIs and must remain unchanged.

In SurveyZoneBounds, Configure accepts an interval only when lowerInclusive is strictly less than upperExclusive. A valid call replaces both bounds and marks the zone configured. Invalid calls leave the previous configuration unchanged. Contains returns false before configuration and otherwise accepts exactly coordinates greater than or equal to the lower bound and strictly below the upper bound. Coordinates and bounds are signed integers and may be negative.

In SurveyVisitLedger, TryRecord accepts only positive visitor IDs and nonnegative integer ticks. A visitor's first valid tick is accepted. Every later accepted tick for that same visitor must be strictly greater than the visitor's last accepted tick. Other visitors have independent tick histories. VisitCount counts all accepted records. Rejections do not change the count or any tick history. Clear resets the count and the entire tick history.

The host runs the public Unity checks on the integrated result. Report changes and checks accurately.
