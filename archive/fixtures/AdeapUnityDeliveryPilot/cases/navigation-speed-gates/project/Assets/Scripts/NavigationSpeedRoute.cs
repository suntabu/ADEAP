using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class NavigationSpeedRoute : MonoBehaviour
    {
        public NavigationWaypointSequence Waypoints { get; set; }
        public NavigationSpeedEnvelope Envelope { get; set; }

        public bool TryCross(int routeId, int index, int distance, int elapsedTicks, bool caution) =>
            Envelope.CanTraverse(distance, elapsedTicks, caution) && Waypoints.TryPass(routeId, index);
    }
}
