using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class SettlementReceiptBook : MonoBehaviour
    {
        public int Count { get; private set; }

        public bool IsNew(int receiptId) => false;
        public bool Record(int receiptId) => false;
        public int[] Capture() => new int[0];
        public bool Restore(int[] snapshot) => false;
    }
}
