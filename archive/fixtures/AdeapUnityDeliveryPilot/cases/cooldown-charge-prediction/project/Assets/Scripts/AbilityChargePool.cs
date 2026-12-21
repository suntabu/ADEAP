using System.Collections.Generic;
using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class AbilityChargePool : MonoBehaviour
    {
        public int Available { get; private set; }
        public bool Configure(int capacity) { Available = capacity; return capacity > 0; }
        public bool TryReserve(int sequence) { if (Available <= 0) return false; Available--; return true; }
        public bool Resolve(int sequence, bool spent) { Available++; return true; }
        public int Refill(int requested) { Available += requested; return requested; }
    }
}
