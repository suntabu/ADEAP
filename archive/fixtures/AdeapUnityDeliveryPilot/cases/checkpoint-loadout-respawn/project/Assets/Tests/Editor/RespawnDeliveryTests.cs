using System.Collections.Generic;
using UnityEngine;
using NUnit.Framework;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class RespawnDeliveryTests
    {
        private GameObject _owner;
        private LoadoutCheckpoint _checkpoints;
        private RespawnTicketQueue _tickets;
        private RespawnSession _session;

        [SetUp]
        public void SetUp()
        {
            _owner = new GameObject(nameof(RespawnDeliveryTests));
            _checkpoints = _owner.AddComponent<LoadoutCheckpoint>();
            _tickets = _owner.AddComponent<RespawnTicketQueue>();
            _session = _owner.AddComponent<RespawnSession>();
            _session.Checkpoints = _checkpoints;
            _session.Tickets = _tickets;
        }

        [TearDown]
        public void TearDown() => Object.DestroyImmediate(_owner);

        [Test]
        public void RestoreUsesSavedCopyAndReplacesDestination()
        {
            var live = new Dictionary<int, int> { [9] = 2 };
            Assert.That(_checkpoints.Save(1, live), Is.True);
            live[9] = 9;
            live[7] = 3;
            Assert.That(_checkpoints.TryRestore(1, live), Is.True);
            Assert.That(live, Is.EqualTo(new Dictionary<int, int> { [9] = 2 }));
        }

        [Test]
        public void TicketWaitsUntilDeadlineAndCanBeTakenOnce()
        {
            Assert.That(_tickets.Queue(2, 8, 3, 5, 2), Is.True);
            Assert.That(_tickets.TryTake(2, 8, 6.99, out int early), Is.False);
            Assert.That(early, Is.Zero);
            Assert.That(_tickets.TryTake(2, 8, 7, out int due), Is.True);
            Assert.That(due, Is.EqualTo(3));
            Assert.That(_tickets.TryTake(2, 8, 7, out _), Is.False);
        }

        [Test]
        public void RespawnRestoresOnlyOnAcceptedTicket()
        {
            var current = new Dictionary<int, int> { [9] = 1, [8] = 1 };
            Assert.That(_checkpoints.Save(4, new Dictionary<int, int> { [9] = 3 }), Is.True);
            Assert.That(_tickets.Queue(2, 5, 4, 3, 2), Is.True);
            Assert.That(_session.TryRespawn(2, 4, 5, current), Is.False);
            Assert.That(current.Count, Is.EqualTo(2));
            Assert.That(_session.TryRespawn(2, 5, 5, current), Is.True);
            Assert.That(current, Is.EqualTo(new Dictionary<int, int> { [9] = 3 }));
        }
    }
}
