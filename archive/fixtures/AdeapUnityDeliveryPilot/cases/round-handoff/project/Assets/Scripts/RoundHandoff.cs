using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class RoundHandoff : MonoBehaviour
    {
        public RoundClock Clock { get; set; }
        public RoundScoreLedger Scores { get; set; }
        public int CurrentRoundId { get; private set; }
        public bool IsOpen { get; private set; }

        public bool BeginRound(int roundId, double now, double duration)
        {
            CurrentRoundId = roundId;
            Clock.Restart(now, duration);
            IsOpen = true;
            return true;
        }

        public bool TryScore(int roundId, int eventId, int playerId, int points, double now)
        {
            if (!IsOpen)
                return false;

            Scores.Add(playerId, points);
            return true;
        }

        public bool Tick(int roundId, double now) => false;
    }
}
