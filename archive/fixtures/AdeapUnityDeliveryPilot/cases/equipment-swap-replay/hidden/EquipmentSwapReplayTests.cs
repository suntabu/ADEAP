using NUnit.Framework;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class EquipmentSwapReplayTests
    {
        [Test]
        public void EmptySlotsCanBeInstalledMoreThanOnceButAnItemCannot()
        {
            SetInitial();
            Assert.That(_slots.Install(4, 0), Is.True);
            Assert.That(_slots.Install(5, 11), Is.False);
            Assert.That(_slots.Install(5, -1), Is.False);
            Assert.That(_slots.Install(2, 5), Is.False);
            Assert.That(_slots.ReadItem(2), Is.EqualTo(22));
            Assert.That(_slots.ReadRevision(5), Is.Zero);
        }

        [Test]
        public void MissingAndSelfSwapCannotCreateOrIncrementSlots()
        {
            SetInitial();
            Assert.That(_slots.TrySwap(new EquipmentSwap(1, 4, 11, 0, 1, 0)), Is.False);
            Assert.That(_slots.TrySwap(new EquipmentSwap(1, 1, 11, 11, 1, 1)), Is.False);
            Assert.That(_slots.ReadRevision(1), Is.EqualTo(1));
            Assert.That(_slots.ReadRevision(4), Is.Zero);
        }

        [Test]
        public void FailedReplayDoesNotReevaluateAfterTheTargetSlotAppears()
        {
            SetInitial();
            var toNewSlot = new EquipmentSwap(1, 4, 11, 0, 1, 1);
            Assert.That(_driver.Apply(1, 9, toNewSlot), Is.False);
            Assert.That(_slots.Install(4, 0), Is.True);
            Assert.That(_driver.Apply(1, 9, toNewSlot), Is.False);
            Assert.That(_slots.ReadItem(1), Is.EqualTo(11));
            Assert.That(_driver.Apply(1, 10, toNewSlot), Is.True);
            Assert.That(_slots.ReadItem(4), Is.EqualTo(11));
        }

        [Test]
        public void InvalidOperationIdNeverChangesSlotsOrConsumesAValidId()
        {
            SetInitial();
            Assert.That(_driver.Apply(1, 0, FirstSwap()), Is.False);
            Assert.That(_slots.ReadRevision(1), Is.EqualTo(1));
            Assert.That(_driver.Apply(1, 1, FirstSwap()), Is.True);
            Assert.That(_journal.Begin(1), Is.False);
            Assert.That(_journal.Lookup(1, 1, FirstSwap(), out bool applied), Is.EqualTo(1));
            Assert.That(applied, Is.True);
        }
    }
}
