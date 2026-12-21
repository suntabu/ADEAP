using NUnit.Framework;
using UnityEngine;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class ConvoyRouteHandoffTests
    {
        private GameObject _owner;
        private RouteHandoffLedger _routes;
        private ConvoyCapacityPool _capacity;
        private ConvoyHandoffCoordinator _driver;

        [SetUp]
        public void SetUp()
        {
            _owner = new GameObject(nameof(ConvoyRouteHandoffTests));
            _routes = _owner.AddComponent<RouteHandoffLedger>();
            _capacity = _owner.AddComponent<ConvoyCapacityPool>();
            _driver = _owner.AddComponent<ConvoyHandoffCoordinator>();
            _driver.Primary = _routes;
            _driver.Secondary = _capacity;
        }

        [TearDown]
        public void TearDown() => UnityEngine.Object.DestroyImmediate(_owner);

        private void BoardFirst()
        {
            Assert.That(_routes.Register(7, 1), Is.True);
            Assert.That(_capacity.SetCapacity(1, 10), Is.True);
            Assert.That(_capacity.SetCapacity(2, 6), Is.True);
            Assert.That(_capacity.Board(7, 1, 4), Is.True);
        }

        [Test]
        public void DestinationHoldDoesNotFreeOccupiedSource()
        {
            BoardFirst();
            var ticket = new HandoffTicket(7, 1, 1, 2);
            Assert.That(_capacity.TryHold(ticket, out var receipt), Is.True);
            Assert.That(_capacity.Available(1), Is.EqualTo(6), "Source seats remain occupied until apply.");
            Assert.That(_capacity.Available(2), Is.EqualTo(2), "Held destination seats count against capacity.");
            Assert.That(_capacity.Release(receipt), Is.True);
            Assert.That(_capacity.Available(2), Is.EqualTo(6));
        }

        [Test]
        public void LedgerRejectsReceiptForDifferentDestination()
        {
            BoardFirst();
            Assert.That(_routes.Prepare(7, 1, 1, 2), Is.True);
            Assert.That(_routes.TryGetPending(7, 1, out var ticket), Is.True);
            Assert.That(_routes.Commit(ticket, new CapacityReceipt(new HandoffTicket(7, 1, 1, 3), 4)), Is.False,
                "Ledger commit must bind the same convoy, attempt, source and destination.");
            Assert.That(_routes.CurrentRoute(7), Is.EqualTo(1));
        }

        [Test]
        public void RejectedIntegratedMoveDoesNotReleaseSourceOrLeavePending()
        {
            BoardFirst();
            Assert.That(_capacity.SetCapacity(2, 3), Is.True);
            Assert.That(_driver.TryMove(7, 1, 1, 2), Is.False, "No transfer without enough destination capacity.");
            Assert.That(_routes.CurrentRoute(7), Is.EqualTo(1));
            Assert.That(_routes.TryGetPending(7, 1, out _), Is.False);
            Assert.That(_capacity.Available(1), Is.EqualTo(6));
        }

        [Test]
        public void IntegratedMoveCanTransferAgainUsingCommittedRoute()
        {
            BoardFirst();
            Assert.That(_capacity.SetCapacity(3, 5), Is.True);
            Assert.That(_driver.TryMove(7, 1, 1, 2), Is.True);
            Assert.That(_driver.TryMove(7, 2, 2, 3), Is.True);
            Assert.That(_routes.CurrentRoute(7), Is.EqualTo(3));
            Assert.That(_capacity.Available(1), Is.EqualTo(10));
            Assert.That(_capacity.Available(2), Is.EqualTo(6));
            Assert.That(_capacity.Available(3), Is.EqualTo(1));
        }
    }
}
