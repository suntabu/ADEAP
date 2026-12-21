using NUnit.Framework;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class InteractionCooldownTests
    {
        [Test]
        public void EverySuccessfulInteractionStartsANewCooldown()
        {
            _cooldown.CooldownSeconds = 2.5f;
            Assert.That(_cooldown.TryInteract(10), Is.True);
            Assert.That(_cooldown.TryInteract(12.5), Is.True);
            Assert.That(_cooldown.TryInteract(14.99), Is.False);
            Assert.That(_cooldown.TryInteract(15), Is.True);
            Assert.That(_cooldown.TryInteract(15.1), Is.False);
        }

        [Test]
        public void RejectedInteractionsDoNotMoveDeadline()
        {
            _cooldown.CooldownSeconds = 3.75f;
            Assert.That(_cooldown.TryInteract(-5), Is.True);
            _cooldown.CooldownSeconds = 1.25f;
            Assert.That(_cooldown.TryInteract(-3.75), Is.False);
            Assert.That(_cooldown.TryInteract(-1.26), Is.False);
            Assert.That(_cooldown.TryInteract(-1.25), Is.True);
            Assert.That(_cooldown.TryInteract(-0.01), Is.False);
            Assert.That(_cooldown.TryInteract(0), Is.True);
        }

        [Test]
        public void ZeroCooldownAllowsRepeatedTimestamp()
        {
            _cooldown.CooldownSeconds = 0;
            Assert.That(_cooldown.TryInteract(0), Is.True);
            Assert.That(_cooldown.TryInteract(0), Is.True);
            Assert.That(_cooldown.TryInteract(0), Is.True);
        }
    }
}
