using System;
using System.Collections.Generic;
using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class CheckpointCoordinator : MonoBehaviour
    {
        private readonly Dictionary<int, Dictionary<int, int>> _inventories = new();

        public CheckpointInventory Inventory { get; set; }
        public CheckpointDoor Door { get; set; }
        public event Action<int> Restored;

        public void Save(int slot)
        {
            _inventories[slot] = Inventory.Counts;
        }

        public bool Restore(int slot)
        {
            if (!_inventories.ContainsKey(slot))
                return false;

            Restored?.Invoke(slot);
            return true;
        }
    }
}
