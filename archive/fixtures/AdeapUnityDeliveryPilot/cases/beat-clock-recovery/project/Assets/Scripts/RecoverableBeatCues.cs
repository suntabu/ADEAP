using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class RecoverableBeatCues : MonoBehaviour
    {
        public int TrackId { get; private set; }
        public int FiredCount { get; private set; }

        public bool Begin(int trackId) => false;
        public bool TryFire(int trackId, int beatIndex) => false;
        public int[] Capture() => new int[0];
        public bool Restore(int[] snapshot) => false;
    }
}
