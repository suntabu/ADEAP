using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class DetectionMeter : MonoBehaviour
    {
        public int CurrentEncounter { get; private set; }
        public int Score { get; private set; }

        public bool BeginEncounter(int encounterId)
        {
            CurrentEncounter = encounterId;
            return true;
        }

        public bool TrySample(int encounterId, int sampleId, int strength, out bool crossedThreshold)
        {
            Score += strength;
            crossedThreshold = Score >= 10;
            return true;
        }
    }
}
