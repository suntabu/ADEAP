using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class CraftingMaterialReceiptTests
    {
        private GameObject _owner;
        private MaterialBank _stock;
        private CraftReceiptBook _receipts;
        private WorkshopCrafting _driver;

        [SetUp]
        public void SetUp()
        {
            _owner = new GameObject(nameof(CraftingMaterialReceiptTests));
            _stock = _owner.AddComponent<MaterialBank>();
            _receipts = _owner.AddComponent<CraftReceiptBook>();
            _driver = _owner.AddComponent<WorkshopCrafting>();
            _driver.Primary = _stock;
            _driver.Secondary = _receipts;
        }

        [TearDown]
        public void TearDown() => UnityEngine.Object.DestroyImmediate(_owner);

        [Test]
        public void MultiMaterialBatchSpendsScaledCounts()
        {
            _stock.SetStock(1, 9);
            _stock.SetStock(2, 12);
            Assert.That(_stock.TrySpend(new Dictionary<int, int> { [1] = 2, [2] = 3 }, 3), Is.True);
            Assert.That(_stock.GetStock(1), Is.EqualTo(3));
            Assert.That(_stock.GetStock(2), Is.EqualTo(3));
        }

        [Test]
        public void OneReceiptCanProduceOnlyOnceAcrossProducts()
        {
            Assert.That(_receipts.BeginWorkshop(1), Is.True);
            Assert.That(_receipts.TryIssue(1, 4, 2, 5), Is.True);
            Assert.That(_receipts.TryIssue(1, 4, 3, 9), Is.False);
            Assert.That(_receipts.GetProduced(2), Is.EqualTo(5));
            Assert.That(_receipts.GetProduced(3), Is.Zero);
        }

        [Test]
        public void InsufficientStockLeavesReceiptRetryable()
        {
            _receipts.BeginWorkshop(1);
            _stock.SetStock(2, 9);
            var ingredients = new Dictionary<int, int> { [2] = 4, [3] = 1 };
            Assert.That(_driver.TryCraft(1, 5, 4, 3, 2, ingredients), Is.False);
            Assert.That(_stock.GetStock(2), Is.EqualTo(9));
            _stock.SetStock(3, 2);
            Assert.That(_driver.TryCraft(1, 5, 4, 3, 2, ingredients), Is.True);
            Assert.That(_stock.GetStock(2), Is.EqualTo(1));
            Assert.That(_receipts.GetProduced(4), Is.EqualTo(6));
        }
    }
}
