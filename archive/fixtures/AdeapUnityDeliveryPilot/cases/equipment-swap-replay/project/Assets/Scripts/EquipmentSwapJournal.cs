using System.Collections.Generic;
using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class EquipmentSwapJournal : MonoBehaviour
    {
        public int Loadout { get; private set; }
        public bool Begin(int loadout)
        {
            Loadout = loadout;
            return true;
        }
        public int Lookup(int loadout, int operation, EquipmentSwap change, out bool applied)
        {
            applied = false;
            return 0;
        }
        public bool TryRecord(int loadout, int operation, EquipmentSwap change, bool applied) => true;
    }
}
