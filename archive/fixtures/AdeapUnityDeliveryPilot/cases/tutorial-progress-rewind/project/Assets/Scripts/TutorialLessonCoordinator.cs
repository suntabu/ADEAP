using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class TutorialLessonCoordinator : MonoBehaviour
    {
        public TutorialStepHistory Primary { get; set; }
        public TutorialRewardJournal Secondary { get; set; }

        public bool Begin(int lesson) => Primary.StartLesson(lesson) && Secondary.StartLesson(lesson);

        public bool Complete(int lesson, int action, int step)
        {
            if (!Primary.TryRecord(lesson, action, step))
                return false;
            int item = step == 2 || step == 4 ? 2 : 1;
            return Secondary.TryAward(lesson, action, item, step);
        }

        public bool Rewind(int lesson, int retainedCount) =>
            Primary.TryRewind(lesson, retainedCount)
            && Secondary.RevokeAfter(lesson, Primary.LastRetainedAction);
    }
}
