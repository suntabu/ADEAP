using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class ActiveEffectDisplay : MonoBehaviour
    {
        public DisplayEffectLifetime Lifetime { get; set; }
        public DisplayEffectPriority Priority { get; set; }

        public bool TryDisplay(int firstId, int firstPriority, int secondId, int secondPriority, double now, out int selectedId)
        {
            int activeFirst = Lifetime.IsActive(firstId, now) ? firstId : 0;
            int activeSecond = Lifetime.IsActive(secondId, now) ? secondId : 0;
            return Priority.TrySelect(activeFirst, firstPriority, activeSecond, secondPriority, out selectedId);
        }
    }
}
