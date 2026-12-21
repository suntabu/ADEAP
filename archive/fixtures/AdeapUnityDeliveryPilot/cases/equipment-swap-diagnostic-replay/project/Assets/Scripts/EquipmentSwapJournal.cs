using System.Collections.Generic;
using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class EquipmentSwapJournal : MonoBehaviour
    {
        private readonly Dictionary<int, (EquipmentSwap Change, bool Applied)> _receipts = new();

        public int Loadout { get; private set; }

        public bool Begin(int loadout)
        {
            if (loadout <= 0 || loadout <= Loadout)
                return false;
            Loadout = loadout;
            _receipts.Clear();
            return true;
        }

        public int Lookup(int loadout, int operation, EquipmentSwap change, out bool applied)
        {
            applied = false;
            if (loadout <= 0 || loadout != Loadout || operation <= 0)
                return -1;
            if (!_receipts.TryGetValue(operation, out var receipt))
                return 0;
            if (!receipt.Change.Matches(change))
                return -1;
            applied = receipt.Applied;
            return 1;
        }

        public bool TryRecord(int loadout, int operation, EquipmentSwap change, bool applied)
        {
            if (loadout <= 0 || loadout != Loadout || operation <= 0 || _receipts.ContainsKey(operation))
                return false;
            _receipts.Add(operation, (change, applied));
            return true;
        }
    }
}
