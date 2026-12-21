using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class DisplayEffectPriority : MonoBehaviour
    {
        public bool TrySelect(int firstId, int firstPriority, int secondId, int secondPriority, out int selectedId)
        {
            selectedId = 0;
            return false;
        }
    }
}
