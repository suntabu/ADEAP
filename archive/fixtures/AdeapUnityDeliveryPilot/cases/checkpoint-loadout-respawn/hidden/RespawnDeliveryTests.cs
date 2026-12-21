using System.Collections.Generic;
using NUnit.Framework;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class RespawnDeliveryTests
    {
        [Test]
        public void InvalidReplacementLeavesSnapshotAndEmptySnapshotClearsDestination()
        {
            var current = new Dictionary<int, int> { [9] = 3 };
            Assert.That(_checkpoints.Save(1, current), Is.True);
            Assert.That(_checkpoints.Save(1, new Dictionary<int, int> { [2] = 3, [5] = 0 }), Is.False);
            Assert.That(_checkpoints.Save(0, current), Is.False);
            current[9] = 10;
            Assert.That(_checkpoints.TryRestore(99, current), Is.False);
            Assert.That(current[9], Is.EqualTo(10));
            Assert.That(_checkpoints.TryRestore(1, current), Is.True);
            Assert.That(current[9], Is.EqualTo(3));
            Assert.That(_checkpoints.Save(1, new Dictionary<int, int>()), Is.True);
            Assert.That(_checkpoints.TryRestore(1, current), Is.True);
            Assert.That(current, Is.Empty);
        }

        [Test]
        public void RestoredDictionaryEditsCannotOverwriteSavedSlot()
        {
            var shared = new Dictionary<int, int> { [9] = 3 };
            Assert.That(_checkpoints.Save(1, shared), Is.True);
            shared[9] = 5;
            Assert.That(_checkpoints.Save(2, shared), Is.True);
            Assert.That(_checkpoints.TryRestore(1, shared), Is.True);
            shared[9] = 100;
            Assert.That(_checkpoints.TryRestore(2, shared), Is.True);
            Assert.That(shared[9], Is.EqualTo(5));
            Assert.That(_checkpoints.TryRestore(1, shared), Is.True);
            Assert.That(shared[9], Is.EqualTo(3));
        }

        [Test]
        public void ReplacingAndCancellingKeepPerPlayerTicketHighWater()
        {
            Assert.That(_tickets.Queue(1, 2, 1, 4, 1), Is.True);
            Assert.That(_tickets.Queue(2, 1, 1, 4, 0), Is.True);
            Assert.That(_tickets.Queue(1, 3, 2, 4, 0), Is.True);
            Assert.That(_tickets.Cancel(1, 2), Is.False);
            Assert.That(_tickets.Cancel(1, 3), Is.True);
            Assert.That(_tickets.Queue(1, 3, 1, 4, 0), Is.False);
            Assert.That(_tickets.TryTake(2, 1, 4, out int due), Is.True);
            Assert.That(due, Is.EqualTo(1));
            Assert.That(_tickets.Queue(2, 1, 4, 4, 0), Is.False);
            Assert.That(_tickets.Queue(1, 4, 3, 4, 0), Is.True);
            Assert.That(_tickets.TryTake(1, 4, 4, out int next), Is.True);
            Assert.That(next, Is.EqualTo(3));
        }

        [Test]
        public void ReplacementAndOtherPlayerKeepSeparateRespawnLoadouts()
        {
            var first = new Dictionary<int, int> { [1] = 8 };
            var second = new Dictionary<int, int> { [4] = 8 };
            Assert.That(_checkpoints.Save(1, first), Is.True);
            Assert.That(_checkpoints.Save(2, second), Is.True);
            Assert.That(_tickets.Queue(5, 9, 1, 1, 1), Is.True);
            Assert.That(_tickets.Queue(5, 10, 2, 1, 2), Is.True);
            Assert.That(_tickets.Queue(6, 9, 1, 1, 1), Is.True);
            first.Clear();
            second.Clear();
            Assert.That(_session.TryRespawn(5, 9, 3, first), Is.False);
            Assert.That(first, Is.Empty);
            Assert.That(_session.TryRespawn(6, 9, 2, second), Is.True);
            Assert.That(second, Is.EqualTo(new Dictionary<int, int> { [1] = 8 }));
            Assert.That(_session.TryRespawn(5, 10, 3, first), Is.True);
            Assert.That(first, Is.EqualTo(new Dictionary<int, int> { [4] = 8 }));
        }
    }
}
