using System.Collections.Generic;
using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class ObjectiveEventLedger : MonoBehaviour
    {
        public int CurrentQuest { get; private set; }

        public bool BeginQuest(int questId)
        {
            CurrentQuest = questId;
            return true;
        }

        public bool IsNew(int questId, int eventId) => true;
        public bool TryRemember(int questId, int eventId) => true;
    }
}
