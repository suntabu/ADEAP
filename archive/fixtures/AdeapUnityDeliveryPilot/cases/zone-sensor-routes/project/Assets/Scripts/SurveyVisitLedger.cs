using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class SurveyVisitLedger : MonoBehaviour
    {
        public int VisitCount { get; private set; }

        public bool TryRecord(int visitorId, int tick) => false;
        public void Clear() { }
    }
}
