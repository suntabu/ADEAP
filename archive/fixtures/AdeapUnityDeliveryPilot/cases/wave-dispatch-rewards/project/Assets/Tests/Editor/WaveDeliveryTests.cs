using UnityEngine;
using NUnit.Framework;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class WaveDeliveryTests
    {
        private GameObject _owner;
        private WaveDispatch _dispatch;
        private WaveRewardLedger _ledger;
        private WaveSession _session;

        [SetUp]
        public void SetUp()
        {
            _owner = new GameObject(nameof(WaveDeliveryTests));
            _dispatch = _owner.AddComponent<WaveDispatch>();
            _ledger = _owner.AddComponent<WaveRewardLedger>();
            _session = _owner.AddComponent<WaveSession>();
            _session.Dispatch = _dispatch;
            _session.Rewards = _ledger;
        }

        [TearDown]
        public void TearDown() => Object.DestroyImmediate(_owner);

        [Test]
        public void DispatchWaitsForDueTimeAndReturnsIndex()
        {
            Assert.That(_dispatch.StartWave(3, 5, 2, 2), Is.True);
            Assert.That(_dispatch.TryDispatch(3, 6.99, out int early), Is.False);
            Assert.That(early, Is.EqualTo(-1));
            Assert.That(_dispatch.TryDispatch(3, 7, out int due), Is.True);
            Assert.That(due, Is.Zero);
        }

        [Test]
        public void LedgerAwardsAnIndexOnlyOnce()
        {
            Assert.That(_ledger.StartWave(2), Is.True);
            Assert.That(_ledger.TryAward(2, 1, 4), Is.True);
            Assert.That(_ledger.TryAward(2, 1, 9), Is.False);
            Assert.That(_ledger.Total, Is.EqualTo(4));
        }

        [Test]
        public void ScheduledSpawnsFeedTheRewardLedger()
        {
            Assert.That(_session.Begin(6, 10, 1, 2), Is.True);
            Assert.That(_session.SettleScheduledSpawn(6, 10.5), Is.False);
            Assert.That(_session.SettleScheduledSpawn(6, 11), Is.True);
            Assert.That(_session.SettleScheduledSpawn(6, 12), Is.True);
            Assert.That(_session.SettleScheduledSpawn(6, 13), Is.False);
            Assert.That(_ledger.Total, Is.EqualTo(6));
        }
    }
}
