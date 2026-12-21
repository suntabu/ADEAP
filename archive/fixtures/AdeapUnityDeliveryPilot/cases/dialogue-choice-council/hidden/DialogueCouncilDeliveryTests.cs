using NUnit.Framework;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class DialogueCouncilDeliveryTests
    {
        [Test]
        public void CursorRejectsInvalidBeginsAndRemembersNewSession()
        {
            Assert.That(_cursor.TryMove(0, 0, 2), Is.False);
            Assert.That(_cursor.Begin(4, 6), Is.True);
            Assert.That(_cursor.Begin(6, 0), Is.False);
            Assert.That(_cursor.TryMove(4, 1, 6), Is.False);
            Assert.That(_cursor.Begin(5, 7), Is.True);
            Assert.That(_cursor.Begin(4, 8), Is.False);
            Assert.That(_cursor.TryMove(4, 1, 8), Is.False);
            Assert.That(_cursor.TryMove(5, 1, 0), Is.False);
            Assert.That(_cursor.SessionId, Is.EqualTo(5));
            Assert.That(_cursor.CurrentNode, Is.EqualTo(7));
            Assert.That(_cursor.Visit, Is.EqualTo(1));
        }

        [Test]
        public void InvalidVoteDoesNotConsumeVoterAndOlderBallotCannotEraseVotes()
        {
            Assert.That(_ballot.Open(5, 2, 2), Is.True);
            Assert.That(_ballot.TryVote(5, 2, 1, 2), Is.False);
            Assert.That(_ballot.TryVote(5, 2, 1, 1), Is.True);
            Assert.That(_ballot.Open(4, 9, 4), Is.False);
            Assert.That(_ballot.Open(5, 2, 3), Is.False);
            Assert.That(_ballot.Open(6, 1, 0), Is.False);
            Assert.That(_ballot.TryGetWinner(5, 2, out int option), Is.True);
            Assert.That(option, Is.EqualTo(1));
            Assert.That(_ballot.Open(6, 1, 2), Is.True);
            Assert.That(_ballot.TryGetWinner(6, 1, out int empty), Is.False);
            Assert.That(empty, Is.EqualTo(-1));
        }

        [Test]
        public void RejectedBranchKeepsTheBallotAvailableForRetry()
        {
            Assert.That(_council.Begin(1, 8, 2), Is.True);
            Assert.That(_council.CommitChoice(1, 1, 20, 2), Is.False);
            Assert.That(_ballot.TryVote(1, 1, 1, 1), Is.True);
            Assert.That(_council.CommitChoice(1, 1, 7, 2), Is.False);
            Assert.That(_cursor.Visit, Is.EqualTo(1));
            Assert.That(_council.CommitChoice(1, 1, 9, 2), Is.True);
            Assert.That(_cursor.CurrentNode, Is.EqualTo(10));
            Assert.That(_ballot.TryGetWinner(1, 1, out int stale), Is.False);
            Assert.That(stale, Is.EqualTo(-1));
        }

        [Test]
        public void NewSessionAndSubsequentBranchRejectPriorVotes()
        {
            Assert.That(_council.Begin(7, 9, 2), Is.True);
            Assert.That(_ballot.TryVote(7, 1, 3, 1), Is.True);
            Assert.That(_council.Begin(8, 4, 2), Is.True);
            Assert.That(_council.CommitChoice(7, 1, 30, 2), Is.False);
            Assert.That(_council.CommitChoice(8, 1, 30, 2), Is.False);
            Assert.That(_ballot.TryVote(8, 1, 3, 0), Is.True);
            Assert.That(_council.CommitChoice(8, 1, 30, 1), Is.True);
            Assert.That(_ballot.TryVote(8, 2, 3, 1), Is.False);
            Assert.That(_ballot.TryVote(8, 2, 3, 0), Is.True);
            Assert.That(_council.CommitChoice(8, 2, 4, 1), Is.True);
            Assert.That(_cursor.CurrentNode, Is.EqualTo(4));
            Assert.That(_cursor.Visit, Is.EqualTo(3));
        }
    }
}
