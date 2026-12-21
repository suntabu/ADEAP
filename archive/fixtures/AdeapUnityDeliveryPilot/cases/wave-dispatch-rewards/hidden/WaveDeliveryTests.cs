using NUnit.Framework;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class WaveDeliveryTests
    {
        [Test]
        public void CatchUpKeepsOriginalScheduleAndDoesNotConsumeOnStaleWave()
        {
            Assert.That(_dispatch.StartWave(4, 10, 2, 3), Is.True);
            Assert.That(_dispatch.TryDispatch(3, 15, out int wrong), Is.False);
            Assert.That(wrong, Is.EqualTo(-1));
            Assert.That(_dispatch.TryDispatch(4, 15, out int first), Is.True);
            Assert.That(first, Is.Zero);
            Assert.That(_dispatch.TryDispatch(4, 15, out int second), Is.True);
            Assert.That(second, Is.EqualTo(1));
            Assert.That(_dispatch.TryDispatch(4, 15, out _), Is.False);
            Assert.That(_dispatch.TryDispatch(4, 16, out int last), Is.True);
            Assert.That(last, Is.EqualTo(2));
        }

        [Test]
        public void BadStartsAreInertAndZeroIntervalCanDispatchRepeatedly()
        {
            Assert.That(_dispatch.StartWave(2, 4, 0, 2), Is.True);
            Assert.That(_dispatch.TryDispatch(2, 4, out _), Is.True);
            Assert.That(_dispatch.StartWave(2, 99, 4, 1), Is.False);
            Assert.That(_dispatch.StartWave(3, 4, -1, 2), Is.False);
            Assert.That(_dispatch.StartWave(3, 4, 0, 0), Is.False);
            Assert.That(_dispatch.TryDispatch(2, 4, out int second), Is.True);
            Assert.That(second, Is.EqualTo(1));
            Assert.That(_dispatch.TryDispatch(2, 4, out _), Is.False);
        }

        [Test]
        public void RejectedRewardsDoNotConsumeIndexAndNewWaveResetsLedger()
        {
            Assert.That(_ledger.TryAward(0, 0, 2), Is.False);
            Assert.That(_ledger.StartWave(3), Is.True);
            Assert.That(_ledger.TryAward(2, 9, 8), Is.False);
            Assert.That(_ledger.TryAward(3, -1, 8), Is.False);
            Assert.That(_ledger.TryAward(3, 9, 0), Is.False);
            Assert.That(_ledger.TryAward(3, 9, 7), Is.True);
            Assert.That(_ledger.StartWave(2), Is.False);
            Assert.That(_ledger.Total, Is.EqualTo(7));
            Assert.That(_ledger.StartWave(4), Is.True);
            Assert.That(_ledger.Total, Is.Zero);
            Assert.That(_ledger.TryAward(4, 9, 3), Is.True);
        }

        [Test]
        public void ReplacingWaveMakesOldScheduledAndDirectRewardsStale()
        {
            Assert.That(_session.Begin(7, 0, 0, 2), Is.True);
            Assert.That(_session.SettleScheduledSpawn(7, 0), Is.True);
            Assert.That(_session.Begin(8, 10, 1, 1), Is.True);
            Assert.That(_session.SettleScheduledSpawn(7, 99), Is.False);
            Assert.That(_ledger.TryAward(7, 1, 9), Is.False);
            Assert.That(_session.SettleScheduledSpawn(8, 11), Is.True);
            Assert.That(_ledger.Total, Is.EqualTo(3));
        }
    }
}
