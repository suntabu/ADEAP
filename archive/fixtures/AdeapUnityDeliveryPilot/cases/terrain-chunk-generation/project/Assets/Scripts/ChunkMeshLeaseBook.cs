using System.Collections.Generic;
using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class ChunkMeshLeaseBook : MonoBehaviour
    {
        private readonly Dictionary<int,MeshReceipt> _held = new();
        public int Used { get; private set; }
        public bool TryStage(BuildTicket ticket, int mesh, int bytes, out MeshReceipt receipt)
        {
            receipt = new MeshReceipt(ticket, mesh, bytes);
            _held[ticket.Chunk] = receipt;
            Used = bytes;
            return true;
        }
        public bool IsStaged(MeshReceipt receipt) => _held.ContainsKey(receipt.Ticket.Chunk);
        public bool Cancel(MeshReceipt receipt) => _held.Remove(receipt.Ticket.Chunk);
        public bool Activate(MeshReceipt receipt, int publishedGeneration, int publishedMesh) => Cancel(receipt);
    }
}
