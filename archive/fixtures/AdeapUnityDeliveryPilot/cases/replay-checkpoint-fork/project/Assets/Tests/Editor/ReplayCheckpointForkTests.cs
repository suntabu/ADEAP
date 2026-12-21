using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class ReplayCheckpointForkTests
    {
        private GameObject _owner;
        private ReplayFrameStore _frames;
        private ReplayBranchCursor _branch;
        private ReplayCheckpointRouter _driver;

        [SetUp]
        public void SetUp()
        {
            _owner = new GameObject(nameof(ReplayCheckpointForkTests));
            _frames = _owner.AddComponent<ReplayFrameStore>();
            _branch = _owner.AddComponent<ReplayBranchCursor>();
            _driver = _owner.AddComponent<ReplayCheckpointRouter>();
            _driver.Primary = _frames;
            _driver.Secondary = _branch;
        }

        [TearDown]
        public void TearDown() => UnityEngine.Object.DestroyImmediate(_owner);

        [Test]
        public void FrameStoreSnapshotsReplaceAndIsolateActorState()
        {
            var actors = new Dictionary<int, int> { [1] = -2 };
            Assert.That(_frames.Write(2, actors), Is.True);
            actors[1] = 9;
            actors[4] = 7;
            Assert.That(_frames.TryRead(2, actors), Is.True);
            Assert.That(actors, Is.EqualTo(new Dictionary<int, int> { [1] = -2 }));
        }

        [Test]
        public void CursorAcceptsOnlyTheExactSequentialStepOfTheCurrentTake()
        {
            Assert.That(_branch.Begin(3, 10), Is.True);
            Assert.That(_branch.TryAdvance(3, 12), Is.False);
            Assert.That(_branch.TryAdvance(2, 11), Is.False);
            Assert.That(_branch.TryAdvance(3, 11), Is.True);
            Assert.That(_branch.TryAdvance(3, 11), Is.False);
            Assert.That(_branch.CurrentFrame, Is.EqualTo(11));
        }

        [Test]
        public void ForkRestoresCheckpointAndDiscardsOldFuture()
        {
            var live = new Dictionary<int, int> { [2] = 4 };
            Assert.That(_branch.Begin(1, 4), Is.True);
            Assert.That(_driver.RecordNext(1, 5, live), Is.True);
            live[2] = 8;
            Assert.That(_driver.RecordNext(1, 6, live), Is.True);
            Assert.That(_driver.ForkFrom(1, 2, 5, live), Is.True);
            Assert.That(live[2], Is.EqualTo(4));
            Assert.That(_frames.TryRead(6, live), Is.False);
            Assert.That(_branch.TakeId, Is.EqualTo(2));
            Assert.That(_branch.CurrentFrame, Is.EqualTo(5));
        }
    }
}
