using NUnit.Framework;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class StockLeaseRecoveryTests
    {
        [Test]
        public void RestoreRetainsClosedLeaseIdsAndCanonicalizesOrder()
        {
            Assert.That(_stock.Restore(new[] { 8, 12, 2, 7, 0 }), Is.True);
            Assert.That(_stock.Capture(), Is.EqualTo(new[] { 8, 7, 0, 12, 2 }));
            Assert.That(_stock.TryReserve(7, 1), Is.False);
            Assert.That(_stock.TrySettle(12, 2), Is.True);
            Assert.That(_stock.Capture(), Is.EqualTo(new[] { 6, 7, 0, 12, 0 }));
            Assert.That(_stock.TryReserve(12, 1), Is.False);
        }

        [Test]
        public void MalformedStockRestoreLeavesEveryFieldIntact()
        {
            Assert.That(_stock.InitializeStock(9), Is.True);
            Assert.That(_stock.TryReserve(2, 5), Is.True);
            Assert.That(_stock.Restore(new[] { 6, 1 }), Is.False);
            Assert.That(_stock.Restore(new[] { 9, 1, 1, 1, 2 }), Is.False);
            Assert.That(_stock.Restore(new[] { 9, 1, 8, 2, 3 }), Is.False);
            Assert.That(_stock.Restore(new[] { 9, 1, -1 }), Is.False);
            Assert.That(_stock.Restore(null), Is.False);
            Assert.That(_stock.Available, Is.EqualTo(4));
            Assert.That(_stock.Capture(), Is.EqualTo(new[] { 9, 2, 5 }));
        }

        [Test]
        public void SnapshotArraysAreDetachedAndRestoreCopiesInputs()
        {
            int[] stock = { 8, 9, 4 };
            int[] receipts = { 21, 3 };
            Assert.That(_stock.Restore(stock), Is.True);
            Assert.That(_receipts.Restore(receipts), Is.True);
            stock[2] = 0;
            receipts[0] = 7;
            int[] stockCopy = _stock.Capture();
            stockCopy[0] = 99;
            int[] receiptCopy = _receipts.Capture();
            receiptCopy[0] = 7;
            Assert.That(_stock.Capture(), Is.EqualTo(new[] { 8, 9, 4 }));
            Assert.That(_receipts.Capture(), Is.EqualTo(new[] { 3, 21 }));
        }

        [Test]
        public void MalformedReceiptCheckpointRollsBackStockReplacement()
        {
            Assert.That(_stock.InitializeStock(7), Is.True);
            Assert.That(_stock.TryReserve(1, 5), Is.True);
            Assert.That(_session.TrySettle(1, 3, 2), Is.True);
            Assert.That(_session.TryRestoreCheckpoint(new[] { 50, 9, 22 }, new[] { 1, 1 }), Is.False);
            Assert.That(_stock.Capture(), Is.EqualTo(new[] { 5, 1, 3 }));
            Assert.That(_receipts.Capture(), Is.EqualTo(new[] { 3 }));
            Assert.That(_session.TryRestoreCheckpoint(new[] { 5 }, new[] { 1, -2 }), Is.False);
            Assert.That(_session.TrySettle(1, 4, 3), Is.True);
        }

        [Test]
        public void SuccessiveRecoveriesRejectCrossLeaseReplayButPermitUnusedReceipt()
        {
            Assert.That(_stock.InitializeStock(12), Is.True);
            Assert.That(_stock.TryReserve(1, 4), Is.True);
            Assert.That(_stock.TryReserve(2, 6), Is.True);
            Assert.That(_session.TrySettle(1, 30, 2), Is.True);
            var first = FreshSession();
            Assert.That(first.TryRestoreCheckpoint(_stock.Capture(), _receipts.Capture()), Is.True);
            Assert.That(first.TrySettle(2, 30, 1), Is.False);
            Assert.That(first.TrySettle(2, 21, 7), Is.False);
            Assert.That(first.TrySettle(2, 21, 4), Is.True);
            var second = FreshSession();
            Assert.That(second.TryRestoreCheckpoint(first.Stock.Capture(), first.Receipts.Capture()), Is.True);
            Assert.That(second.TrySettle(2, 21, 1), Is.False);
            Assert.That(second.TrySettle(2, 5, 2), Is.True);
            Assert.That(second.TrySettle(1, 7, 2), Is.True);
            Assert.That(second.Stock.Capture(), Is.EqualTo(new[] { 2, 1, 0, 2, 0 }));
            Assert.That(second.Receipts.Capture(), Is.EqualTo(new[] { 5, 7, 21, 30 }));
        }

        [Test]
        public void ReceiptRestoreRejectsMalformedInputWithoutLosingCommittedIds()
        {
            Assert.That(_receipts.Record(9), Is.True);
            Assert.That(_receipts.Restore(null), Is.False);
            Assert.That(_receipts.Restore(new[] { 10, 0 }), Is.False);
            Assert.That(_receipts.Restore(new[] { 10, 10 }), Is.False);
            Assert.That(_receipts.IsNew(9), Is.False);
            Assert.That(_receipts.IsNew(10), Is.True);
            Assert.That(_receipts.Count, Is.EqualTo(1));
        }
    }
}
