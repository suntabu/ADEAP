using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class RecoverableLeaseStock : MonoBehaviour
    {
        public int Stock { get; private set; }
        public int Available { get; private set; }

        public bool InitializeStock(int stock) => false;
        public bool TryReserve(int leaseId, int units) => false;
        public bool CanSettle(int leaseId, int units) => false;
        public bool TrySettle(int leaseId, int units) => false;
        public int[] Capture() => new[] { Stock };
        public bool Restore(int[] snapshot) => false;
    }
}
