using NUnit.Framework;
using UnityEngine;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class TutorialProgressRewindTests
    {
        private GameObject _owner;
        private TutorialStepHistory _history;
        private TutorialRewardJournal _rewards;
        private TutorialLessonCoordinator _driver;

        [SetUp]
        public void SetUp()
        {
            _owner = new GameObject(nameof(TutorialProgressRewindTests));
            _history = _owner.AddComponent<TutorialStepHistory>();
            _rewards = _owner.AddComponent<TutorialRewardJournal>();
            _driver = _owner.AddComponent<TutorialLessonCoordinator>();
            _driver.Primary = _history;
            _driver.Secondary = _rewards;
        }

        [TearDown]
        public void TearDown() => UnityEngine.Object.DestroyImmediate(_owner);

        private void CompleteBranch(int lesson, int initialAction)
        {
            Assert.That(_driver.Complete(lesson, initialAction, 1), Is.True);
            Assert.That(_driver.Complete(lesson, initialAction + 1, 2), Is.True);
            Assert.That(_driver.Complete(lesson, initialAction + 2, 4), Is.True);
            Assert.That(_driver.Complete(lesson, initialAction + 3, 5), Is.True);
        }

        [Test]
        public void HistoryRejectsSkippedBranchAndCannotReuseAnUndoneAction()
        {
            Assert.That(_history.StartLesson(8), Is.True);
            Assert.That(_history.TryRecord(8, 1, 2), Is.False, "The first legal step is 1, not a branch choice.");
            Assert.That(_history.TryRecord(8, 1, 1), Is.True);
            Assert.That(_history.TryRecord(8, 3, 2), Is.True);
            Assert.That(_history.TryRewind(8, 1), Is.True);
            Assert.That(_history.TryRecord(8, 3, 3), Is.False,
                "Rewind changes the retained graph, not the accepted action watermark.");
            Assert.That(_history.TryRecord(8, 4, 3), Is.True);
        }

        [Test]
        public void RewardRevokeRestoresTotalsButRetainsReplayWatermark()
        {
            Assert.That(_rewards.StartLesson(2), Is.True);
            Assert.That(_rewards.TryAward(2, 1, 1, 5), Is.True);
            Assert.That(_rewards.TryAward(2, 4, 1, 3), Is.True);
            Assert.That(_rewards.TryAward(2, 7, 2, 4), Is.True);
            Assert.That(_rewards.RevokeAfter(2, 4), Is.True);
            Assert.That(_rewards.GetTotal(2), Is.Zero, "Only rewards strictly after the cutoff are revoked.");
            Assert.That(_rewards.GetTotal(1), Is.EqualTo(8));
            Assert.That(_rewards.TryAward(2, 7, 2, 4), Is.False);
            Assert.That(_rewards.TryAward(2, 8, 2, 2), Is.True);
        }

        [Test]
        public void RewindAndAlternateBranchReplaceUncommittedRewards()
        {
            Assert.That(_driver.Begin(1), Is.True);
            CompleteBranch(1, 1);
            Assert.That(_driver.Rewind(1, 1), Is.True);
            Assert.That(_driver.Complete(1, 3, 3), Is.False);
            Assert.That(_driver.Complete(1, 5, 3), Is.True);
            Assert.That(_driver.Complete(1, 6, 4), Is.True);
            Assert.That(_driver.Complete(1, 7, 5), Is.True);
            Assert.That(_history.Count, Is.EqualTo(4), "Old branch entries must not survive the integrated rewind.");
            Assert.That(_rewards.GetTotal(1), Is.EqualTo(9));
            Assert.That(_rewards.GetTotal(2), Is.EqualTo(4));
        }

        [Test]
        public void ASecondRewindAndRestartKeepIndependentWatermarks()
        {
            Assert.That(_driver.Begin(4), Is.True);
            CompleteBranch(4, 10);
            Assert.That(_driver.Rewind(4, 2), Is.True);
            Assert.That(_driver.Complete(4, 14, 4), Is.True);
            Assert.That(_driver.Rewind(4, 0), Is.True);
            Assert.That(_history.CurrentStep, Is.Zero);
            Assert.That(_rewards.GetTotal(1), Is.Zero, "Discarding all history must remove all associated rewards.");
            Assert.That(_driver.Complete(4, 14, 1), Is.False);
            Assert.That(_driver.Complete(4, 15, 1), Is.True);
            Assert.That(_driver.Begin(5), Is.True);
            Assert.That(_driver.Complete(5, 1, 1), Is.True);
            Assert.That(_rewards.GetTotal(1), Is.EqualTo(1));
        }
    }
}
