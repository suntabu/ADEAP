using System.Collections.Generic;
using NUnit.Framework;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class CraftingMaterialReceiptTests
    {
        [Test]
        public void InvalidIngredientIsAtomicEvenAfterAnAffordableEntry()
        {
            _stock.SetStock(9, 12);
            _stock.SetStock(3, 5);
            Assert.That(_stock.TrySpend(new Dictionary<int, int> { [9] = 2, [3] = -1 }, 2), Is.False);
            Assert.That(_stock.GetStock(9), Is.EqualTo(12));
            Assert.That(_stock.SetStock(9, -1), Is.False);
            Assert.That(_stock.SetStock(0, 2), Is.False);
            Assert.That(_stock.TrySpend(new Dictionary<int, int>(), 1), Is.False);
            Assert.That(_stock.GetStock(9), Is.EqualTo(12));
        }

        [Test]
        public void MultiplicationOverflowDoesNotSpendAnything()
        {
            _stock.SetStock(9, int.MaxValue);
            Assert.That(_stock.TrySpend(new Dictionary<int, int> { [9] = int.MaxValue }, 2), Is.False);
            Assert.That(_stock.GetStock(9), Is.EqualTo(int.MaxValue));
        }

        [Test]
        public void StaleWorkshopsAndBadIssueInputsDoNotConsumeReceipt()
        {
            Assert.That(_receipts.BeginWorkshop(2), Is.True);
            Assert.That(_receipts.TryIssue(2, 6, 0, 1), Is.False);
            Assert.That(_receipts.TryIssue(1, 6, 8, 1), Is.False);
            Assert.That(_receipts.TryIssue(2, 6, 8, 0), Is.False);
            Assert.That(_receipts.TryIssue(2, 6, 8, 3), Is.True);
            Assert.That(_receipts.BeginWorkshop(2), Is.False);
            Assert.That(_receipts.GetProduced(8), Is.EqualTo(3));
            Assert.That(_receipts.BeginWorkshop(3), Is.True);
            Assert.That(_receipts.GetProduced(8), Is.Zero);
            Assert.That(_receipts.TryIssue(3, 6, 8, 2), Is.True);
        }

        [Test]
        public void DuplicateOrOldIntegratedReceiptCannotSpendStock()
        {
            _receipts.BeginWorkshop(1);
            _stock.SetStock(2, 18);
            var recipe = new Dictionary<int, int> { [2] = 2 };
            Assert.That(_driver.TryCraft(1, 1, 1, 2, 3, recipe), Is.True);
            Assert.That(_driver.TryCraft(1, 1, 2, 4, 1, recipe), Is.False);
            Assert.That(_receipts.BeginWorkshop(2), Is.True);
            Assert.That(_driver.TryCraft(1, 2, 2, 1, 4, recipe), Is.False);
            Assert.That(_stock.GetStock(2), Is.EqualTo(12));
            Assert.That(_driver.TryCraft(2, 1, 2, 1, 2, recipe), Is.True);
            Assert.That(_stock.GetStock(2), Is.EqualTo(8));
        }
    }
}
