using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class AnimationCueWindow : MonoBehaviour
    {
        public int CurrentToken { get; private set; }

        public bool Start(int token, double opensAt, double closesAt)
        {
            CurrentToken = token;
            return true;
        }

        public bool CanTake(int token, double now) => token == CurrentToken;
        public bool TryTake(int token, double now) => CanTake(token, now);
    }
}
