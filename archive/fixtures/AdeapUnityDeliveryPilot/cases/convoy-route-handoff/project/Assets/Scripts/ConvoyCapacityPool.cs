using System.Collections.Generic;
using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class ConvoyCapacityPool : MonoBehaviour
    {
        private readonly Dictionary<int,int> _capacity = new();
        private readonly Dictionary<int,(int Route,int Seats)> _allocations = new();

        public bool SetCapacity(int route, int seats)
        {
            _capacity[route] = seats;
            return true;
        }
        public int Available(int route) => _capacity.TryGetValue(route, out int seats) ? seats : 0;
        public bool Board(int convoy, int route, int seats)
        {
            _allocations[convoy] = (route, seats);
            return true;
        }

        public bool TryHold(HandoffTicket ticket, out CapacityReceipt receipt)
        {
            _allocations.TryGetValue(ticket.Convoy, out var allocation);
            receipt = new CapacityReceipt(ticket, allocation.Seats);
            _allocations[ticket.Convoy] = (ticket.To, allocation.Seats);
            return true;
        }
        public bool Release(CapacityReceipt receipt) => true;
        public bool Apply(CapacityReceipt receipt, int committedRoute) => true;
    }
}
