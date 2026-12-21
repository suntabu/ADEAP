using NUnit.Framework;
using UnityEngine;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class TerrainChunkGenerationTests
    {
        private GameObject _owner;
        private ChunkGenerationIndex _index;
        private ChunkMeshLeaseBook _leases;
        private TerrainChunkCoordinator _driver;

        [SetUp]
        public void SetUp()
        {
            _owner = new GameObject(nameof(TerrainChunkGenerationTests));
            _index = _owner.AddComponent<ChunkGenerationIndex>();
            _leases = _owner.AddComponent<ChunkMeshLeaseBook>();
            _driver = _owner.AddComponent<TerrainChunkCoordinator>();
            _driver.Primary = _index;
            _driver.Secondary = _leases;
        }

        [TearDown]
        public void TearDown() => UnityEngine.Object.DestroyImmediate(_owner);

        private bool Publish(int generation, int mesh, int bytes)
        {
            Assert.That(_index.Request(3, generation), Is.True);
            return _driver.Stage(new BuildTicket(3, generation), mesh, bytes, out var receipt)
                && _driver.Complete(receipt);
        }

        [Test]
        public void ReceiptFromAnotherGenerationCannotPublish()
        {
            var wanted = new BuildTicket(3, 4);
            Assert.That(_index.Request(3, 4), Is.True);
            Assert.That(_index.Publish(wanted, new MeshReceipt(new BuildTicket(3, 3), 10, 40)), Is.False,
                "A staged mesh for generation 3 must not fulfill generation 4.");
            Assert.That(_index.PublishedMesh(3), Is.Zero);
        }

        [Test]
        public void ReplacementMustFitWithoutDroppingVisibleMesh()
        {
            Assert.That(Publish(1, 10, 60), Is.True);
            Assert.That(_index.Request(3, 2), Is.True);
            Assert.That(_driver.Stage(new BuildTicket(3, 2), 11, 41, out _), Is.False,
                "Keep all 60 active bytes charged until the replacement is published.");
            Assert.That(_index.PublishedMesh(3), Is.EqualTo(10));
            Assert.That(_leases.Used, Is.EqualTo(60));
        }

        [Test]
        public void IntegrationRejectsStaleCompletionAndFreesOnlyTheStagingBytes()
        {
            Assert.That(Publish(1, 10, 40), Is.True);
            Assert.That(_index.Request(3, 2), Is.True);
            Assert.That(_driver.Stage(new BuildTicket(3, 2), 11, 20, out var stale), Is.True);
            Assert.That(_index.Request(3, 3), Is.True);
            Assert.That(_driver.Complete(stale), Is.False, "Generation 2 was superseded after staging.");
            Assert.That(_index.PublishedGeneration(3), Is.EqualTo(1));
            Assert.That(_leases.Used, Is.EqualTo(40));
        }

        [Test]
        public void ActivationRequiresTheMatchingPublishedMesh()
        {
            Assert.That(_leases.TryStage(new BuildTicket(3, 2), 12, 20, out var receipt), Is.True);
            Assert.That(_leases.Activate(receipt, 2, 13), Is.False, "Do not consume the lease on a peer mismatch.");
            Assert.That(_leases.IsStaged(receipt), Is.True);
            Assert.That(_leases.Activate(receipt, 2, 12), Is.True);
        }
    }
}
