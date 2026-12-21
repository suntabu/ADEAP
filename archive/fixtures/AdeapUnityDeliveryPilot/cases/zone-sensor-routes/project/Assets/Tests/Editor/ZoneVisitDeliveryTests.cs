using NUnit.Framework;
using UnityEngine;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class ZoneVisitDeliveryTests
    {
        private GameObject _owner;
        private SurveyZoneBounds _bounds;
        private SurveyVisitLedger _ledger;
        private SurveyVisitRoute _route;

        [SetUp]
        public void SetUp()
        {
            _owner = new GameObject(nameof(ZoneVisitDeliveryTests));
            _bounds = _owner.AddComponent<SurveyZoneBounds>();
            _ledger = _owner.AddComponent<SurveyVisitLedger>();
            _route = _owner.AddComponent<SurveyVisitRoute>();
            _route.Bounds = _bounds;
            _route.Ledger = _ledger;
        }

        [TearDown]
        public void TearDown() => Object.DestroyImmediate(_owner);

        [Test]
        public void ZoneIncludesLowerBoundaryAndExcludesUpperBoundary()
        {
            Assert.That(_bounds.Configure(-2, 3), Is.True);
            Assert.That(_bounds.Contains(-2), Is.True);
            Assert.That(_bounds.Contains(2), Is.True);
            Assert.That(_bounds.Contains(3), Is.False);
        }

        [Test]
        public void LedgerRejectsARepeatedTickForTheSameVisitor()
        {
            Assert.That(_ledger.TryRecord(4, 0), Is.True);
            Assert.That(_ledger.TryRecord(4, 0), Is.False);
            Assert.That(_ledger.TryRecord(4, 1), Is.True);
            Assert.That(_ledger.VisitCount, Is.EqualTo(2));
        }

        [Test]
        public void RouteRecordsOnlyVisitsInsideTheZone()
        {
            Assert.That(_bounds.Configure(11, 14), Is.True);
            Assert.That(_route.TryVisit(5, 0, 10), Is.False);
            Assert.That(_route.TryVisit(5, 0, 11), Is.True);
            Assert.That(_route.TryVisit(5, 2, 14), Is.False);
            Assert.That(_ledger.VisitCount, Is.EqualTo(1));
        }
    }
}
