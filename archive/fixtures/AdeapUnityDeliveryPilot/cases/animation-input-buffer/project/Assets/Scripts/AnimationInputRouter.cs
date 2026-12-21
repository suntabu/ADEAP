using System;
using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class AnimationInputRouter : MonoBehaviour
    {
        public AnimationCueWindow Primary { get; set; }
        public InputCommandBuffer Secondary { get; set; }
        public event Action<int, int> Fired;

        public bool Notify(int token, double now)
        {
            if (!Primary.CanTake(token, now) || !Secondary.TryPeek(now, out int commandId))
                return false;
            if (!Secondary.Consume(commandId, now) || !Primary.TryTake(token, now))
                return false;
            Fired?.Invoke(token, commandId);
            return true;
        }
    }
}
