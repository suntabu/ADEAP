using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class ReplayBranchCursor : MonoBehaviour
    {
        public int TakeId { get; private set; }
        public int CurrentFrame { get; private set; }

        public bool Begin(int takeId, int initialFrame)
        {
            TakeId = takeId;
            CurrentFrame = initialFrame;
            return true;
        }

        public bool TryAdvance(int takeId, int nextFrame)
        {
            CurrentFrame = nextFrame;
            return true;
        }

        public bool TryFork(int previousTake, int requestedTake, int frame) => Begin(requestedTake, frame);
    }
}
