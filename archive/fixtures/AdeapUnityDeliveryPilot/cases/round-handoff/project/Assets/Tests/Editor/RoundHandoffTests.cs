using NUnit.Framework;
using UnityEngine;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class RoundHandoffTests
    {
        private GameObject _owner;
        private RoundHandoff _handoff;
        private RoundClock _clock;
        private RoundScoreLedger _scores;

        [SetUp]
        public void SetUp()
        {
            _owner = new GameObject(nameof(RoundHandoffTests));
            _clock = _owner.AddComponent<RoundClock>();
            _scores = _owner.AddComponent<RoundScoreLedger>();
            _handoff = _owner.AddComponent<RoundHandoff>();
            _handoff.Clock = _clock;
            _handoff.Scores = _scores;
        }

        [TearDown]
        public void TearDown() => Object.DestroyImmediate(_owner);

        [Test]
        public void ActiveRoundStartsItsClockAndAcceptsAValidScore()
        {
            Assert.That(_handoff.BeginRound(1, 2, 3), Is.True);
            Assert.That(_handoff.IsOpen, Is.True);
            Assert.That(_handoff.CurrentRoundId, Is.EqualTo(1));
            Assert.That(_clock.Deadline, Is.EqualTo(5));
            Assert.That(_handoff.TryScore(1, 6, 42, 2, 4), Is.True);
            Assert.That(_scores.Get(42), Is.EqualTo(2));
        }

        [Test]
        public void TickClosesAtTheExactDeadlineOnlyOnce()
        {
            _handoff.BeginRound(4, 5, 2);

            Assert.That(_handoff.Tick(4, 6.75), Is.False);
            Assert.That(_handoff.IsOpen, Is.True);
            Assert.That(_handoff.Tick(4, 7), Is.True);
            Assert.That(_handoff.IsOpen, Is.False);
            Assert.That(_handoff.Tick(4, 8), Is.False);
            Assert.That(_handoff.TryScore(4, 6, 42, 1, 8), Is.False);
        }
    }
}
