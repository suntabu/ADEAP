using NUnit.Framework;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class WalletDeliveryTests
    {
        [Test]
        public void InvalidConfigurationsAndSpendsAreInert()
        {
            Assert.That(_purse.TrySpend(1), Is.False);
            Assert.That(_purse.Configure(9, 8), Is.True);
            Assert.That(_purse.Configure(0, 0), Is.False);
            Assert.That(_purse.Configure(3, 4), Is.False);
            Assert.That(_purse.Configure(5, -1), Is.False);
            Assert.That(_purse.TrySpend(0), Is.False);
            Assert.That(_purse.TrySpend(-1), Is.False);
            Assert.That(_purse.TrySpend(9), Is.False);
            Assert.That(_purse.Capacity, Is.EqualTo(9));
            Assert.That(_purse.Balance, Is.EqualTo(8));
            Assert.That(_purse.Configure(2, 0), Is.True);
            Assert.That(_purse.Capacity, Is.EqualTo(2));
            Assert.That(_purse.Balance, Is.Zero);
        }

        [Test]
        public void RejectedPricesDoNotConsumeVoucherIds()
        {
            Assert.That(_book.RecordRedeemed(0, 6), Is.False);
            Assert.That(_book.RecordRedeemed(3, 0), Is.False);
            Assert.That(_book.RecordRedeemed(3, 7), Is.False);
            Assert.That(_book.UsedCount, Is.Zero);
            Assert.That(_book.RecordRedeemed(3, 6), Is.True);
            Assert.That(_book.RecordRedeemed(3, 1), Is.False);
        }

        [Test]
        public void InsufficientFundsLeaveVoucherAvailable()
        {
            Assert.That(_purse.Configure(5, 2), Is.True);
            Assert.That(_checkout.Purchase(4, 3), Is.False);
            Assert.That(_purse.Balance, Is.EqualTo(2));
            Assert.That(_book.UsedCount, Is.Zero);
            Assert.That(_purse.Configure(5, 5), Is.True);
            Assert.That(_checkout.Purchase(4, 3), Is.True);
            Assert.That(_purse.Balance, Is.EqualTo(2));
        }

        [Test]
        public void InvalidAndDuplicatePurchasesLeaveBalanceUntouched()
        {
            Assert.That(_purse.Configure(12, 12), Is.True);
            Assert.That(_checkout.Purchase(4, 7), Is.False);
            Assert.That(_checkout.Purchase(4, 6), Is.True);
            Assert.That(_checkout.Purchase(4, 1), Is.False);
            Assert.That(_checkout.Purchase(-2, 2), Is.False);
            Assert.That(_checkout.Purchase(5, 1), Is.True);
            Assert.That(_purse.Balance, Is.EqualTo(5));
            Assert.That(_book.UsedCount, Is.EqualTo(2));
        }
    }
}
