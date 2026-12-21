using NUnit.Framework;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class BeatClockRecoveryTests
    {
        [Test]
        public void NegativeOffsetKeepsOverdueBeatsAfterClockRebase()
        {
            Assert.That(_clock.BeginTrack(4, 10, 4, 2), Is.True);
            Assert.That(_clock.TryTake(4, 12, out _), Is.True);
            double[] saved = _clock.Capture(17);
            Assert.That(saved[4], Is.EqualTo(-3d));
            Assert.That(_clock.Restore(saved, 0), Is.True);
            Assert.That(_clock.TryTake(3, 0, out _), Is.False);
            Assert.That(_clock.TryTake(4, 0, out int second), Is.True);
            Assert.That(second, Is.EqualTo(1));
            Assert.That(_clock.TryTake(4, 0, out int third), Is.True);
            Assert.That(third, Is.EqualTo(2));
            Assert.That(_clock.TryTake(4, 0, out _), Is.False);
            Assert.That(_clock.TryTake(4, 1, out int last), Is.True);
            Assert.That(last, Is.EqualTo(3));
        }

        [Test]
        public void ClockRestoreValidatesNumbersAndDoesNotRetainArrays()
        {
            Assert.That(_clock.BeginTrack(7, 0, 3, 2), Is.True);
            Assert.That(_clock.Restore(new[] { 8d, 4, 1.5, 1, 0 }, 10), Is.False);
            Assert.That(_clock.Restore(new[] { 8d, 4, 5, 1, 0 }, 10), Is.False);
            Assert.That(_clock.Restore(new[] { 8d, 4, 4, 1, 1 }, 10), Is.False);
            Assert.That(_clock.Restore(new[] { 8d, 4, 1, 1, double.NaN }, 10), Is.False);
            Assert.That(_clock.Restore(null, 10), Is.False);
            Assert.That(_clock.TryTake(7, 2, out _), Is.True);
            double[] snapshot = { 8, 4, 1, 1, 1 };
            Assert.That(_clock.Restore(snapshot, 10), Is.True);
            snapshot[4] = 100;
            Assert.That(_clock.TryTake(8, 11, out int beat), Is.True);
            Assert.That(beat, Is.EqualTo(1));
        }

        [Test]
        public void CueRestoreValidatesDetachedCanonicalHistory()
        {
            Assert.That(_cues.Begin(6), Is.True);
            Assert.That(_cues.TryFire(6, 2), Is.True);
            Assert.That(_cues.Restore(new[] { 9, 1, 1 }), Is.False);
            Assert.That(_cues.Restore(new[] { 9, -1 }), Is.False);
            Assert.That(_cues.Restore(new[] { 0, 1 }), Is.False);
            Assert.That(_cues.Capture(), Is.EqualTo(new[] { 6, 2 }));
            int[] incoming = { 4, 6, 1 };
            Assert.That(_cues.Restore(incoming), Is.True);
            incoming[2] = 7;
            int[] outgoing = _cues.Capture();
            outgoing[1] = 7;
            Assert.That(_cues.Capture(), Is.EqualTo(new[] { 4, 1, 6 }));
            Assert.That(_cues.Begin(5), Is.True);
            Assert.That(_cues.FiredCount, Is.Zero);
        }

        [Test]
        public void AheadCueIsNotRepeatedAndLaterBeatsStillDeliver()
        {
            Assert.That(_session.Begin(8, 0, 3, 2), Is.True);
            Assert.That(_session.TryDeliver(8, 2, out _), Is.True);
            double[] beforeSecondCursorUpdate = _clock.Capture(7);
            Assert.That(_cues.TryFire(8, 1), Is.True);
            var resumed = FreshSession();
            Assert.That(resumed.TryRestoreCheckpoint(beforeSecondCursorUpdate, _cues.Capture(), 0), Is.True);
            Assert.That(resumed.TryDeliver(8, 0, out int replay), Is.False);
            Assert.That(replay, Is.EqualTo(-1));
            Assert.That(resumed.Cues.FiredCount, Is.EqualTo(2));
            Assert.That(resumed.TryDeliver(8, 0, out int fresh), Is.True);
            Assert.That(fresh, Is.EqualTo(2));
            Assert.That(resumed.Cues.FiredCount, Is.EqualTo(3));
        }

        [Test]
        public void InconsistentCheckpointDoesNotReplaceLivePlayback()
        {
            Assert.That(_session.Begin(5, 0, 3, 2), Is.True);
            Assert.That(_session.TryDeliver(5, 2, out _), Is.True);
            Assert.That(_session.TryRestoreCheckpoint(new[] { 6d, 4, 2, 1, 0 }, new[] { 6, 1, 2 }, 3), Is.False);
            Assert.That(_session.TryRestoreCheckpoint(new[] { 6d, 4, 2, 1, 0 }, new[] { 7, 0, 1 }, 3), Is.False);
            Assert.That(_session.TryRestoreCheckpoint(new[] { 6d, 4, 1, 1, 0 }, new[] { 6, 0, 2 }, 3), Is.False);
            Assert.That(_session.TryDeliver(5, 4, out int second), Is.True);
            Assert.That(second, Is.EqualTo(1));
            Assert.That(_cues.Capture(), Is.EqualTo(new[] { 5, 0, 1 }));
        }

        [Test]
        public void ExhaustedCheckpointKeepsTrackIdentityWithoutNewEffects()
        {
            Assert.That(_session.Begin(3, 0, 1, 1), Is.True);
            Assert.That(_session.TryDeliver(3, 1, out _), Is.True);
            double[] exhausted = _clock.Capture(20);
            Assert.That(exhausted[4], Is.EqualTo(0d));
            var resumed = FreshSession();
            Assert.That(resumed.TryRestoreCheckpoint(exhausted, _cues.Capture(), 0), Is.True);
            Assert.That(resumed.TryDeliver(3, 9, out _), Is.False);
            Assert.That(resumed.Begin(3, 1, 1, 1), Is.False);
            Assert.That(resumed.TryRestoreCheckpoint(new double[0], new int[0], 0), Is.True);
            Assert.That(resumed.Begin(3, 1, 1, 1), Is.True);
        }
    }
}
