using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class RecoverableBeatClock : MonoBehaviour
    {
        public int TrackId { get; private set; }

        public bool BeginTrack(int trackId, double now, int beatCount, double interval) => false;

        public bool TryTake(int trackId, double now, out int beatIndex)
        {
            beatIndex = -1;
            return false;
        }

        public double[] Capture(double now) => new double[0];
        public bool Restore(double[] snapshot, double resumeNow) => false;
    }
}
