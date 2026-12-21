using System.Collections.Generic;
using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class ReplayFrameStore : MonoBehaviour
    {
        private readonly Dictionary<int, IReadOnlyDictionary<int, int>> _frames = new();

        public bool Write(int frame, IReadOnlyDictionary<int, int> states)
        {
            _frames[frame] = states;
            return true;
        }

        public bool TryRead(int frame, IDictionary<int, int> states)
        {
            if (!_frames.TryGetValue(frame, out var saved))
                return false;
            foreach (var actor in saved)
                states[actor.Key] = actor.Value;
            return true;
        }

        public void DiscardAfter(int frame) { }
    }
}
