using NUnit.Framework;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class CheckpointRestoreTests
    {
        [Test]
        public void SavedSlotsRemainIsolatedFromLiveMutationsAndEachOther()
        {
            _inventory.Counts[5] = 10;
            _door.IsOpen = true;
            _coordinator.Save(1);
            _inventory.Counts[5] = 20;
            _door.IsOpen = false;
            _coordinator.Save(2);
            _inventory.Counts.Clear();

            _coordinator.Restore(1);
            Assert.That(_inventory.Counts[5], Is.EqualTo(10));
            Assert.That(_door.IsOpen, Is.True);
            _inventory.Counts[5] = 99;

            _coordinator.Restore(2);
            Assert.That(_inventory.Counts[5], Is.EqualTo(20));
            Assert.That(_door.IsOpen, Is.False);
            _coordinator.Restore(1);
            Assert.That(_inventory.Counts[5], Is.EqualTo(10));
        }

        [Test]
        public void ResavingTheSameSlotReplacesBothComponents()
        {
            _inventory.Counts[1] = 10;
            _door.IsOpen = true;
            _coordinator.Save(4);
            _inventory.Counts.Clear();
            _inventory.Counts[2] = 20;
            _door.IsOpen = false;
            _coordinator.Save(4);
            _inventory.Counts[1] = 15;
            _door.IsOpen = true;

            Assert.That(_coordinator.Restore(4), Is.True);
            Assert.That(_inventory.Counts.Count, Is.EqualTo(1));
            Assert.That(_inventory.Counts[2], Is.EqualTo(20));
            Assert.That(_door.IsOpen, Is.False);
        }

        [Test]
        public void RestoredEventObservesBothCommittedComponentsAndTheSlot()
        {
            _inventory.Counts[7] = 12;
            _door.IsOpen = true;
            _coordinator.Save(5);
            _inventory.Counts[7] = 90;
            _door.IsOpen = false;
            int eventSlot = -1;
            int eventCount = 0;
            bool eventDoor = false;
            int notifications = 0;
            _coordinator.Restored += slot =>
            {
                notifications++;
                eventSlot = slot;
                eventCount = _inventory.Counts[7];
                eventDoor = _door.IsOpen;
            };

            Assert.That(_coordinator.Restore(5), Is.True);
            Assert.That(notifications, Is.EqualTo(1));
            Assert.That(eventSlot, Is.EqualTo(5));
            Assert.That(eventCount, Is.EqualTo(12));
            Assert.That(eventDoor, Is.True);
        }

        [Test]
        public void SubscribersCanChangeLiveStateWithoutOverwritingTheCheckpoint()
        {
            _inventory.Counts[8] = 6;
            _door.IsOpen = false;
            _coordinator.Save(6);
            int observed = 0;
            _coordinator.Restored += _ =>
            {
                observed = _inventory.Counts[8];
                _inventory.Counts[8] = 42;
                _door.IsOpen = true;
            };

            Assert.That(_coordinator.Restore(6), Is.True);
            Assert.That(_inventory.Counts[8], Is.EqualTo(42));
            Assert.That(_coordinator.Restore(6), Is.True);
            Assert.That(observed, Is.EqualTo(6));
        }
    }
}
