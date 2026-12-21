using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class WaveRewardLedger : MonoBehaviour
    {
        public int CurrentWave { get; private set; }
        public int Total { get; private set; }

        public bool StartWave(int waveId)
        {
            CurrentWave = waveId;
            return true;
        }

        public bool TryAward(int waveId, int spawnIndex, int points)
        {
            Total += points;
            return true;
        }
    }
}
