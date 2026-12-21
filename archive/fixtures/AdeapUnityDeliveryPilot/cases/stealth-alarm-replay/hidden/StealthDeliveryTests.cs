using NUnit.Framework;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class StealthDeliveryTests
    {
        [Test]
        public void SamplesAreDeduplicatedAndRejectedSamplesAreInert()
        {
            Assert.That(_meter.TrySample(0, 1, 5, out _), Is.False);
            Assert.That(_meter.BeginEncounter(5), Is.True);
            Assert.That(_meter.TrySample(5, 2, 4, out _), Is.True);
            Assert.That(_meter.TrySample(5, 2, 10, out bool duplicate), Is.False);
            Assert.That(duplicate, Is.False);
            Assert.That(_meter.TrySample(4, 3, 10, out _), Is.False);
            Assert.That(_meter.TrySample(5, 0, 10, out _), Is.False);
            Assert.That(_meter.TrySample(5, 3, 0, out _), Is.False);
            Assert.That(_meter.Score, Is.EqualTo(4));
            Assert.That(_meter.TrySample(5, 3, 6, out bool crossing), Is.True);
            Assert.That(crossing, Is.True);
        }

        [Test]
        public void StaleBeginsDoNotResetEitherModule()
        {
            Assert.That(_session.Begin(8), Is.True);
            Assert.That(_session.ObserveNoise(8, 1, 10, 12), Is.True);
            Assert.That(_session.Begin(7), Is.False);
            Assert.That(_session.Begin(8), Is.False);
            Assert.That(_meter.Score, Is.EqualTo(10));
            Assert.That(_alarm.RaisedCount, Is.EqualTo(1));
            Assert.That(_session.SignalAlarm(8, 1, 14), Is.False);
            Assert.That(_session.SignalAlarm(7, 2, 14), Is.False);
        }

        [Test]
        public void NewEncounterResetsCountdownScoreAndIdentifierHistory()
        {
            Assert.That(_session.Begin(2), Is.True);
            Assert.That(_session.ObserveNoise(2, 42, 10, 50), Is.True);
            Assert.That(_session.Begin(3), Is.True);
            Assert.That(_meter.Score, Is.Zero);
            Assert.That(_alarm.RaisedCount, Is.Zero);
            Assert.That(_session.ObserveNoise(3, 42, 10, 50), Is.True);
            Assert.That(_alarm.RaisedCount, Is.EqualTo(1));
        }

        [Test]
        public void IndependentAlarmSignalsShareCooldownWithNoiseAlarms()
        {
            Assert.That(_session.Begin(3), Is.True);
            Assert.That(_session.ObserveNoise(3, 1, 10, 4), Is.True);
            Assert.That(_session.SignalAlarm(3, 2, 5), Is.False);
            Assert.That(_session.SignalAlarm(3, 2, 6), Is.True);
            Assert.That(_session.SignalAlarm(3, 0, 8), Is.False);
            Assert.That(_session.SignalAlarm(3, 1, 8), Is.False);
            Assert.That(_session.SignalAlarm(3, 3, 8), Is.True);
            Assert.That(_alarm.RaisedCount, Is.EqualTo(3));
        }
    }
}
