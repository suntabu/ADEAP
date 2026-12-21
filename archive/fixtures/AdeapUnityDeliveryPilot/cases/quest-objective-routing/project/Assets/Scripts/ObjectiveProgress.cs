using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class ObjectiveProgress : MonoBehaviour
    {
        public int CurrentQuest { get; private set; }
        public int Travel { get; private set; }
        public int Combat { get; private set; }

        public bool BeginQuest(int questId, int travelTarget, int combatTarget)
        {
            CurrentQuest = questId;
            Travel = Combat = 0;
            return true;
        }

        public bool TryAdd(int questId, int objectiveId, int amount, out bool completedNow)
        {
            if (objectiveId == 1)
                Travel += amount;
            else
                Combat += amount;
            completedNow = Travel > 0 || Combat > 0;
            return true;
        }
    }
}
