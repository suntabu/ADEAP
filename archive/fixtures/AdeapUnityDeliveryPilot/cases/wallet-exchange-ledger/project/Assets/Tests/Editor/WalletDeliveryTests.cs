using NUnit.Framework;
using UnityEngine;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class WalletDeliveryTests
    {
        private GameObject _owner;
        private CoinPurse _purse;
        private VoucherBook _book;
        private MarketVoucherCheckout _checkout;

        [SetUp]
        public void SetUp()
        {
            _owner = new GameObject(nameof(WalletDeliveryTests));
            _purse = _owner.AddComponent<CoinPurse>();
            _book = _owner.AddComponent<VoucherBook>();
            _checkout = _owner.AddComponent<MarketVoucherCheckout>();
            _checkout.Purse = _purse;
            _checkout.Vouchers = _book;
        }

        [TearDown]
        public void TearDown() => Object.DestroyImmediate(_owner);

        [Test]
        public void PurseSpendsExactBalance()
        {
            Assert.That(_purse.Configure(5, 5), Is.True);
            Assert.That(_purse.TrySpend(5), Is.True);
            Assert.That(_purse.Balance, Is.Zero);
            Assert.That(_purse.TrySpend(1), Is.False);
        }

        [Test]
        public void VoucherPreviewIsReadOnly()
        {
            Assert.That(_book.CanRedeem(1, 2), Is.True);
            Assert.That(_book.CanRedeem(1, 2), Is.True);
            Assert.That(_book.UsedCount, Is.Zero);
            Assert.That(_book.RecordRedeemed(1, 2), Is.True);
            Assert.That(_book.CanRedeem(1, 3), Is.False);
            Assert.That(_book.UsedCount, Is.EqualTo(1));
        }

        [Test]
        public void CheckoutDebitsAndConsumesVoucher()
        {
            Assert.That(_purse.Configure(10, 8), Is.True);
            Assert.That(_checkout.Purchase(7, 3), Is.True);
            Assert.That(_purse.Balance, Is.EqualTo(5));
            Assert.That(_book.UsedCount, Is.EqualTo(1));
        }
    }
}
