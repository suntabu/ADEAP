using NUnit.Framework;
using UnityEngine;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class EventSubscriptionTests
    {
        [Test]
        public void RepeatedEnableDisableDoesNotAddHandlers()
        {
            for (int index = 0; index < 4; index++)
            {
                _source.Raise();
                _owner.SetActive(false);
                _source.Raise();
                _owner.SetActive(true);
            }

            Assert.That(_subscriber.HandledCount, Is.EqualTo(4));
        }

        [Test]
        public void ReplacingSourceMovesSubscription()
        {
            var replacement = new InteractionEventSource();
            _subscriber.Source = replacement;
            _subscriber.Source = replacement;
            _source.Raise();
            replacement.Raise();
            replacement.Raise();
            Assert.That(_subscriber.HandledCount, Is.EqualTo(2));
        }

        [Test]
        public void ClearingSourceAndDestroyingObjectReleaseHandlers()
        {
            _subscriber.Source = null;
            _source.Raise();
            Assert.That(_subscriber.HandledCount, Is.Zero);
            _subscriber.Source = _source;
            _source.Raise();
            Assert.That(_subscriber.HandledCount, Is.EqualTo(1));

            Object.DestroyImmediate(_owner);
            _source.Raise();
            Assert.That(_subscriber.HandledCount, Is.EqualTo(1));
        }
    }
}
