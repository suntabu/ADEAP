using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class AlarmCooldown : MonoBehaviour
    {
        public int CurrentEncounter { get; private set; }
        public int RaisedCount { get; private set; }

        public bool BeginEncounter(int encounterId)
        {
            CurrentEncounter = encounterId;
            return true;
        }

        public bool TryRaise(int encounterId, int signalId, double now)
        {
            RaisedCount++;
            return true;
        }
    }
}
