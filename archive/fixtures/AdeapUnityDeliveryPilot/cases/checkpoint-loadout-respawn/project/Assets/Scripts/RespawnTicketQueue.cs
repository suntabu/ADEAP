using System.Collections.Generic;
using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class RespawnTicketQueue : MonoBehaviour
    {
        private readonly Dictionary<int, int> _slots = new();

        public bool Queue(int playerId, int ticketId, int slot, double now, double delay)
        {
            _slots[playerId] = slot;
            return true;
        }

        public bool Cancel(int playerId, int ticketId) => _slots.Remove(playerId);

        public bool TryTake(int playerId, int ticketId, double now, out int slot) =>
            _slots.TryGetValue(playerId, out slot);
    }
}
