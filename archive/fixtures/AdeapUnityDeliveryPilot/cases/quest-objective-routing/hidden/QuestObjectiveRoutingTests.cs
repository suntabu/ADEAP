using NUnit.Framework;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class QuestObjectiveRoutingTests
    {
        [Test]
        public void UnknownOrFilledObjectiveDoesNotClaimEvent()
        {
            Assert.That(_driver.Begin(3, 2, 4), Is.True);
            Assert.That(_driver.Apply(3, 1, 0, 5), Is.False);
            Assert.That(_driver.Apply(3, 1, 1, 2), Is.True);
            Assert.That(_driver.Apply(3, 2, 1, 1), Is.False);
            Assert.That(_driver.Apply(3, 2, 2, 4), Is.True);
        }

        [Test]
        public void InvalidRestartCannotResetProgressOrLedger()
        {
            Assert.That(_driver.Begin(3, 2, 3), Is.True);
            Assert.That(_driver.Apply(3, 1, 1, 1), Is.True);
            Assert.That(_driver.Begin(4, 2, 0), Is.False);
            Assert.That(_driver.Begin(2, 3, 3), Is.False);
            Assert.That(_progress.Travel, Is.EqualTo(1));
            Assert.That(_ledger.IsNew(3, 1), Is.False);
            Assert.That(_driver.Begin(4, 1, 1), Is.True);
            Assert.That(_progress.Travel, Is.Zero);
            Assert.That(_ledger.IsNew(4, 1), Is.True);
            Assert.That(_driver.Apply(3, 2, 2, 1), Is.False);
        }

        [Test]
        public void CompletionNotificationSeesCommittedDeduplicationAndBothCounters()
        {
            Assert.That(_driver.Begin(2, 1, 1), Is.True);
            int completions = 0;
            _driver.Completed += id =>
            {
                completions++;
                Assert.That(id, Is.EqualTo(2));
                Assert.That(_progress.Travel, Is.EqualTo(1));
                Assert.That(_progress.Combat, Is.EqualTo(1));
                Assert.That(_ledger.IsNew(2, 5), Is.False);
            };
            Assert.That(_driver.Apply(2, 4, 1, 1), Is.True);
            Assert.That(_driver.Apply(2, 5, 2, 1), Is.True);
            Assert.That(_driver.Apply(2, 6, 2, 1), Is.False);
            Assert.That(completions, Is.EqualTo(1));
        }

        [Test]
        public void InvalidLedgerInputsDoNotRecordAValidEventIdInTheCurrentQuest()
        {
            Assert.That(_ledger.IsNew(0, 5), Is.False);
            Assert.That(_ledger.BeginQuest(3), Is.True);
            Assert.That(_ledger.TryRemember(2, 5), Is.False);
            Assert.That(_ledger.TryRemember(3, 0), Is.False);
            Assert.That(_ledger.TryRemember(3, 5), Is.True);
            Assert.That(_ledger.BeginQuest(3), Is.False);
            Assert.That(_ledger.IsNew(3, 5), Is.False);
        }
    }
}
