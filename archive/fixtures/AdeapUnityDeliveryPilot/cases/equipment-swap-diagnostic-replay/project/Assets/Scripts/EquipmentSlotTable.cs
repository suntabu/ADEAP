using System.Collections.Generic;
using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class EquipmentSlotTable : MonoBehaviour
    {
        private readonly Dictionary<int,(int Item,int Revision)> _slots = new();
        private readonly Dictionary<int,int> _itemSlots = new();

        public bool Install(int slot, int item)
        {
            if (slot <= 0 || item < 0)
                return false;

            bool installed = _slots.TryGetValue(slot, out var current);
            if (item > 0 && _itemSlots.TryGetValue(item, out int occupiedSlot) && occupiedSlot != slot)
                return false;

            if (installed && current.Item > 0)
                _itemSlots.Remove(current.Item);

            _slots[slot] = (item, 1);
            if (item > 0)
                _itemSlots[item] = slot;
            return true;
        }

        public int ReadItem(int slot) => _slots.TryGetValue(slot, out var state) ? state.Item : 0;
        public int ReadRevision(int slot) => _slots.TryGetValue(slot, out var state) ? state.Revision : 0;

        public bool TrySwap(EquipmentSwap change)
        {
            if (change.Left == change.Right ||
                !_slots.TryGetValue(change.Left, out var left) ||
                !_slots.TryGetValue(change.Right, out var right) ||
                left.Item != change.LeftItem || right.Item != change.RightItem ||
                left.Revision != change.LeftRevision || right.Revision != change.RightRevision ||
                left.Revision == int.MaxValue || right.Revision == int.MaxValue)
                return false;

            _slots[change.Left] = (right.Item, left.Revision + 1);
            _slots[change.Right] = (left.Item, right.Revision + 1);
            if (left.Item > 0)
                _itemSlots[left.Item] = change.Right;
            if (right.Item > 0)
                _itemSlots[right.Item] = change.Left;
            return true;
        }
    }
}
