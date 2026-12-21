using NUnit.Framework;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class ConvoyRouteHandoffTests
    {
        [Test]
        public void WrongCommittedRouteAndTamperedReceiptDoNotConsumeHold()
        {
            BoardFirst();
            Assert.That(_capacity.TryHold(new HandoffTicket(7, 1, 1, 2), out var receipt), Is.True);
            Assert.That(_capacity.Apply(receipt, 1), Is.False);
            Assert.That(_capacity.Release(new CapacityReceipt(receipt.Ticket, 3)), Is.False);
            Assert.That(_capacity.Apply(receipt, 2), Is.True);
            Assert.That(_capacity.Apply(receipt, 2), Is.False);
            Assert.That(_capacity.Available(1), Is.EqualTo(10));
        }

        [Test]
        public void CancelKeepsAcceptedAttemptWatermark()
        {
            BoardFirst();
            Assert.That(_routes.Prepare(7, 5, 1, 2), Is.True);
            Assert.That(_routes.Cancel(7, 4), Is.False);
            Assert.That(_routes.Cancel(7, 5), Is.True);
            Assert.That(_routes.Prepare(7, 5, 1, 2), Is.False);
            Assert.That(_driver.TryMove(7, 6, 1, 2), Is.True);
        }

        [Test]
        public void HoldsCompeteAndCannotBeOvercommittedByShrinkingRoute()
        {
            BoardFirst();
            Assert.That(_capacity.Board(8, 1, 3), Is.True);
            Assert.That(_capacity.TryHold(new HandoffTicket(7, 2, 1, 2), out var receipt), Is.True);
            Assert.That(_capacity.SetCapacity(2, 3), Is.False);
            Assert.That(_capacity.TryHold(new HandoffTicket(8, 2, 1, 2), out _), Is.False);
            Assert.That(_capacity.Release(receipt), Is.True);
            Assert.That(_capacity.TryHold(new HandoffTicket(8, 2, 1, 2), out _), Is.True);
        }

        [Test]
        public void CommitConsumesPreparedTicketAndKeepsRejectedWorkInert()
        {
            BoardFirst();
            Assert.That(_routes.Prepare(7, 2, 2, 1), Is.False);
            Assert.That(_routes.Prepare(7, 2, 1, 2), Is.True);
            Assert.That(_routes.TryGetPending(7, 2, out var ticket), Is.True);
            Assert.That(_routes.Commit(ticket, new CapacityReceipt(ticket, 0)), Is.False);
            Assert.That(_routes.Commit(ticket, new CapacityReceipt(ticket, 4)), Is.True);
            Assert.That(_routes.Commit(ticket, new CapacityReceipt(ticket, 4)), Is.False);
            Assert.That(_routes.CurrentRoute(7), Is.EqualTo(2));
        }
    }
}
