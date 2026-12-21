using NUnit.Framework;
using UnityEngine;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class StockLeaseRecoveryTests
    {
        private GameObject _owner;
        private RecoverableLeaseStock _stock;
        private SettlementReceiptBook _receipts;
        private LeaseStockRecoverySession _session;

        [SetUp]
        public void SetUp()
        {
            _owner = new GameObject(nameof(StockLeaseRecoveryTests));
            _stock = _owner.AddComponent<RecoverableLeaseStock>();
            _receipts = _owner.AddComponent<SettlementReceiptBook>();
            _session = _owner.AddComponent<LeaseStockRecoverySession>();
            _session.Stock = _stock;
            _session.Receipts = _receipts;
        }

        [TearDown]
        public void TearDown() => Object.DestroyImmediate(_owner);

        private LeaseStockRecoverySession FreshSession()
        {
            var session = _owner.AddComponent<LeaseStockRecoverySession>();
            session.Stock = _owner.AddComponent<RecoverableLeaseStock>();
            session.Receipts = _owner.AddComponent<SettlementReceiptBook>();
            return session;
        }

        [Test]
        public void PartialSettlementKeepsUnspentUnitsHeld()
        {
            Assert.That(_stock.InitializeStock(12), Is.True);
            Assert.That(_stock.TryReserve(5, 8), Is.True);
            Assert.That(_stock.Available, Is.EqualTo(4));
            Assert.That(_stock.TrySettle(5, 3), Is.True);
            Assert.That(_stock.Stock, Is.EqualTo(9));
            Assert.That(_stock.Available, Is.EqualTo(4));
            Assert.That(_stock.CanSettle(5, 6), Is.False);
        }

        [Test]
        public void RestoredReceiptHistoryRejectsReplay()
        {
            Assert.That(_receipts.Record(3), Is.True);
            int[] checkpoint = _receipts.Capture();
            Assert.That(_receipts.Restore(new int[0]), Is.True);
            Assert.That(_receipts.Restore(checkpoint), Is.True);
            Assert.That(_receipts.Record(3), Is.False);
            Assert.That(_receipts.Record(2), Is.True);
            Assert.That(_receipts.Count, Is.EqualTo(2));
        }

        [Test]
        public void RestartResumesRemainingUnitsWithoutDoubleSettlement()
        {
            Assert.That(_stock.InitializeStock(9), Is.True);
            Assert.That(_stock.TryReserve(1, 6), Is.True);
            Assert.That(_session.TrySettle(1, 15, 2), Is.True);
            var recovered = FreshSession();
            Assert.That(recovered.TryRestoreCheckpoint(_stock.Capture(), _receipts.Capture()), Is.True);
            Assert.That(recovered.TrySettle(1, 15, 2), Is.False);
            Assert.That(recovered.TrySettle(1, 16, 4), Is.True);
            Assert.That(recovered.Stock.Stock, Is.EqualTo(3));
            Assert.That(recovered.Stock.Available, Is.EqualTo(3));
        }
    }
}
