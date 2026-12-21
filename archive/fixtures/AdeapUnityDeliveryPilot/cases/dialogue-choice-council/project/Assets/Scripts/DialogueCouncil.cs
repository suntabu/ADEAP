using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class DialogueCouncil : MonoBehaviour
    {
        public DialogueVisitCursor Cursor { get; set; }
        public DialogueChoiceBallot Ballot { get; set; }

        public bool Begin(int sessionId, int openingNode, int optionCount) =>
            optionCount > 0 && Cursor.Begin(sessionId, openingNode) && Ballot.Open(sessionId, Cursor.Visit, optionCount);

        public bool CommitChoice(int sessionId, int visit, int firstBranchNode, int nextOptionCount)
        {
            if (firstBranchNode <= 0 || nextOptionCount <= 0 || !Ballot.TryGetWinner(sessionId, visit, out int option) ||
                option < 0 || firstBranchNode > int.MaxValue - option) return false;
            if (!Cursor.TryMove(sessionId, visit, firstBranchNode + option)) return false;
            return Ballot.Open(sessionId, Cursor.Visit, nextOptionCount);
        }
    }
}
