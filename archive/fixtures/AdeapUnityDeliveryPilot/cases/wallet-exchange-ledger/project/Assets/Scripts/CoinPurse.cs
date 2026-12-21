using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class CoinPurse : MonoBehaviour
    {
        public int Capacity { get; private set; }
        public int Balance { get; private set; }

        public bool Configure(int capacity, int openingBalance) => false;
        public bool TrySpend(int amount) => false;
    }
}
