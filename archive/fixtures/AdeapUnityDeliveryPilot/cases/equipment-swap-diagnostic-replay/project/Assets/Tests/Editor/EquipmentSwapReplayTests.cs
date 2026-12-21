using NUnit.Framework;
using UnityEngine;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class EquipmentSwapReplayTests
    {
        private GameObject _owner;
        private EquipmentSlotTable _slots;
        private EquipmentSwapJournal _journal;
        private EquipmentSwapCoordinator _driver;

        [SetUp]
        public void SetUp()
        {
            _owner = new GameObject(nameof(EquipmentSwapReplayTests));
            _slots = _owner.AddComponent<EquipmentSlotTable>();
            _journal = _owner.AddComponent<EquipmentSwapJournal>();
            _driver = _owner.AddComponent<EquipmentSwapCoordinator>();
            _driver.Primary = _slots;
            _driver.Secondary = _journal;
        }

        [TearDown]
        public void TearDown() => UnityEngine.Object.DestroyImmediate(_owner);

        private static EquipmentSwap FirstSwap() => new EquipmentSwap(1, 2, 11, 22, 1, 1);

        private void SetInitial()
        {
            Assert.That(_slots.Install(1, 11), Is.True);
            Assert.That(_slots.Install(2, 22), Is.True);
            Assert.That(_slots.Install(3, 0), Is.True);
            Assert.That(_journal.Begin(1), Is.True);
        }

        [Test]
        public void StaleRightRevisionCannotMutateEitherSlot()
        {
            SetInitial();
            Assert.That(_slots.TrySwap(new EquipmentSwap(1, 2, 11, 22, 1, 9)), Is.False,
                "The right slot revision must be checked before any left-slot write.");
            Assert.That(_slots.ReadItem(1), Is.EqualTo(11));
            Assert.That(_slots.ReadItem(2), Is.EqualTo(22));
            Assert.That(_slots.ReadRevision(1), Is.EqualTo(1));
            Assert.That(_slots.TrySwap(FirstSwap()), Is.True);
            Assert.That(_slots.ReadRevision(2), Is.EqualTo(2));
        }

        [Test]
        public void JournalReplaysFailedOutcomesAndRejectsConflictingSignatures()
        {
            SetInitial();
            Assert.That(_journal.TryRecord(1, 3, FirstSwap(), false), Is.True);
            Assert.That(_journal.Lookup(1, 3, FirstSwap(), out bool outcome), Is.EqualTo(1),
                "A recorded rejection is final evidence rather than an unseen request.");
            Assert.That(outcome, Is.False);
            Assert.That(_journal.Lookup(1, 3, new EquipmentSwap(1, 2, 11, 22, 2, 1), out _), Is.EqualTo(-1));
            Assert.That(_journal.TryRecord(1, 3, FirstSwap(), true), Is.False);
        }

        [Test]
        public void InterleavedFreshStaleAndReplayedSignalsKeepBothSlotRevisions()
        {
            SetInitial();
            var first = FirstSwap();
            Assert.That(_driver.Apply(1, 1, first), Is.True);
            Assert.That(_driver.Apply(1, 2, new EquipmentSwap(1, 3, 22, 0, 1, 1)), Is.False);
            var move = new EquipmentSwap(1, 3, 22, 0, 2, 1);
            Assert.That(_driver.Apply(1, 3, move), Is.True);
            Assert.That(_driver.Apply(1, 1, first), Is.True,
                "Reply to the stale duplicate using its old outcome without applying the swap a second time.");
            Assert.That(_driver.Apply(1, 2, move), Is.False);
            Assert.That(_driver.Apply(1, 3, move), Is.True);
            Assert.That(_slots.ReadItem(1), Is.Zero);
            Assert.That(_slots.ReadItem(2), Is.EqualTo(11));
            Assert.That(_slots.ReadItem(3), Is.EqualTo(22));
            Assert.That(_slots.ReadRevision(1), Is.EqualTo(3));
            Assert.That(_slots.ReadRevision(2), Is.EqualTo(2));
            Assert.That(_slots.ReadRevision(3), Is.EqualTo(2));
        }

        [Test]
        public void NewLoadoutRejectsOldPacketsEvenWhenTheSwapStillFits()
        {
            SetInitial();
            Assert.That(_driver.Apply(1, 1, FirstSwap()), Is.True);
            var undo = new EquipmentSwap(1, 2, 22, 11, 2, 2);
            Assert.That(_journal.Begin(2), Is.True);
            Assert.That(_driver.Apply(1, 2, undo), Is.False,
                "The active loadout check precedes slot validation and mutation.");
            Assert.That(_slots.ReadItem(1), Is.EqualTo(22));
            Assert.That(_driver.Apply(2, 1, undo), Is.True);
            Assert.That(_slots.ReadItem(1), Is.EqualTo(11));
        }

        [Test]
        public void ExistingSlotCannotBeReinstalledWithAnotherItem()
        {
            SetInitial();
            Assert.That(_slots.Install(2, 5), Is.False,
                "Install accepts only a new slot. Reinstalling slot 2 must not replace item 22 with item 5.");
            Assert.That(_slots.ReadItem(2), Is.EqualTo(22));
            Assert.That(_slots.ReadRevision(2), Is.EqualTo(1));
        }
    }
}
