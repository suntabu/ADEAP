using System;
using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    [ExecuteAlways]
    public sealed class EventSubscription : MonoBehaviour
    {
        public InteractionEventSource Source { get; set; }
        public int HandledCount { get; private set; }

        private void OnEnable()
        {
            if (Source != null)
                Source.Interacted += HandleInteraction;
        }

        private void OnDisable()
        {
        }

        private void HandleInteraction()
        {
            HandledCount++;
        }
    }

    public sealed class InteractionEventSource
    {
        public event Action Interacted;

        public void Raise() => Interacted?.Invoke();
    }
}
