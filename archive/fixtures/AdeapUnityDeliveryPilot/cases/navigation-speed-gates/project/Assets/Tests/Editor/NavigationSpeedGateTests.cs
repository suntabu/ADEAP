using NUnit.Framework;
using UnityEngine;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class NavigationSpeedGateTests
    {
        private GameObject _owner;
        private NavigationWaypointSequence _waypoints;
        private NavigationSpeedEnvelope _envelope;
        private NavigationSpeedRoute _route;

        [SetUp]
        public void SetUp()
        {
            _owner = new GameObject(nameof(NavigationSpeedGateTests));
            _waypoints = _owner.AddComponent<NavigationWaypointSequence>();
            _envelope = _owner.AddComponent<NavigationSpeedEnvelope>();
            _route = _owner.AddComponent<NavigationSpeedRoute>();
            _route.Waypoints = _waypoints;
            _route.Envelope = _envelope;
        }

        [TearDown]
        public void TearDown() => Object.DestroyImmediate(_owner);

        [Test]
        public void WaypointsRequireExactSequence()
        {
            Assert.That(_waypoints.Begin(4, 2), Is.True);
            Assert.That(_waypoints.TryPass(4, 1), Is.False);
            Assert.That(_waypoints.TryPass(4, 0), Is.True);
            Assert.That(_waypoints.TryPass(4, 0), Is.False);
            Assert.That(_waypoints.TryPass(4, 1), Is.True);
            Assert.That(_waypoints.NextIndex, Is.EqualTo(2));
        }

        [Test]
        public void CautionUsesItsOwnBoundary()
        {
            Assert.That(_envelope.Configure(8, 3), Is.True);
            Assert.That(_envelope.CanTraverse(6, 2, true), Is.True);
            Assert.That(_envelope.CanTraverse(7, 2, true), Is.False);
            Assert.That(_envelope.CanTraverse(7, 2, false), Is.True);
        }

        [Test]
        public void FastLegLeavesWaypointAvailableForRetry()
        {
            Assert.That(_waypoints.Begin(8, 1), Is.True);
            Assert.That(_envelope.Configure(6, 2), Is.True);
            Assert.That(_route.TryCross(8, 0, 5, 2, true), Is.False);
            Assert.That(_waypoints.NextIndex, Is.Zero);
            Assert.That(_route.TryCross(8, 0, 4, 2, true), Is.True);
            Assert.That(_route.TryCross(8, 0, 4, 2, true), Is.False);
        }
    }
}
