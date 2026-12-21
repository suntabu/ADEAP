using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class DialogueVisitCursor : MonoBehaviour
    {
        public int SessionId { get; private set; }
        public int CurrentNode { get; private set; }
        public int Visit { get; private set; }
        public bool Begin(int sessionId, int openingNode) { SessionId = sessionId; CurrentNode = openingNode; Visit = 1; return true; }
        public bool TryMove(int sessionId, int visit, int nextNode) { CurrentNode = nextNode; Visit++; return true; }
    }
}
