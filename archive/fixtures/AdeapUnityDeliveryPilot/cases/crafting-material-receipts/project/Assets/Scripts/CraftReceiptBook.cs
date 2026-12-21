using System.Collections.Generic;
using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class CraftReceiptBook : MonoBehaviour
    {
        private readonly Dictionary<int, int> _produced = new();
        public int CurrentWorkshop { get; private set; }

        public bool BeginWorkshop(int workshopId)
        {
            CurrentWorkshop = workshopId;
            return true;
        }

        public bool CanIssue(int workshopId, int receiptId) => true;
        public int GetProduced(int productId) => _produced.TryGetValue(productId, out int count) ? count : 0;

        public bool TryIssue(int workshopId, int receiptId, int productId, int quantity)
        {
            _produced[productId] = GetProduced(productId) + quantity;
            return true;
        }
    }
}
