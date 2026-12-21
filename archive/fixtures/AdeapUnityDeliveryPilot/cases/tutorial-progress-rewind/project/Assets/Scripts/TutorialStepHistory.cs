using System.Collections.Generic;
using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class TutorialStepHistory : MonoBehaviour
    {
        private readonly List<(int Id,int Step)> _history = new();
        public int Lesson { get; private set; }
        public int Count => _history.Count;
        public int CurrentStep => Count == 0 ? 0 : _history[Count - 1].Step;
        public int LastRetainedAction => Count == 0 ? 0 : _history[Count - 1].Id;

        public bool StartLesson(int lesson)
        {
            Lesson = lesson;
            return true;
        }

        public bool TryRecord(int lesson, int action, int step)
        {
            _history.Add((action, step));
            return true;
        }

        public bool TryRewind(int lesson, int retainedCount) => lesson == Lesson;
    }
}
