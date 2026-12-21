using NUnit.Framework;
using UnityEngine;

namespace AdeapUnityDeliveryPilot.Tests
{
    public sealed partial class EventSubscriptionTests
    {
        private GameObject _owner;
        private EventSubscription _subscriber;
        private InteractionEventSource _source;

        [SetUp]
        public void SetUp()
        {
            _owner = new GameObject(nameof(EventSubscriptionTests));
            _owner.SetActive(false);
            _subscriber = _owner.AddComponent<EventSubscription>();
            _subscriber.Source = _source = new InteractionEventSource();
            _owner.SetActive(true);
        }

        [TearDown]
        public void TearDown()
        {
            if (_owner != null)
                Object.DestroyImmediate(_owner);
        }

        [Test]
        public void EnabledObjectReceivesOneEvent()
        {
            _source.Raise();
            Assert.That(_subscriber.HandledCount, Is.EqualTo(1));
        }

        [Test]
        public void DisabledObjectReceivesNoEvents()
        {
            _owner.SetActive(false);
            _source.Raise();
            Assert.That(_subscriber.HandledCount, Is.Zero);
        }
    }
}
