using NUnit.Framework;
using UnityEngine;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class DialogueCouncilDeliveryTests
    {
        private GameObject _owner;
        private DialogueVisitCursor _cursor;
        private DialogueChoiceBallot _ballot;
        private DialogueCouncil _council;

        [SetUp]
        public void SetUp()
        {
            _owner = new GameObject(nameof(DialogueCouncilDeliveryTests));
            _cursor = _owner.AddComponent<DialogueVisitCursor>();
            _ballot = _owner.AddComponent<DialogueChoiceBallot>();
            _council = _owner.AddComponent<DialogueCouncil>();
            _council.Cursor = _cursor;
            _council.Ballot = _ballot;
        }

        [TearDown]
        public void TearDown() => Object.DestroyImmediate(_owner);

        [Test]
        public void CursorRejectsARepeatedVisitEvenAfterReturningToNode()
        {
            Assert.That(_cursor.Begin(3, 4), Is.True);
            Assert.That(_cursor.TryMove(3, 1, 5), Is.True);
            Assert.That(_cursor.TryMove(3, 2, 4), Is.True);
            Assert.That(_cursor.TryMove(3, 1, 5), Is.False);
            Assert.That(_cursor.Visit, Is.EqualTo(3));
            Assert.That(_cursor.CurrentNode, Is.EqualTo(4));
        }

        [Test]
        public void BallotCountsEachVoterOnceAndBreaksTiesByOptionIndex()
        {
            Assert.That(_ballot.Open(2, 1, 3), Is.True);
            Assert.That(_ballot.TryVote(2, 1, 1, 2), Is.True);
            Assert.That(_ballot.TryVote(2, 1, 1, 0), Is.False);
            Assert.That(_ballot.TryVote(2, 1, 2, 1), Is.True);
            Assert.That(_ballot.TryGetWinner(2, 1, out int option), Is.True);
            Assert.That(option, Is.EqualTo(1));
            Assert.That(_ballot.TryVote(2, 1, 3, 2), Is.True);
            Assert.That(_ballot.TryGetWinner(2, 1, out option), Is.True);
            Assert.That(option, Is.EqualTo(2));
        }

        [Test]
        public void WinningChoiceAdvancesCursorAndStartsFreshBallot()
        {
            Assert.That(_council.Begin(5, 2, 3), Is.True);
            Assert.That(_ballot.TryVote(5, 1, 1, 1), Is.True);
            Assert.That(_ballot.TryVote(5, 1, 2, 1), Is.True);
            Assert.That(_ballot.TryVote(5, 1, 3, 2), Is.True);
            Assert.That(_council.CommitChoice(5, 1, 10, 2), Is.True);
            Assert.That(_cursor.CurrentNode, Is.EqualTo(11));
            Assert.That(_cursor.Visit, Is.EqualTo(2));
            Assert.That(_ballot.TryVote(5, 1, 4, 0), Is.False);
            Assert.That(_ballot.TryVote(5, 2, 1, 0), Is.True);
        }
    }
}
