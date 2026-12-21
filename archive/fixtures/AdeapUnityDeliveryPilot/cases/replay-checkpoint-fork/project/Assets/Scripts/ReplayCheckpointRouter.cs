using System.Collections.Generic;
using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class ReplayCheckpointRouter : MonoBehaviour
    {
        public ReplayFrameStore Primary { get; set; }
        public ReplayBranchCursor Secondary { get; set; }

        public bool RecordNext(int takeId, int frame, IReadOnlyDictionary<int, int> live)
        {
            foreach (int actorId in live.Keys)
                if (actorId <= 0)
                    return false;
            return Secondary.TryAdvance(takeId, frame) && Primary.Write(frame, live);
        }

        public bool ForkFrom(int previousTake, int requestedTake, int frame, IDictionary<int, int> live)
        {
            var snapshot = new Dictionary<int, int>();
            if (!Primary.TryRead(frame, snapshot) || !Secondary.TryFork(previousTake, requestedTake, frame))
                return false;
            Primary.DiscardAfter(frame);
            live.Clear();
            foreach (var actor in snapshot)
                live.Add(actor.Key, actor.Value);
            return true;
        }
    }
}
