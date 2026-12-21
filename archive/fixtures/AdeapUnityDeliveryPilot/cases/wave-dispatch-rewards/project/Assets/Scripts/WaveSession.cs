using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class WaveSession : MonoBehaviour
    {
        public WaveDispatch Dispatch { get; set; }
        public WaveRewardLedger Rewards { get; set; }

        public bool Begin(int waveId, double now, double interval, int count) =>
            Dispatch.StartWave(waveId, now, interval, count) && Rewards.StartWave(waveId);

        public bool SettleScheduledSpawn(int waveId, double now) =>
            Dispatch.TryDispatch(waveId, now, out int index) && Rewards.TryAward(waveId, index, 3);
    }
}
