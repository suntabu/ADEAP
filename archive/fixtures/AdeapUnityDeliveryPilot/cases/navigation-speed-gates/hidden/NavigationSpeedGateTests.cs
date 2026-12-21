using NUnit.Framework;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class NavigationSpeedGateTests
    {
        [Test]
        public void ReplacementRejectsStaleRoutesAndInvalidStartsAreInert()
        {
            Assert.That(_waypoints.Begin(10, 3), Is.True);
            Assert.That(_waypoints.TryPass(10, 0), Is.True);
            Assert.That(_waypoints.Begin(11, 0), Is.False);
            Assert.That(_waypoints.Begin(9, 2), Is.False);
            Assert.That(_waypoints.NextIndex, Is.EqualTo(1));
            Assert.That(_waypoints.Begin(11, 1), Is.True);
            Assert.That(_waypoints.TryPass(10, 0), Is.False);
            Assert.That(_waypoints.TryPass(11, 0), Is.True);
            Assert.That(_waypoints.TryPass(11, 1), Is.False);
        }

        [Test]
        public void InvalidSpeedConfigurationLeavesBothLimitsIntact()
        {
            Assert.That(_envelope.CanTraverse(0, 1, false), Is.False);
            Assert.That(_envelope.Configure(9, 4), Is.True);
            Assert.That(_envelope.Configure(5, 7), Is.False);
            Assert.That(_envelope.Configure(10, 0), Is.False);
            Assert.That(_envelope.CanTraverse(9, 1, false), Is.True);
            Assert.That(_envelope.CanTraverse(10, 1, false), Is.False);
            Assert.That(_envelope.CanTraverse(4, 1, true), Is.True);
            Assert.That(_envelope.CanTraverse(5, 1, true), Is.False);
        }

        [Test]
        public void SpeedArithmeticDoesNotOverflowAndRejectsInvalidMeasurements()
        {
            Assert.That(_envelope.Configure(int.MaxValue, int.MaxValue), Is.True);
            Assert.That(_envelope.CanTraverse(int.MaxValue, 2, true), Is.True);
            Assert.That(_envelope.CanTraverse(0, 0, false), Is.False);
            Assert.That(_envelope.CanTraverse(-1, 1, true), Is.False);
            Assert.That(_envelope.CanTraverse(0, 1, false), Is.True);
        }

        [Test]
        public void SafetyAndSequenceMustBothAcceptCurrentRoute()
        {
            Assert.That(_envelope.Configure(10, 3), Is.True);
            Assert.That(_waypoints.Begin(5, 2), Is.True);
            Assert.That(_waypoints.Begin(6, 2), Is.True);
            Assert.That(_route.TryCross(5, 0, 0, 1, false), Is.False);
            Assert.That(_route.TryCross(6, 1, 2, 1, true), Is.False);
            Assert.That(_route.TryCross(6, 0, 9, 1, false), Is.True);
            Assert.That(_route.TryCross(6, 1, 9, 1, true), Is.False);
            Assert.That(_route.TryCross(6, 1, 9, 3, true), Is.True);
        }
    }
}
