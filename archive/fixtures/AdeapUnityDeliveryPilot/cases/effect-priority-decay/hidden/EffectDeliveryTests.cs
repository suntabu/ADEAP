using NUnit.Framework;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class EffectDeliveryTests
    {
        [Test]
        public void ReplacementWindowIsIndependentAndRejectsStaleUpdates()
        {
            Assert.That(_lifetime.TryApply(1, 2, 20), Is.True);
            Assert.That(_lifetime.TryApply(2, 2, 20), Is.True);
            Assert.That(_lifetime.TryApply(1, 5, 1), Is.True);
            Assert.That(_lifetime.TryApply(1, 4, 9), Is.False);
            Assert.That(_lifetime.TryApply(1, 6, 0), Is.False);
            Assert.That(_lifetime.IsActive(1, 4), Is.False);
            Assert.That(_lifetime.IsActive(1, 5), Is.True);
            Assert.That(_lifetime.IsActive(1, 6), Is.False);
            Assert.That(_lifetime.IsActive(2, 6), Is.True);
        }

        [Test]
        public void PriorityIgnoresInvalidCandidatesInEitherPosition()
        {
            Assert.That(_priority.TrySelect(2, -1, 0, 90, out int result), Is.False);
            Assert.That(result, Is.Zero);
            Assert.That(_priority.TrySelect(4, 0, -6, 90, out result), Is.True);
            Assert.That(result, Is.EqualTo(4));
            Assert.That(_priority.TrySelect(0, 99, 9, 0, out result), Is.True);
            Assert.That(result, Is.EqualTo(9));
        }

        [Test]
        public void DisplayRejectsInactiveAndInvalidCandidatesTogether()
        {
            Assert.That(_lifetime.TryApply(2, 1, 2), Is.True);
            Assert.That(_lifetime.TryApply(5, 1, 10), Is.True);
            Assert.That(_lifetime.TryApply(0, 1, 2), Is.False);
            Assert.That(_lifetime.TryApply(9, -1, 2), Is.False);
            Assert.That(_display.TryDisplay(2, 99, 5, -1, 3, out int selected), Is.False);
            Assert.That(selected, Is.Zero);
            Assert.That(_display.TryDisplay(2, 99, 5, 2, 3, out selected), Is.True);
            Assert.That(selected, Is.EqualTo(5));
        }

        [Test]
        public void RefreshingAnExpiredEffectRestoresItsPriority()
        {
            Assert.That(_lifetime.TryApply(4, 0, 1), Is.True);
            Assert.That(_lifetime.TryApply(2, 0, 8), Is.True);
            Assert.That(_display.TryDisplay(4, 10, 2, 0, 1, out int selected), Is.True);
            Assert.That(selected, Is.EqualTo(2));
            Assert.That(_lifetime.TryApply(4, 3, 2), Is.True);
            Assert.That(_display.TryDisplay(4, 10, 2, 0, 3, out selected), Is.True);
            Assert.That(selected, Is.EqualTo(4));
            Assert.That(_display.TryDisplay(4, 0, 2, 0, 3, out selected), Is.True);
            Assert.That(selected, Is.EqualTo(2));
        }
    }
}
