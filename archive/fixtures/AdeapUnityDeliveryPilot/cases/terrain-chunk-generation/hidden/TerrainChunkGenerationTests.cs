using NUnit.Framework;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class TerrainChunkGenerationTests
    {
        [Test]
        public void MeshIdIsUniqueAcrossChunksAndPublishedOldIdBecomesReusable()
        {
            Assert.That(Publish(1, 10, 30), Is.True);
            Assert.That(_leases.TryStage(new BuildTicket(4, 1), 10, 1, out _), Is.False);
            Assert.That(Publish(2, 11, 35), Is.True);
            Assert.That(_leases.Used, Is.EqualTo(35));
            Assert.That(_leases.TryStage(new BuildTicket(4, 1), 10, 10, out _), Is.True);
            Assert.That(_leases.Used, Is.EqualTo(45));
        }

        [Test]
        public void ForgedStageBytesCannotPublishOrCancelOriginalReceipt()
        {
            Assert.That(_index.Request(3, 1), Is.True);
            Assert.That(_driver.Stage(new BuildTicket(3, 1), 10, 40, out var receipt), Is.True);
            var counterfeit = new MeshReceipt(receipt.Ticket, 10, 39);
            Assert.That(_driver.Complete(counterfeit), Is.False);
            Assert.That(_leases.Cancel(counterfeit), Is.False);
            Assert.That(_index.PublishedMesh(3), Is.Zero);
            Assert.That(_driver.Complete(receipt), Is.True);
            Assert.That(_leases.Used, Is.EqualTo(40));
        }

        [Test]
        public void CompletedGenerationIsConsumedAndAnotherChunkCanUseTheExactRemainingBudget()
        {
            Assert.That(Publish(1, 10, 60), Is.True);
            Assert.That(_index.IsPending(new BuildTicket(3, 1)), Is.False);
            Assert.That(_index.Request(3, 1), Is.False);
            Assert.That(_index.Request(9, 1), Is.True);
            Assert.That(_driver.Stage(new BuildTicket(9, 1), 11, 40, out var receipt), Is.True);
            Assert.That(_driver.Complete(receipt), Is.True);
            Assert.That(_leases.Used, Is.EqualTo(100));
        }

        [Test]
        public void StageRejectsWrongChunkAndCannotReplaceAnOutstandingLease()
        {
            Assert.That(_index.Request(3, 4), Is.True);
            Assert.That(_driver.Stage(new BuildTicket(9, 4), 1, 20, out _), Is.False);
            Assert.That(_driver.Stage(new BuildTicket(3, 4), 2, 20, out var held), Is.True);
            Assert.That(_driver.Stage(new BuildTicket(3, 4), 3, 20, out _), Is.False);
            Assert.That(_leases.Cancel(held), Is.True);
            Assert.That(_leases.Used, Is.Zero);
        }
    }
}
