using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class VoucherBook : MonoBehaviour
    {
        public int UsedCount { get; private set; }

        public bool CanRedeem(int voucherId, int price) => false;
        public bool RecordRedeemed(int voucherId, int price) => false;
    }
}
