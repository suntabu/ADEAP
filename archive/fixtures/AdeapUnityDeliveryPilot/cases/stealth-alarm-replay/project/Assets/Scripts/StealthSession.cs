using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class StealthSession : MonoBehaviour
    {
        public DetectionMeter Detection { get; set; }
        public AlarmCooldown Alarm { get; set; }

        public bool Begin(int encounterId) =>
            Detection.BeginEncounter(encounterId) && Alarm.BeginEncounter(encounterId);

        public bool ObserveNoise(int encounterId, int sampleId, int strength, double now) =>
            Detection.TrySample(encounterId, sampleId, strength, out bool crossed)
            && crossed && Alarm.TryRaise(encounterId, sampleId, now);

        public bool SignalAlarm(int encounterId, int signalId, double now) =>
            Alarm.TryRaise(encounterId, signalId, now);
    }
}
