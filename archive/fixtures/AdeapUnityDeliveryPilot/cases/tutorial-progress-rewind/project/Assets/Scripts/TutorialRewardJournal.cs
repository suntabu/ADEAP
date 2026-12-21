using System.Collections.Generic;
using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class TutorialRewardJournal : MonoBehaviour
    {
        private readonly List<(int Action,int Item,int Points)> _entries = new();
        public int Lesson { get; private set; }

        public bool StartLesson(int lesson)
        {
            Lesson = lesson;
            return true;
        }
        public bool TryAward(int lesson, int action, int item, int points)
        {
            _entries.Add((action, item, points));
            return true;
        }
        public bool RevokeAfter(int lesson, int retainedAction) => true;
        public int GetTotal(int item)
        {
            int total = 0;
            foreach (var reward in _entries)
                if (reward.Item == item)
                    total += reward.Points;
            return total;
        }
    }
}
