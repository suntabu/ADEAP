using NUnit.Framework;
using UnityEngine;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class AbilityPredictionDeliveryTests
    {
        private GameObject _owner;
        private AbilityCooldownForecast _forecast;
        private AbilityChargePool _charges;
        private AbilityPredictionPipeline _ability;

        [SetUp]
        public void SetUp()
        {
            _owner = new GameObject(nameof(AbilityPredictionDeliveryTests));
            _forecast = _owner.AddComponent<AbilityCooldownForecast>();
            _charges = _owner.AddComponent<AbilityChargePool>();
            _ability = _owner.AddComponent<AbilityPredictionPipeline>();
            _ability.Forecast = _forecast;
            _ability.Charges = _charges;
        }

        [TearDown]
        public void TearDown() => Object.DestroyImmediate(_owner);

        [Test]
        public void CorrectionDiscardsResolvedPrediction()
        {
            Assert.That(_forecast.Predict(6, 10, 8), Is.True);
            Assert.That(_forecast.ReadyAt, Is.EqualTo(18));
            Assert.That(_forecast.Reconcile(6, 13), Is.True);
            Assert.That(_forecast.ReadyAt, Is.EqualTo(13));
        }

        [Test]
        public void PendingChargesCannotBeRefilledOrResolvedTwice()
        {
            Assert.That(_charges.Configure(1), Is.True);
            Assert.That(_charges.TryReserve(2), Is.True);
            Assert.That(_charges.Available, Is.Zero);
            Assert.That(_charges.Refill(3), Is.Zero);
            Assert.That(_charges.Resolve(2, false), Is.True);
            Assert.That(_charges.Resolve(2, true), Is.False);
            Assert.That(_charges.TryReserve(2), Is.False);
            Assert.That(_charges.Available, Is.EqualTo(1));
        }

        [Test]
        public void DeniedCastRestoresChargeAndAuthoritativeReadiness()
        {
            Assert.That(_charges.Configure(1), Is.True);
            Assert.That(_ability.TryPredictCast(1, 5, 10), Is.True);
            Assert.That(_ability.TryPredictCast(2, 7, 10), Is.False);
            Assert.That(_ability.RecordResult(1, false, 7), Is.True);
            Assert.That(_ability.TryPredictCast(2, 7, 10), Is.True);
            Assert.That(_ability.RecordResult(2, true, 17), Is.True);
            Assert.That(_ability.TryPredictCast(3, 17, 10), Is.False);
        }
    }
}
