using System.Collections.Generic;
using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class RoundScoreLedger : MonoBehaviour
    {
        private readonly Dictionary<int, int> _totals = new();

        public int Get(int playerId) => _totals.TryGetValue(playerId, out int total) ? total : 0;

        public void Add(int playerId, int points) => _totals[playerId] = Get(playerId) + points;

        public void ResetScores() => _totals.Clear();
    }

    public sealed class RoundClock : MonoBehaviour
    {
        public double Deadline { get; private set; }

        public void Restart(double now, double duration) => Deadline = now + duration;
    }
}
