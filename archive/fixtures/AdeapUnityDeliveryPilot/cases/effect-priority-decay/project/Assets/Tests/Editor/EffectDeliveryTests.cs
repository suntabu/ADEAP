using NUnit.Framework;
using UnityEngine;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class EffectDeliveryTests
    {
        private GameObject _owner;
        private DisplayEffectLifetime _lifetime;
        private DisplayEffectPriority _priority;
        private ActiveEffectDisplay _display;

        [SetUp]
        public void SetUp()
        {
            _owner = new GameObject(nameof(EffectDeliveryTests));
            _lifetime = _owner.AddComponent<DisplayEffectLifetime>();
            _priority = _owner.AddComponent<DisplayEffectPriority>();
            _display = _owner.AddComponent<ActiveEffectDisplay>();
            _display.Lifetime = _lifetime;
            _display.Priority = _priority;
        }

        [TearDown]
        public void TearDown() => Object.DestroyImmediate(_owner);

        [Test]
        public void LifetimeIncludesStartAndExcludesExpiry()
        {
            Assert.That(_lifetime.TryApply(7, 10, 2), Is.True);
            Assert.That(_lifetime.IsActive(7, 9.99), Is.False);
            Assert.That(_lifetime.IsActive(7, 10), Is.True);
            Assert.That(_lifetime.IsActive(7, 12), Is.False);
        }

        [Test]
        public void PriorityChoosesHighestAndBreaksTiesById()
        {
            Assert.That(_priority.TrySelect(9, 1, 4, 2, out int winner), Is.True);
            Assert.That(winner, Is.EqualTo(4));
            Assert.That(_priority.TrySelect(3, 2, 4, 2, out winner), Is.True);
            Assert.That(winner, Is.EqualTo(3));
        }

        [Test]
        public void DisplayFallsBackWhenHigherPriorityEffectExpires()
        {
            Assert.That(_lifetime.TryApply(3, 1, 2), Is.True);
            Assert.That(_lifetime.TryApply(8, 1, 6), Is.True);
            Assert.That(_display.TryDisplay(3, 6, 8, 1, 2, out int shown), Is.True);
            Assert.That(shown, Is.EqualTo(3));
            Assert.That(_display.TryDisplay(3, 6, 8, 1, 3, out shown), Is.True);
            Assert.That(shown, Is.EqualTo(8));
        }
    }
}
