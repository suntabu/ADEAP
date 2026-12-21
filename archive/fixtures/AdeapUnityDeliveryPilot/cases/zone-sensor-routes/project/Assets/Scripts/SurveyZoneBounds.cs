using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class SurveyZoneBounds : MonoBehaviour
    {
        public bool Configure(int lowerInclusive, int upperExclusive) => false;
        public bool Contains(int coordinate) => false;
    }
}
