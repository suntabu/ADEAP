using UnityEngine;
using NUnit.Framework;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class StealthDeliveryTests
    {
        private GameObject _owner;
        private DetectionMeter _meter;
        private AlarmCooldown _alarm;
        private StealthSession _session;

        [SetUp]
        public void SetUp()
        {
            _owner = new GameObject(nameof(StealthDeliveryTests));
            _meter = _owner.AddComponent<DetectionMeter>();
            _alarm = _owner.AddComponent<AlarmCooldown>();
            _session = _owner.AddComponent<StealthSession>();
            _session.Detection = _meter;
            _session.Alarm = _alarm;
        }

        [TearDown]
        public void TearDown() => Object.DestroyImmediate(_owner);

        [Test]
        public void DetectionSignalsOnlyItsCrossing()
        {
            Assert.That(_meter.BeginEncounter(1), Is.True);
            Assert.That(_meter.TrySample(1, 2, 6, out bool early), Is.True);
            Assert.That(early, Is.False);
            Assert.That(_meter.TrySample(1, 3, 4, out bool crossing), Is.True);
            Assert.That(crossing, Is.True);
            Assert.That(_meter.TrySample(1, 4, 1, out bool late), Is.True);
            Assert.That(late, Is.False);
        }

        [Test]
        public void AlarmCooldownAllowsExactDeadline()
        {
            Assert.That(_alarm.BeginEncounter(1), Is.True);
            Assert.That(_alarm.TryRaise(1, 1, 4), Is.True);
            Assert.That(_alarm.TryRaise(1, 2, 5.99), Is.False);
            Assert.That(_alarm.TryRaise(1, 2, 6), Is.True);
            Assert.That(_alarm.RaisedCount, Is.EqualTo(2));
        }

        [Test]
        public void ThresholdCrossingRaisesOneAlarm()
        {
            Assert.That(_session.Begin(3), Is.True);
            Assert.That(_session.ObserveNoise(3, 6, 7, 1), Is.False);
            Assert.That(_session.ObserveNoise(3, 7, 3, 2), Is.True);
            Assert.That(_session.ObserveNoise(3, 8, 2, 10), Is.False);
            Assert.That(_alarm.RaisedCount, Is.EqualTo(1));
        }
    }
}
