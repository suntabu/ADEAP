using NUnit.Framework;
using UnityEngine;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class InteractionCooldownTests
    {
        private GameObject _owner;
        private InteractionCooldown _cooldown;

        [SetUp]
        public void SetUp()
        {
            _owner = new GameObject(nameof(InteractionCooldownTests));
            _cooldown = _owner.AddComponent<InteractionCooldown>();
        }

        [TearDown]
        public void TearDown() => Object.DestroyImmediate(_owner);

        [Test]
        public void FirstInteractionAcceptedAndImmediateRepeatIgnored()
        {
            _cooldown.CooldownSeconds = 2f;
            Assert.That(_cooldown.TryInteract(10), Is.True);
            Assert.That(_cooldown.TryInteract(10), Is.False);
        }

        [Test]
        public void ExactFirstDeadlineIsAccepted()
        {
            _cooldown.CooldownSeconds = 2.5f;
            Assert.That(_cooldown.TryInteract(10), Is.True);
            Assert.That(_cooldown.TryInteract(12.49), Is.False);
            Assert.That(_cooldown.TryInteract(12.5), Is.True);
        }
    }
}
