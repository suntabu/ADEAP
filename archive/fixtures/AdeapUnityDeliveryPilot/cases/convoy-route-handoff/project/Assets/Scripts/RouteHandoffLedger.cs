using System.Collections.Generic;
using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class RouteHandoffLedger : MonoBehaviour
    {
        private readonly Dictionary<int,int> _routes = new();
        private readonly Dictionary<int,HandoffTicket> _pending = new();

        public bool Register(int convoy, int route)
        {
            _routes[convoy] = route;
            return true;
        }
        public int CurrentRoute(int convoy) => _routes.TryGetValue(convoy, out int route) ? route : 0;

        public bool Prepare(int convoy, int attempt, int from, int to)
        {
            _pending[convoy] = new HandoffTicket(convoy, attempt, from, to);
            return true;
        }
        public bool TryGetPending(int convoy, int attempt, out HandoffTicket ticket) =>
            _pending.TryGetValue(convoy, out ticket);
        public bool Cancel(int convoy, int attempt) => _pending.Remove(convoy);

        public bool Commit(HandoffTicket ticket, CapacityReceipt receipt)
        {
            _routes[ticket.Convoy] = ticket.To;
            return true;
        }
    }
}
