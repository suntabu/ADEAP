using NUnit.Framework;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class AbilityPredictionDeliveryTests
    {
        [Test]
        public void OlderAuthorityKeepsNewerPredictionAndLaterAuthorityCanLowerDeadline()
        {
            Assert.That(_forecast.Predict(8, 10, 7), Is.True);
            Assert.That(_forecast.Reconcile(6, 25), Is.True);
            Assert.That(_forecast.ReadyAt, Is.EqualTo(25));
            Assert.That(_forecast.Reconcile(7, 11), Is.True);
            Assert.That(_forecast.ReadyAt, Is.EqualTo(17));
            Assert.That(_forecast.Reconcile(9, 12), Is.True);
            Assert.That(_forecast.ReadyAt, Is.EqualTo(12));
            Assert.That(_forecast.Reconcile(8, 100), Is.False);
            Assert.That(_forecast.Predict(9, 12, 1), Is.False);
        }

        [Test]
        public void InvalidPredictionAndCorrectionLeaveSequencesAvailable()
        {
            Assert.That(_forecast.Predict(0, 0, 0), Is.False);
            Assert.That(_forecast.Predict(2, int.MaxValue, 1), Is.False);
            Assert.That(_forecast.Predict(2, 3, 0), Is.True);
            Assert.That(_forecast.Predict(2, 4, 0), Is.False);
            Assert.That(_forecast.Reconcile(3, -1), Is.False);
            Assert.That(_forecast.ReadyAt, Is.EqualTo(3));
            Assert.That(_forecast.Reconcile(3, 1), Is.True);
        }

        [Test]
        public void RefillCapsAtDepletedAndRejectedReserveDoesNotConsumeSequence()
        {
            Assert.That(_charges.Configure(0), Is.False);
            Assert.That(_charges.Configure(2), Is.True);
            Assert.That(_charges.Configure(5), Is.False);
            Assert.That(_charges.TryReserve(1), Is.True);
            Assert.That(_charges.TryReserve(2), Is.True);
            Assert.That(_charges.TryReserve(3), Is.False);
            Assert.That(_charges.Resolve(1, true), Is.True);
            Assert.That(_charges.Refill(int.MaxValue), Is.EqualTo(1));
            Assert.That(_charges.TryReserve(3), Is.True);
            Assert.That(_charges.Resolve(1, false), Is.False);
            Assert.That(_charges.Available, Is.Zero);
        }

        [Test]
        public void OutOfOrderResultsSettleChargesWithoutRevertingNewerAuthority()
        {
            Assert.That(_charges.Configure(2), Is.True);
            Assert.That(_ability.TryPredictCast(1, 4, 0), Is.True);
            Assert.That(_ability.TryPredictCast(2, 4, 1), Is.True);
            Assert.That(_ability.RecordResult(2, true, 9), Is.True);
            Assert.That(_ability.RecordResult(1, false, 20), Is.True);
            Assert.That(_ability.RecordResult(1, false, 30), Is.False);
            Assert.That(_forecast.ReadyAt, Is.EqualTo(9));
            Assert.That(_charges.Available, Is.EqualTo(1));
            Assert.That(_ability.TryPredictCast(3, 8, 1), Is.False);
            Assert.That(_ability.TryPredictCast(3, 9, 1), Is.True);
        }
    }
}
