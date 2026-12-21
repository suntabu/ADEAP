using System.Collections.Generic;
using NUnit.Framework;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class ReplayCheckpointForkTests
    {
        [Test]
        public void InvalidFrameWriteIsAtomicAndReadMissIsInert()
        {
            var actors = new Dictionary<int, int> { [1] = 4 };
            Assert.That(_frames.Write(0, actors), Is.True);
            Assert.That(_frames.Write(0, new Dictionary<int, int> { [1] = 2, [0] = 3 }), Is.False);
            Assert.That(_frames.Write(-1, actors), Is.False);
            actors[1] = 9;
            Assert.That(_frames.TryRead(99, actors), Is.False);
            Assert.That(actors[1], Is.EqualTo(9));
            Assert.That(_frames.TryRead(0, actors), Is.True);
            Assert.That(actors[1], Is.EqualTo(4));
        }

        [Test]
        public void InvalidForkDoesNotAdvanceTakeOrMutateLiveActors()
        {
            var actors = new Dictionary<int, int> { [1] = 2 };
            Assert.That(_branch.Begin(5, 2), Is.True);
            Assert.That(_frames.Write(4, new Dictionary<int, int> { [1] = 7 }), Is.True);
            Assert.That(_driver.ForkFrom(5, 6, 4, actors), Is.False);
            Assert.That(_driver.ForkFrom(5, 6, 1, actors), Is.False);
            Assert.That(_branch.TakeId, Is.EqualTo(5));
            Assert.That(_branch.CurrentFrame, Is.EqualTo(2));
            Assert.That(actors[1], Is.EqualTo(2));
        }

        [Test]
        public void StaleTakeCannotOverwriteTheNewFuture()
        {
            var actors = new Dictionary<int, int> { [1] = 1 };
            Assert.That(_branch.Begin(1, 0), Is.True);
            Assert.That(_frames.Write(0, actors), Is.True);
            actors[1] = 3;
            Assert.That(_driver.RecordNext(1, 1, actors), Is.True);
            Assert.That(_driver.ForkFrom(1, 2, 0, actors), Is.True);
            actors[1] = 5;
            Assert.That(_driver.RecordNext(1, 1, actors), Is.False);
            Assert.That(_driver.RecordNext(2, 1, actors), Is.True);
            Assert.That(_frames.TryRead(1, actors), Is.True);
            Assert.That(actors[1], Is.EqualTo(5));
        }

        [Test]
        public void DiscardRetainsExactBoundaryAndRestoringEmptyRemovesActors()
        {
            var live = new Dictionary<int, int> { [1] = 9 };
            Assert.That(_frames.Write(3, new Dictionary<int, int>()), Is.True);
            Assert.That(_frames.Write(4, live), Is.True);
            _frames.DiscardAfter(3);
            Assert.That(_frames.TryRead(4, live), Is.False);
            Assert.That(_frames.TryRead(3, live), Is.True);
            Assert.That(live, Is.Empty);
        }
    }
}
