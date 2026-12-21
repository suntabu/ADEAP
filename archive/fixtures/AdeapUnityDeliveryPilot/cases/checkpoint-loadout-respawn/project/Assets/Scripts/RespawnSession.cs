using System.Collections.Generic;
using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class RespawnSession : MonoBehaviour
    {
        public LoadoutCheckpoint Checkpoints { get; set; }
        public RespawnTicketQueue Tickets { get; set; }

        public bool TryRespawn(int playerId, int ticketId, double now, IDictionary<int, int> liveLoadout) =>
            Tickets.TryTake(playerId, ticketId, now, out int slot) && Checkpoints.TryRestore(slot, liveLoadout);
    }
}
