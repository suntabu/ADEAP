using NUnit.Framework;
using UnityEngine;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class QuestObjectiveRoutingTests
    {
        private GameObject _owner;
        private ObjectiveProgress _progress;
        private ObjectiveEventLedger _ledger;
        private QuestObjectiveRouter _driver;

        [SetUp]
        public void SetUp()
        {
            _owner = new GameObject(nameof(QuestObjectiveRoutingTests));
            _progress = _owner.AddComponent<ObjectiveProgress>();
            _ledger = _owner.AddComponent<ObjectiveEventLedger>();
            _driver = _owner.AddComponent<QuestObjectiveRouter>();
            _driver.Primary = _progress;
            _driver.Secondary = _ledger;
        }

        [TearDown]
        public void TearDown() => UnityEngine.Object.DestroyImmediate(_owner);

        [Test]
        public void ProgressClampsEachLaneAndCompletesOnlyWhenBothAreFull()
        {
            Assert.That(_progress.BeginQuest(2, 3, 4), Is.True);
            Assert.That(_progress.TryAdd(2, 1, 10, out bool first), Is.True);
            Assert.That(first, Is.False);
            Assert.That(_progress.Travel, Is.EqualTo(3));
            Assert.That(_progress.TryAdd(2, 2, 4, out bool second), Is.True);
            Assert.That(second, Is.True);
        }

        [Test]
        public void LedgerReadDoesNotClaimAndRememberDeduplicates()
        {
            Assert.That(_ledger.BeginQuest(2), Is.True);
            Assert.That(_ledger.IsNew(2, 9), Is.True);
            Assert.That(_ledger.IsNew(2, 9), Is.True);
            Assert.That(_ledger.TryRemember(2, 9), Is.True);
            Assert.That(_ledger.TryRemember(2, 9), Is.False);
        }

        [Test]
        public void ReplayingOneEventCannotAdvanceAnotherObjective()
        {
            Assert.That(_driver.Begin(1, 2, 2), Is.True);
            Assert.That(_driver.Apply(1, 6, 1, 2), Is.True);
            Assert.That(_driver.Apply(1, 6, 2, 2), Is.False);
            Assert.That(_progress.Combat, Is.Zero);
            Assert.That(_driver.Apply(1, 7, 2, 2), Is.True);
        }
    }
}
