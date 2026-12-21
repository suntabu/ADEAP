using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class NavigationWaypointSequence : MonoBehaviour
    {
        public int NextIndex { get; private set; }
        public bool Begin(int routeId, int waypointCount) { NextIndex = 0; return true; }
        public bool TryPass(int routeId, int waypointIndex) { NextIndex = waypointIndex + 1; return true; }
    }
}
