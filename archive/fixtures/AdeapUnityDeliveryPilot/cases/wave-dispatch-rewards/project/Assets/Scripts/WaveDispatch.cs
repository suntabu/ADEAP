using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class WaveDispatch : MonoBehaviour
    {
        public int CurrentWave { get; private set; }

        public bool StartWave(int waveId, double now, double interval, int count)
        {
            CurrentWave = waveId;
            return true;
        }

        public bool TryDispatch(int waveId, double now, out int spawnIndex)
        {
            spawnIndex = -1;
            return false;
        }
    }
}
