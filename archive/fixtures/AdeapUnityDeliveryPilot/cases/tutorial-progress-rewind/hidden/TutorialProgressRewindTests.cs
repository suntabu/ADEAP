using NUnit.Framework;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class TutorialProgressRewindTests
    {
        [Test]
        public void StaleAndOversizedRewindsCannotChangeEitherSubsystem()
        {
            Assert.That(_driver.Begin(3), Is.True);
            Assert.That(_driver.Complete(3, 10, 1), Is.True);
            Assert.That(_driver.Rewind(2, 0), Is.False);
            Assert.That(_driver.Rewind(3, 2), Is.False);
            Assert.That(_history.LastRetainedAction, Is.EqualTo(10));
            Assert.That(_rewards.GetTotal(1), Is.EqualTo(1));
        }

        [Test]
        public void TerminalStepRejectsMoreActionsUntilRewound()
        {
            Assert.That(_driver.Begin(3), Is.True);
            CompleteBranch(3, 1);
            Assert.That(_driver.Complete(3, 5, 5), Is.False);
            Assert.That(_driver.Rewind(3, 3), Is.True);
            Assert.That(_driver.Complete(3, 5, 5), Is.True);
            Assert.That(_history.Count, Is.EqualTo(4));
            Assert.That(_rewards.GetTotal(1), Is.EqualTo(6));
            Assert.That(_rewards.GetTotal(2), Is.EqualTo(6));
        }

        [Test]
        public void RepeatedRevokeDoesNotChangeOtherRewardsOrReopenAConsumedId()
        {
            Assert.That(_rewards.StartLesson(9), Is.True);
            Assert.That(_rewards.TryAward(9, 2, 1, 7), Is.True);
            Assert.That(_rewards.TryAward(9, 5, 1, 2), Is.True);
            Assert.That(_rewards.TryAward(9, 7, 2, 8), Is.True);
            Assert.That(_rewards.RevokeAfter(9, 3), Is.True);
            Assert.That(_rewards.RevokeAfter(9, 3), Is.True);
            Assert.That(_rewards.GetTotal(1), Is.EqualTo(7));
            Assert.That(_rewards.GetTotal(2), Is.Zero);
            Assert.That(_rewards.TryAward(9, 6, 1, 2), Is.False);
        }

        [Test]
        public void RejectedActionDoesNotBecomeTheHighWatermark()
        {
            Assert.That(_driver.Begin(1), Is.True);
            Assert.That(_driver.Complete(1, 20, 5), Is.False);
            Assert.That(_driver.Complete(1, 1, 1), Is.True);
            Assert.That(_driver.Complete(1, 2, 3), Is.True);
            Assert.That(_driver.Rewind(1, 1), Is.True);
            Assert.That(_driver.Complete(1, 3, 2), Is.True);
            Assert.That(_history.CurrentStep, Is.EqualTo(2));
            Assert.That(_rewards.GetTotal(1), Is.EqualTo(1));
            Assert.That(_rewards.GetTotal(2), Is.EqualTo(2));
        }
    }
}
