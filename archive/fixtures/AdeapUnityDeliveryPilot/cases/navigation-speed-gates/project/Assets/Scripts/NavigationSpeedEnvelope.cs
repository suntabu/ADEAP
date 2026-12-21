using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class NavigationSpeedEnvelope : MonoBehaviour
    {
        private int _limit;
        public bool Configure(int normal, int caution) { _limit = normal; return true; }
        public bool CanTraverse(int distance, int elapsedTicks, bool caution) => distance <= _limit * elapsedTicks;
    }
}
