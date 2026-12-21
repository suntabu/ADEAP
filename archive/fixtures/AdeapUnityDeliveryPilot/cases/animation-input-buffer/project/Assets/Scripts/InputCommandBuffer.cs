using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class InputCommandBuffer : MonoBehaviour
    {
        private int _command;

        public bool Offer(int commandId, double now, double lifetime)
        {
            _command = commandId;
            return true;
        }

        public bool TryPeek(double now, out int commandId)
        {
            commandId = _command;
            return _command > 0;
        }

        public bool Consume(int commandId, double now) => _command == commandId;
    }
}
