using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class LeaseStockRecoverySession : MonoBehaviour
    {
        public RecoverableLeaseStock Stock { get; set; }
        public SettlementReceiptBook Receipts { get; set; }

        public bool TrySettle(int leaseId, int receiptId, int units) =>
            Receipts.IsNew(receiptId) && Stock.CanSettle(leaseId, units) &&
            Stock.TrySettle(leaseId, units) && Receipts.Record(receiptId);

        public bool TryRestoreCheckpoint(int[] stockSnapshot, int[] receiptSnapshot)
        {
            int[] priorStock = Stock.Capture();
            if (!Stock.Restore(stockSnapshot))
                return false;
            if (Receipts.Restore(receiptSnapshot))
                return true;

            Stock.Restore(priorStock);
            return false;
        }
    }
}
