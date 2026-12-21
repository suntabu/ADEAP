using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class DisplayEffectLifetime : MonoBehaviour
    {
        public bool TryApply(int effectId, double now, double duration) => false;
        public bool IsActive(int effectId, double now) => false;
    }
}
