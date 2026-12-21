using System;
using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class QuestObjectiveRouter : MonoBehaviour
    {
        public ObjectiveProgress Primary { get; set; }
        public ObjectiveEventLedger Secondary { get; set; }
        public event Action<int> Completed;

        public bool Begin(int questId, int travelTarget, int combatTarget) =>
            Primary.BeginQuest(questId, travelTarget, combatTarget) && Secondary.BeginQuest(questId);

        public bool Apply(int questId, int eventId, int objectiveId, int amount)
        {
            if (!Secondary.IsNew(questId, eventId) || !Primary.TryAdd(questId, objectiveId, amount, out bool completedNow))
                return false;
            if (!Secondary.TryRemember(questId, eventId))
                return false;
            if (completedNow)
                Completed?.Invoke(questId);
            return true;
        }
    }
}
