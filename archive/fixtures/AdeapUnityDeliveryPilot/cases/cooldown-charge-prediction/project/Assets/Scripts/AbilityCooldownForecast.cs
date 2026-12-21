using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class AbilityCooldownForecast : MonoBehaviour
    {
        public int ReadyAt { get; private set; }
        public bool Predict(int sequence, int castTick, int cooldownTicks) { ReadyAt = castTick + cooldownTicks; return true; }
        public bool Reconcile(int sequence, int readyTick) => false;
    }
}
