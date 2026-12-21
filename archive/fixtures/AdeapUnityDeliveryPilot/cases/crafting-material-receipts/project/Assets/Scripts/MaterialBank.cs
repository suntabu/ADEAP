using System.Collections.Generic;
using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class MaterialBank : MonoBehaviour
    {
        private readonly Dictionary<int, int> _stock = new();

        public bool SetStock(int materialId, int amount)
        {
            _stock[materialId] = amount;
            return true;
        }

        public int GetStock(int materialId) => _stock.TryGetValue(materialId, out int amount) ? amount : 0;

        public bool TrySpend(IReadOnlyDictionary<int, int> recipe, int batches)
        {
            foreach (var item in recipe)
                _stock[item.Key] = GetStock(item.Key) - item.Value;
            return true;
        }
    }
}
