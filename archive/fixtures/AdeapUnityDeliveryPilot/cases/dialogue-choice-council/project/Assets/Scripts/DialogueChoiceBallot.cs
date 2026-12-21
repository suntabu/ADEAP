using System.Collections.Generic;
using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class DialogueChoiceBallot : MonoBehaviour
    {
        private int _option = -1;
        public bool Open(int sessionId, int visit, int optionCount) { _option = -1; return true; }
        public bool TryVote(int sessionId, int visit, int voterId, int option) { _option = option; return true; }
        public bool TryGetWinner(int sessionId, int visit, out int option) { option = _option; return option >= 0; }
    }
}
