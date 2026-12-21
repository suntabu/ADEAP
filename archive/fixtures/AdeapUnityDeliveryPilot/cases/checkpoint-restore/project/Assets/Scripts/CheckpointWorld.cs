using System.Collections.Generic;
using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class CheckpointInventory : MonoBehaviour
    {
        private readonly Dictionary<int, int> _counts = new();

        public Dictionary<int, int> Counts => _counts;
    }

    public sealed class CheckpointDoor : MonoBehaviour
    {
        public bool IsOpen { get; set; }
    }
}
