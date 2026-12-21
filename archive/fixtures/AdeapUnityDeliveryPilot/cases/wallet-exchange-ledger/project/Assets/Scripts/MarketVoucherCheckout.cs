using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class MarketVoucherCheckout : MonoBehaviour
    {
        public CoinPurse Purse { get; set; }
        public VoucherBook Vouchers { get; set; }

        public bool Purchase(int voucherId, int price) =>
            Vouchers.CanRedeem(voucherId, price) && Purse.TrySpend(price) && Vouchers.RecordRedeemed(voucherId, price);
    }
}
