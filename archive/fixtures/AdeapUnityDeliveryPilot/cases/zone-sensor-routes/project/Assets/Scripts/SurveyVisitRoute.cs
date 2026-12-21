using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class SurveyVisitRoute : MonoBehaviour
    {
        public SurveyZoneBounds Bounds { get; set; }
        public SurveyVisitLedger Ledger { get; set; }

        public bool TryVisit(int visitorId, int tick, int coordinate) =>
            Bounds.Contains(coordinate) && Ledger.TryRecord(visitorId, tick);
    }
}
