using System.Collections.Generic;
using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class EquipmentSlotTable : MonoBehaviour
    {
        private readonly Dictionary<int,(int Item,int Revision)> _slots = new();
        public bool Install(int slot, int item)
        {
            _slots[slot] = (item, 1);
            return true;
        }
        public int ReadItem(int slot) => _slots.TryGetValue(slot, out var state) ? state.Item : 0;
        public int ReadRevision(int slot) => _slots.TryGetValue(slot, out var state) ? state.Revision : 0;

        public bool TrySwap(EquipmentSwap change)
        {
            int left = ReadItem(change.Left);
            int right = ReadItem(change.Right);
            _slots[change.Left] = (right, ReadRevision(change.Left) + 1);
            _slots[change.Right] = (left, ReadRevision(change.Right) + 1);
            return true;
        }
    }
}
