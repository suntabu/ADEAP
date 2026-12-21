using NUnit.Framework;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class AnimationInputBufferTests
    {
        [Test]
        public void EmptyBufferDoesNotConsumeCueAndOldMarkerDoesNotConsumeNewInput()
        {
            Assert.That(_cue.Start(2, 3, 8), Is.True);
            Assert.That(_driver.Notify(2, 4), Is.False);
            Assert.That(_buffer.Offer(3, 4, 2), Is.True);
            Assert.That(_driver.Notify(1, 4), Is.False);
            Assert.That(_driver.Notify(2, 4), Is.True);
        }

        [Test]
        public void ClosingBoundaryKeepsInputAvailableForNextAnimation()
        {
            Assert.That(_cue.Start(1, 2, 4), Is.True);
            Assert.That(_buffer.Offer(3, 3, 4), Is.True);
            Assert.That(_driver.Notify(1, 4), Is.False);
            Assert.That(_cue.Start(2, 4, 6), Is.True);
            Assert.That(_driver.Notify(2, 4), Is.True);
        }

        [Test]
        public void ReplacementAndConsumptionKeepTheCommandHighWater()
        {
            Assert.That(_buffer.Offer(2, 1, 6), Is.True);
            Assert.That(_buffer.Offer(3, 2, 6), Is.True);
            Assert.That(_buffer.Consume(2, 3), Is.False);
            Assert.That(_buffer.Offer(4, 2, 0), Is.False);
            Assert.That(_buffer.Consume(3, 3), Is.True);
            Assert.That(_buffer.Offer(3, 4, 3), Is.False);
            Assert.That(_buffer.TryPeek(4, out _), Is.False);
            Assert.That(_buffer.Offer(4, 4, 3), Is.True);
        }

        [Test]
        public void InvalidStartsLeaveAnAlreadyConsumedCueClosed()
        {
            Assert.That(_cue.Start(2, 1, 3), Is.True);
            Assert.That(_cue.TryTake(2, 1), Is.True);
            Assert.That(_cue.Start(3, 4, 4), Is.False);
            Assert.That(_cue.Start(2, 1, 8), Is.False);
            Assert.That(_cue.CanTake(2, 2), Is.False);
            Assert.That(_cue.Start(3, 2, 4), Is.True);
            Assert.That(_cue.TryTake(3, 2), Is.True);
        }
    }
}
