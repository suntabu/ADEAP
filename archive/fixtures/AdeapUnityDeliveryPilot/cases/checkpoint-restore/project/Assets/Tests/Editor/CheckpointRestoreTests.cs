using NUnit.Framework;
using UnityEngine;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class CheckpointRestoreTests
    {
        private GameObject _owner;
        private CheckpointCoordinator _coordinator;
        private CheckpointInventory _inventory;
        private CheckpointDoor _door;

        [SetUp]
        public void SetUp()
        {
            _owner = new GameObject(nameof(CheckpointRestoreTests));
            _inventory = _owner.AddComponent<CheckpointInventory>();
            _door = _owner.AddComponent<CheckpointDoor>();
            _coordinator = _owner.AddComponent<CheckpointCoordinator>();
            _coordinator.Inventory = _inventory;
            _coordinator.Door = _door;
        }

        [TearDown]
        public void TearDown() => Object.DestroyImmediate(_owner);

        [Test]
        public void MissingSlotDoesNotTouchEitherComponentOrNotify()
        {
            _inventory.Counts[3] = 8;
            _door.IsOpen = true;
            int notifications = 0;
            _coordinator.Restored += _ => notifications++;

            Assert.That(_coordinator.Restore(17), Is.False);
            Assert.That(_inventory.Counts[3], Is.EqualTo(8));
            Assert.That(_door.IsOpen, Is.True);
            Assert.That(notifications, Is.Zero);
        }

        [Test]
        public void RestoreUpdatesInventoryAndDoor()
        {
            _inventory.Counts[3] = 8;
            _door.IsOpen = true;
            _coordinator.Save(2);

            _inventory.Counts[3] = 1;
            _inventory.Counts[4] = 9;
            _door.IsOpen = false;

            Assert.That(_coordinator.Restore(2), Is.True);
            Assert.That(_inventory.Counts[3], Is.EqualTo(8));
            Assert.That(_inventory.Counts.ContainsKey(4), Is.False);
            Assert.That(_door.IsOpen, Is.True);
        }
    }
}
