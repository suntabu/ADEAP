using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class ConvoyHandoffCoordinator : MonoBehaviour
    {
        public RouteHandoffLedger Primary { get; set; }
            public ConvoyCapacityPool Secondary { get; set; }

            public bool TryMove(int convoy, int attempt, int from, int to)
            {
                if (!Primary.Prepare(convoy, attempt, from, to)
                    || !Primary.TryGetPending(convoy, attempt, out HandoffTicket ticket))
                    return false;
                if (!Secondary.TryHold(ticket, out CapacityReceipt receipt))
                {
                    Primary.Cancel(convoy, attempt);
                    return false;
                }
                if (!Primary.Commit(ticket, receipt))
                {
                    Secondary.Release(receipt);
                    Primary.Cancel(convoy, attempt);
                    return false;
                }
                return Secondary.Apply(receipt, Primary.CurrentRoute(convoy));
            }
    }

    public readonly struct HandoffTicket
    {
        public HandoffTicket(int convoy, int attempt, int from, int to)
        {
            Convoy = convoy;
            Attempt = attempt;
            From = from;
            To = to;
        }
        public int Convoy { get; }
        public int Attempt { get; }
        public int From { get; }
        public int To { get; }
        public bool Matches(HandoffTicket other) =>
            Convoy == other.Convoy && Attempt == other.Attempt && From == other.From && To == other.To;
    }

    public readonly struct CapacityReceipt
    {
        public CapacityReceipt(HandoffTicket ticket, int seats)
        {
            Ticket = ticket;
            Seats = seats;
        }
        public HandoffTicket Ticket { get; }
        public int Seats { get; }
    }
}
