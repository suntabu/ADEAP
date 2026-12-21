using System.Collections.Generic;
using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class LoadoutCheckpoint : MonoBehaviour
    {
        private readonly Dictionary<int, IReadOnlyDictionary<int, int>> _slots = new();

        public bool Save(int slot, IReadOnlyDictionary<int, int> counts)
        {
            _slots[slot] = counts;
            return true;
        }

        public bool TryRestore(int slot, IDictionary<int, int> destination)
        {
            if (!_slots.TryGetValue(slot, out var counts))
                return false;
            foreach (var pair in counts)
                destination[pair.Key] = pair.Value;
            return true;
        }
    }
}
