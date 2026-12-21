using NUnit.Framework;
using UnityEngine;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class BeatClockRecoveryTests
    {
        private GameObject _owner;
        private RecoverableBeatClock _clock;
        private RecoverableBeatCues _cues;
        private BeatClockRecoverySession _session;

        [SetUp]
        public void SetUp()
        {
            _owner = new GameObject(nameof(BeatClockRecoveryTests));
            _clock = _owner.AddComponent<RecoverableBeatClock>();
            _cues = _owner.AddComponent<RecoverableBeatCues>();
            _session = _owner.AddComponent<BeatClockRecoverySession>();
            _session.Clock = _clock;
            _session.Cues = _cues;
        }

        [TearDown]
        public void TearDown() => Object.DestroyImmediate(_owner);

        private BeatClockRecoverySession FreshSession()
        {
            var session = _owner.AddComponent<BeatClockRecoverySession>();
            session.Clock = _owner.AddComponent<RecoverableBeatClock>();
            session.Cues = _owner.AddComponent<RecoverableBeatCues>();
            return session;
        }

        [Test]
        public void RebasedDeadlineKeepsRemainingDelay()
        {
            Assert.That(_clock.BeginTrack(5, 10, 3, 2), Is.True);
            Assert.That(_clock.TryTake(5, 12, out int first), Is.True);
            Assert.That(first, Is.Zero);
            double[] snapshot = _clock.Capture(13);
            Assert.That(_clock.Restore(snapshot, 100), Is.True);
            Assert.That(_clock.TryTake(5, 100.5, out int early), Is.False);
            Assert.That(early, Is.EqualTo(-1));
            Assert.That(_clock.TryTake(5, 101, out int next), Is.True);
            Assert.That(next, Is.EqualTo(1));
        }

        [Test]
        public void CueCheckpointRejectsDuplicatesOnRestoredTrack()
        {
            Assert.That(_cues.Begin(2), Is.True);
            Assert.That(_cues.TryFire(2, 5), Is.True);
            int[] saved = _cues.Capture();
            Assert.That(_cues.Begin(3), Is.True);
            Assert.That(_cues.Restore(saved), Is.True);
            Assert.That(_cues.TryFire(2, 5), Is.False);
            Assert.That(_cues.TryFire(3, 6), Is.False);
            Assert.That(_cues.TryFire(2, 0), Is.True);
            Assert.That(_cues.Capture(), Is.EqualTo(new[] { 2, 0, 5 }));
        }

        [Test]
        public void SessionResumesAfterAnAlreadyDeliveredBeat()
        {
            Assert.That(_session.Begin(7, 0, 3, 2), Is.True);
            Assert.That(_session.TryDeliver(7, 2, out int first), Is.True);
            Assert.That(first, Is.Zero);
            var resumed = FreshSession();
            Assert.That(resumed.TryRestoreCheckpoint(_clock.Capture(3), _cues.Capture(), 20), Is.True);
            Assert.That(resumed.TryDeliver(7, 20, out _), Is.False);
            Assert.That(resumed.TryDeliver(7, 21, out int next), Is.True);
            Assert.That(next, Is.EqualTo(1));
            Assert.That(resumed.Cues.FiredCount, Is.EqualTo(2));
        }
    }
}
