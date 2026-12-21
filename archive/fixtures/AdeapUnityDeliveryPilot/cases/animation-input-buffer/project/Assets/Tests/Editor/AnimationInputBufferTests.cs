using NUnit.Framework;
using UnityEngine;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class AnimationInputBufferTests
    {
        private GameObject _owner;
        private AnimationCueWindow _cue;
        private InputCommandBuffer _buffer;
        private AnimationInputRouter _driver;

        [SetUp]
        public void SetUp()
        {
            _owner = new GameObject(nameof(AnimationInputBufferTests));
            _cue = _owner.AddComponent<AnimationCueWindow>();
            _buffer = _owner.AddComponent<InputCommandBuffer>();
            _driver = _owner.AddComponent<AnimationInputRouter>();
            _driver.Primary = _cue;
            _driver.Secondary = _buffer;
        }

        [TearDown]
        public void TearDown() => UnityEngine.Object.DestroyImmediate(_owner);

        [Test]
        public void CueAllowsOpeningBoundaryAndConsumesOnce()
        {
            Assert.That(_cue.Start(3, 5, 6), Is.True);
            Assert.That(_cue.TryTake(3, 4.99), Is.False);
            Assert.That(_cue.CanTake(3, 5), Is.True);
            Assert.That(_cue.TryTake(3, 5), Is.True);
            Assert.That(_cue.TryTake(3, 5.5), Is.False);
        }

        [Test]
        public void BufferExpiresAtDeadlineButOnlyAfterOffer()
        {
            Assert.That(_buffer.Offer(4, 5, 2), Is.True);
            Assert.That(_buffer.TryPeek(4.9, out int early), Is.False);
            Assert.That(early, Is.Zero);
            Assert.That(_buffer.TryPeek(6.99, out int due), Is.True);
            Assert.That(due, Is.EqualTo(4));
            Assert.That(_buffer.TryPeek(7, out int expired), Is.False);
            Assert.That(expired, Is.Zero);
        }

        [Test]
        public void CueWithValidInputFiresExactlyOnePair()
        {
            int fired = 0;
            _driver.Fired += (token, command) =>
            {
                Assert.That(token, Is.EqualTo(2));
                Assert.That(command, Is.EqualTo(3));
                fired++;
            };
            _cue.Start(2, 8, 10);
            _buffer.Offer(3, 7, 4);
            Assert.That(_driver.Notify(2, 8), Is.True);
            Assert.That(_driver.Notify(2, 8.1), Is.False);
            Assert.That(fired, Is.EqualTo(1));
        }
    }
}
