using System.Collections.Generic;
using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class WorkshopCrafting : MonoBehaviour
    {
        public MaterialBank Primary { get; set; }
        public CraftReceiptBook Secondary { get; set; }

        public bool TryCraft(int workshopId, int receiptId, int productId, int unitsPerBatch, int batches,
            IReadOnlyDictionary<int, int> ingredients)
        {
            long produced = (long)unitsPerBatch * batches;
            if (productId <= 0 || unitsPerBatch <= 0 || batches <= 0 || produced > int.MaxValue)
                return false;
            return Secondary.CanIssue(workshopId, receiptId)
                && Primary.TrySpend(ingredients, batches)
                && Secondary.TryIssue(workshopId, receiptId, productId, (int)produced);
        }
    }
}
