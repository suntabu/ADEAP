using NUnit.Framework;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class RoundHandoffTests
    {
        [Test]
        public void DuplicateEventCannotScoreForAnotherPlayerAndInvalidPointsDoNotConsumeIt()
        {
            _handoff.BeginRound(9, 2, 8);

            Assert.That(_handoff.TryScore(9, 5, 11, 0, 3), Is.False);
            Assert.That(_handoff.TryScore(9, 5, 11, 3, 3), Is.True);
            Assert.That(_handoff.TryScore(9, 5, 12, 4, 3), Is.False);
            Assert.That(_scores.Get(11), Is.EqualTo(3));
            Assert.That(_scores.Get(12), Is.Zero);
        }

        [Test]
        public void SuccessorGetsFreshLedgerAndOnlyItsOwnActionsCanMutateIt()
        {
            _handoff.BeginRound(1, 1, 2);
            Assert.That(_handoff.TryScore(1, 5, 12, 7, 2), Is.True);
            Assert.That(_handoff.BeginRound(3, 2, 5), Is.True);
            Assert.That(_scores.Get(12), Is.Zero);
            Assert.That(_clock.Deadline, Is.EqualTo(7));

            Assert.That(_handoff.Tick(1, 8), Is.False);
            Assert.That(_handoff.TryScore(1, 77, 12, 10, 4), Is.False);
            Assert.That(_handoff.IsOpen, Is.True);
            Assert.That(_handoff.TryScore(3, 5, 12, 3, 4), Is.True);
            Assert.That(_scores.Get(12), Is.EqualTo(3));
        }

        [Test]
        public void RejectingDuplicateOlderAndNonpositiveRoundIdsDoesNotResetState()
        {
            Assert.That(_handoff.BeginRound(0, 0, 4), Is.False);
            _handoff.BeginRound(4, 1, 6);
            Assert.That(_handoff.TryScore(4, 8, 9, 2, 2), Is.True);

            Assert.That(_handoff.BeginRound(4, 2, 99), Is.False);
            Assert.That(_handoff.BeginRound(2, 2, 99), Is.False);
            Assert.That(_handoff.CurrentRoundId, Is.EqualTo(4));
            Assert.That(_clock.Deadline, Is.EqualTo(7));
            Assert.That(_scores.Get(9), Is.EqualTo(2));
            Assert.That(_handoff.TryScore(4, 8, 9, 2, 3), Is.False);
        }

        [Test]
        public void ScoreAtDeadlineDoesNotMutateLedgerOrConsumeExplicitClosure()
        {
            Assert.That(_handoff.BeginRound(1, 2, 0), Is.True);
            Assert.That(_handoff.TryScore(1, 3, 5, 10, 2), Is.False);
            Assert.That(_scores.Get(5), Is.Zero);
            Assert.That(_handoff.IsOpen, Is.True);
            Assert.That(_handoff.Tick(1, 2), Is.True);
        }
    }
}
