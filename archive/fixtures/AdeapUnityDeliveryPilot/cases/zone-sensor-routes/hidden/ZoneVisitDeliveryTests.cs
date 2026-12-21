using NUnit.Framework;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class ZoneVisitDeliveryTests
    {
        [Test]
        public void InvalidRangeLeavesExistingZoneUnchanged()
        {
            Assert.That(_bounds.Contains(0), Is.False);
            Assert.That(_bounds.Configure(3, 3), Is.False);
            Assert.That(_bounds.Configure(-9, -5), Is.True);
            Assert.That(_bounds.Configure(3, -2), Is.False);
            Assert.That(_bounds.Contains(-7), Is.True);
            Assert.That(_bounds.Contains(-5), Is.False);
            Assert.That(_bounds.Configure(-1, 2), Is.True);
            Assert.That(_bounds.Contains(-7), Is.False);
            Assert.That(_bounds.Contains(0), Is.True);
        }

        [Test]
        public void VisitorsHaveIndependentTicksAndClearResetsHistory()
        {
            Assert.That(_ledger.TryRecord(0, 1), Is.False);
            Assert.That(_ledger.TryRecord(1, -1), Is.False);
            Assert.That(_ledger.TryRecord(1, 8), Is.True);
            Assert.That(_ledger.TryRecord(2, 2), Is.True);
            Assert.That(_ledger.TryRecord(1, 3), Is.False);
            Assert.That(_ledger.TryRecord(1, 9), Is.True);
            Assert.That(_ledger.VisitCount, Is.EqualTo(3));
            _ledger.Clear();
            Assert.That(_ledger.VisitCount, Is.Zero);
            Assert.That(_ledger.TryRecord(1, 0), Is.True);
        }

        [Test]
        public void OutsideReportDoesNotConsumeTickAcrossZoneChange()
        {
            Assert.That(_bounds.Configure(-3, 1), Is.True);
            Assert.That(_route.TryVisit(1, 12, 2), Is.False);
            Assert.That(_bounds.Configure(2, 8), Is.True);
            Assert.That(_route.TryVisit(1, 12, 2), Is.True);
            Assert.That(_route.TryVisit(1, 12, 3), Is.False);
            Assert.That(_ledger.VisitCount, Is.EqualTo(1));
        }

        [Test]
        public void ReconfigurationDoesNotClearRouteVisitorHistory()
        {
            Assert.That(_bounds.Configure(0, 1), Is.True);
            Assert.That(_route.TryVisit(3, 9, 0), Is.True);
            Assert.That(_bounds.Configure(5, 6), Is.True);
            Assert.That(_route.TryVisit(3, 8, 5), Is.False);
            Assert.That(_route.TryVisit(4, 8, 5), Is.True);
            Assert.That(_route.TryVisit(3, 10, 5), Is.True);
            Assert.That(_ledger.VisitCount, Is.EqualTo(3));
        }
    }
}
