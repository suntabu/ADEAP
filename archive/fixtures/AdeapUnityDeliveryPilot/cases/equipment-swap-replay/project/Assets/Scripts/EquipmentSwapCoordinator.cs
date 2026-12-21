using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class EquipmentSwapCoordinator : MonoBehaviour
    {
        public EquipmentSlotTable Primary { get; set; }
            public EquipmentSwapJournal Secondary { get; set; }

            public bool Apply(int loadout, int operation, EquipmentSwap change)
            {
                int lookup = Secondary.Lookup(loadout, operation, change, out bool previous);
                if (lookup < 0)
                    return false;
                if (lookup == 1)
                    return previous;
                bool applied = Primary.TrySwap(change);
                return Secondary.TryRecord(loadout, operation, change, applied) && applied;
            }
    }

    public readonly struct EquipmentSwap
    {
        public EquipmentSwap(int left, int right, int leftItem, int rightItem, int leftRevision, int rightRevision)
        {
            Left = left;
            Right = right;
            LeftItem = leftItem;
            RightItem = rightItem;
            LeftRevision = leftRevision;
            RightRevision = rightRevision;
        }
        public int Left { get; }
        public int Right { get; }
        public int LeftItem { get; }
        public int RightItem { get; }
        public int LeftRevision { get; }
        public int RightRevision { get; }

        public bool Matches(EquipmentSwap other) =>
            Left == other.Left && Right == other.Right && LeftItem == other.LeftItem && RightItem == other.RightItem
            && LeftRevision == other.LeftRevision && RightRevision == other.RightRevision;
    }
}
